using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace JibCam.Integration;

/// <summary>
/// A tap on an FMOD mix for the clip. Small DSPs of ours sit on the game's sound-effect buses
/// (<see cref="AddSource"/>) and add what passes through them into one block; a DSP at the end of
/// the master channel group, which FMOD runs after all of them in each mix, keeps that block in a
/// ring of the last few seconds. Everything passes through unchanged: the player hears what they
/// did. Buses left out (the radio's MUSIC bus) never reach the clip. Without sources it keeps
/// the whole mix.
/// Only FMOD's C API (the game's fmodstudio.dll, FMOD 2.03); no game calls, so the tests run it
/// against a real FMOD too. Signatures follow FMOD 2.03's headers exactly: a wrong one here takes
/// the game down, not just the mod.
/// </summary>
internal sealed unsafe class FmodTap : IAudioTap, IDisposable
{
    const string Fmod = "fmodstudio.dll";
    [DllImport(Fmod)] static extern int FMOD_System_GetMasterChannelGroup(nint system, out nint group);
    [DllImport(Fmod)] static extern int FMOD_System_CreateDSP(nint system, void* description, out nint dsp);
    [DllImport(Fmod)] static extern int FMOD_System_GetSoftwareFormat(nint system, out int rate, out int speakerMode, out int rawSpeakers);
    // FMOD 2.03: (system, version, buildnumber).
    [DllImport(Fmod)] static extern int FMOD_System_GetVersion(nint system, out uint version, out uint build);
    [DllImport(Fmod)] static extern int FMOD_ChannelGroup_AddDSP(nint group, int index, nint dsp);
    [DllImport(Fmod)] static extern int FMOD_ChannelGroup_RemoveDSP(nint group, nint dsp);
    [DllImport(Fmod)] static extern int FMOD_DSP_Release(nint dsp);
    [DllImport(Fmod)] static extern int FMOD_Studio_System_GetBankCount(nint system, out int count);
    [DllImport(Fmod)] static extern int FMOD_Studio_System_GetBankList(nint system, nint* array, int capacity, out int count);
    [DllImport(Fmod)] static extern int FMOD_Studio_Bank_GetBusCount(nint bank, out int count);
    [DllImport(Fmod)] static extern int FMOD_Studio_Bank_GetBusList(nint bank, nint* array, int capacity, out int count);
    [DllImport(Fmod)] static extern int FMOD_Studio_Bus_GetPath(nint bus, byte* path, int size, out int retrieved);

    // The clip's sound, as stereo, in a ring the mixer thread writes and the clip's encoder reads (one tap at a time).
    const int Seconds = 4;
    static float[] ring = Array.Empty<float>();
    static long written, lastEndTimestamp;
    static int rate;
    // This mix block's sound from the sources, added up (mixer thread only; the master DSP takes and clears it).
    const int MaxBlock = 16384;
    static readonly float[] block = new float[2 * MaxBlock];
    static bool fromSources;

    nint group, dsp, description, sourceDescription, core;
    readonly List<(nint Group, nint Dsp)> sources = new();

    FmodTap() { }

    public int Rate => rate;
    public long Written => Volatile.Read(ref written);
    public int Sources => sources.Count;

    public long IndexAt(long timestamp)
    {
        var end = Volatile.Read(ref written);
        var at = Volatile.Read(ref lastEndTimestamp);
        return end - (at - timestamp) * rate / Stopwatch.Frequency;
    }

    public void Read(long from, Span<float> dst)
    {
        var frames = dst.Length / 2;
        var end = Volatile.Read(ref written);
        var size = ring.Length / 2;
        for (var i = 0; i < frames; i++)
        {
            var f = from + i;
            if (f < 0 || f >= end || end - f > size - 4096) { dst[2 * i] = dst[2 * i + 1] = 0; continue; }
            var k = (int)(f % size) * 2;
            dst[2 * i] = ring[k];
            dst[2 * i + 1] = ring[k + 1];
        }
    }

    static void Stereo(float* s, int channels, out float left, out float right)
    {
        if (channels == 1) { left = right = s[0]; return; }
        left = s[0];
        right = s[1];
        if (channels >= 6)
        {
            // 5.1 / 7.1: centre and surrounds folded in.
            const float H = 0.7071f;
            left += H * s[2] + H * s[4] + (channels >= 8 ? H * s[6] : 0);
            right += H * s[2] + H * s[5] + (channels >= 8 ? H * s[7] : 0);
        }
    }

    static void PassOn(float* input, float* output, int frames, int inChannels, int outs)
    {
        for (var i = 0; i < frames; i++)
        {
            var s = input + i * inChannels;
            var d = output + i * outs;
            for (var c = 0; c < outs; c++) d[c] = c < inChannels ? s[c] : 0;
        }
    }

    // FMOD_DSP_READ_CALLBACK: (FMOD_DSP_STATE*, float* inbuffer, float* outbuffer, unsigned int length, int inchannels, int* outchannels).
    /// <summary>On a source bus: passed on, and added to this block.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    static int FromSource(nint state, float* input, float* output, uint length, int inChannels, int* outChannels)
    {
        var frames = (int)length;
        PassOn(input, output, frames, inChannels, *outChannels);
        var b = block;
        for (var i = 0; i < Math.Min(frames, MaxBlock); i++)
        {
            Stereo(input + i * inChannels, inChannels, out var l, out var r);
            b[2 * i] += l;
            b[2 * i + 1] += r;
        }
        return 0;
    }

    /// <summary>At the end of the master group (after every source in this mix): the block (or the whole mix) into the ring.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    static int Mix(nint state, float* input, float* output, uint length, int inChannels, int* outChannels)
    {
        var frames = (int)length;
        PassOn(input, output, frames, inChannels, *outChannels);
        var r = ring;
        var size = r.Length / 2;
        var w = written;
        var b = block;
        for (var i = 0; i < frames; i++)
        {
            float left, right;
            if (!fromSources) Stereo(input + i * inChannels, inChannels, out left, out right);
            else if (i < MaxBlock)
            {
                left = b[2 * i];
                right = b[2 * i + 1];
                b[2 * i] = b[2 * i + 1] = 0;
            }
            else left = right = 0;
            if (size == 0) continue;
            var k = (int)((w + i) % size) * 2;
            r[k] = left;
            r[k + 1] = right;
        }
        Volatile.Write(ref lastEndTimestamp, Stopwatch.GetTimestamp());
        Volatile.Write(ref written, w + length);
        return 0;
    }

    static void Check(int result, string what)
    {
        if (result != 0) throw new InvalidOperationException($"FMOD {what} failed (error {result})");
    }

    // FMOD_DSP_DESCRIPTION (64-bit): pluginsdkversion, name[32], version, numinputbuffers,
    // numoutputbuffers, then the callbacks from offset 48 (create, release, reset, read at 72, ...): 216 bytes.
    static nint Describe(ReadOnlySpan<byte> name, delegate* unmanaged[Stdcall]<nint, float*, float*, uint, int, int*, int> read)
    {
        var d = (byte*)NativeMemory.AllocZeroed(216);
        *(uint*)d = 110; // FMOD_PLUGIN_SDK_VERSION
        name.CopyTo(new Span<byte>(d + 4, 31));
        *(int*)(d + 40) = 1;
        *(int*)(d + 44) = 1;
        *(nint*)(d + 72) = (nint)read;
        return (nint)d;
    }

    /// <summary>
    /// Puts a tap on <paramref name="core"/>'s master channel group (an FMOD_SYSTEM*, from FMOD itself).
    /// With <paramref name="fromSources"/> the clip hears only what <see cref="AddSource"/> adds (silence until then);
    /// else the whole mix. Says what it found in <paramref name="note"/>.
    /// </summary>
    public static FmodTap Attach(nint core, bool fromSources, out string note)
    {
        if (core == 0) throw new InvalidOperationException("no FMOD system");
        Check(FMOD_System_GetVersion(core, out var version, out var build), "version");
        Check(FMOD_System_GetSoftwareFormat(core, out var r, out _, out _), "format");
        if (r is not (44100 or 48000)) throw new InvalidOperationException($"FMOD mixes at {r} Hz, which the clip encoder can't take");
        var tap = new FmodTap { core = core };
        rate = r;
        ring = new float[r * Seconds * 2];
        Array.Clear(block);
        FmodTap.fromSources = fromSources;
        Volatile.Write(ref written, 0);
        try
        {
            Check(FMOD_System_GetMasterChannelGroup(core, out tap.group), "master channel group");
            tap.description = Describe("JibCam tap"u8, &Mix);
            tap.sourceDescription = Describe("JibCam source"u8, &FromSource);
            Check(FMOD_System_CreateDSP(core, (void*)tap.description, out tap.dsp), "making the tap");
            Check(FMOD_ChannelGroup_AddDSP(tap.group, 0, tap.dsp), "adding the tap"); // 0: the head, the last before the output
        }
        catch
        {
            tap.Dispose();
            throw;
        }
        note = $"FMOD {version >> 16:x}.{(version >> 8) & 0xff:x2}.{version & 0xff:x2} (build {build}), mixing at {r} Hz";
        return tap;
    }

    /// <summary>The clip hears <paramref name="channelGroup"/> (a bus's group): a DSP at its end, after its own effects and fader.</summary>
    public void AddSource(nint channelGroup)
    {
        if (dsp == 0 || channelGroup == 0) return;
        Check(FMOD_System_CreateDSP(core, (void*)sourceDescription, out var d), "making a source");
        var result = FMOD_ChannelGroup_AddDSP(channelGroup, 0, d);
        if (result != 0)
        {
            FMOD_DSP_Release(d);
            Check(result, "adding a source");
        }
        sources.Add((channelGroup, d));
    }

    /// <summary>
    /// The buses the clip hears: the top-level ones (each with its own sub-buses), less the music
    /// (the radio) and the menus' sounds. The Studio system's banks must be loaded.
    /// </summary>
    public static List<(nint Bus, string Path)> SoundBuses(nint studio, out List<string> leftOut)
    {
        var kept = new List<(nint, string)>();
        leftOut = new List<string>();
        Check(FMOD_Studio_System_GetBankCount(studio, out var bankCount), "bank count");
        var banks = new nint[Math.Max(bankCount, 1)];
        int got;
        fixed (nint* p = banks) Check(FMOD_Studio_System_GetBankList(studio, p, banks.Length, out got), "bank list");
        var seen = new HashSet<nint>();
        var text = new byte[512];
        for (var i = 0; i < got; i++)
        {
            if (FMOD_Studio_Bank_GetBusCount(banks[i], out var n) != 0 || n == 0) continue;
            var buses = new nint[n];
            fixed (nint* p = buses) if (FMOD_Studio_Bank_GetBusList(banks[i], p, n, out n) != 0) continue;
            for (var j = 0; j < n; j++)
            {
                if (!seen.Add(buses[j])) continue;
                int len;
                fixed (byte* p = text) if (FMOD_Studio_Bus_GetPath(buses[j], p, text.Length, out len) != 0) continue;
                var path = Encoding.UTF8.GetString(text, 0, Math.Max(0, len - 1));
                if (!path.StartsWith("bus:/", StringComparison.Ordinal)) continue;
                var name = path[5..];
                if (name.Length == 0 || name.Contains('/')) continue; // the master, or a sub-bus (heard through its parent)
                if (IsLeftOut(name)) leftOut.Add(name);
                else kept.Add((buses[j], path));
            }
        }
        return kept;
    }

    /// <summary>Music (the radio stations) and the menus' sounds: not where the camera is.</summary>
    public static bool IsLeftOut(string busName) =>
        busName.Contains("MUSIC", StringComparison.OrdinalIgnoreCase) || busName.StartsWith("UI", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        foreach (var (g, d) in sources)
        {
            FMOD_ChannelGroup_RemoveDSP(g, d);
            FMOD_DSP_Release(d);
        }
        sources.Clear();
        if (dsp != 0)
        {
            if (group != 0) FMOD_ChannelGroup_RemoveDSP(group, dsp);
            FMOD_DSP_Release(dsp);
            dsp = 0;
        }
        if (description != 0) NativeMemory.Free((void*)description);
        if (sourceDescription != 0) NativeMemory.Free((void*)sourceDescription);
        description = sourceDescription = 0;
    }
}
