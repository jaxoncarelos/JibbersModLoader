// Adapted from the Phone Camera mod in JibbersModLoader (mods/cs/PhoneCamera, GPL-3.0-only).
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace JibCam.Integration;

/// <summary>
/// Records what the phone camera films into an MP4 (H.264 at 60 fps, and the game's own sound as
/// AAC) in Videos\Jibbers Clips, with Windows' own encoder (Media Foundation, reached through its COM
/// interfaces; the graphics card's encoder when there is one). The main thread hands over frames
/// read back from the GPU (<see cref="Add"/>), stamped with when they were filmed; a thread of its
/// own encodes them at a constant 60 fps: each frame goes in its 1/60 s slot, and a slot the game
/// missed repeats the frame before, so the clip plays smoothly at real speed. The sound is taken
/// from an <see cref="IAudioTap"/> from the moment the clip starts.
/// </summary>
internal sealed unsafe class ClipRecorder : IDisposable
{
    public const int Fps = 60;
    readonly Action<string> log;
    BlockingCollection<Frame>? frames;
    long startTimestamp;
    Thread? encoder;
    Stopwatch? clock;
    long lastCapture = long.MinValue;
    GameRef? readback;
    Stats? stats;

    public ClipRecorder(Action<string> log) => this.log = log;

    public bool Recording => frames is not null;

    /// <summary>The last clip that finished saving (written from the encoder thread).</summary>
    public volatile string? LastSavedPath;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos", "Jibbers Clips");

    /// <summary>What happened to a clip's frames (for the log: where any stutter came from).</summary>
    internal sealed class Stats
    {
        public long Written, Repeated, DroppedBehind, Late, Hardware;
    }

    /// <summary>Starts a clip <paramref name="w"/> by <paramref name="h"/>, with <paramref name="sound"/> if there is any. Returns its path.</summary>
    public string Start(int w, int h, IAudioTap? sound)
    {
        if (Recording) throw new InvalidOperationException("already recording");
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"Jibbers JibCam {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4");
        var queue = new BlockingCollection<Frame>(12);
        var ready = new TaskCompletionSource<string?>();
        var s = new Stats();
        var start = Stopwatch.GetTimestamp();
        var thread = new Thread(() =>
        {
            try
            {
                Encode(path, w, h, queue, ready, s, sound, sound is null ? 0 : sound.IndexAt(start), log);
                LastSavedPath = path;
                log($"clip saved: {path} ({s.Written} frames at {Fps} fps, {(s.Hardware != 0 ? "graphics card" : "software")} encoder; "
                    + $"{s.Repeated} repeated for the game's missed frames, {s.DroppedBehind} dropped with the encoder behind, {s.Late} late)");
            }
            catch (Exception e)
            {
                ready.TrySetResult(e.Message);
                log($"recording failed: {e.Message}");
            }
        }) { IsBackground = true, Name = "JibCam encoder" };
        thread.Start();
        if (!ready.Task.Wait(8000)) throw new InvalidOperationException("the video encoder didn't start");
        if (ready.Task.Result is { } error) throw new InvalidOperationException(error);
        frames = queue;
        encoder = thread;
        stats = s;
        clock = Stopwatch.StartNew();
        startTimestamp = start;
        lastCapture = long.MinValue;
        return path;
    }

    /// <summary>Stops the clip (the encoder finishes the file on its own thread).</summary>
    public void Stop()
    {
        frames?.CompleteAdding();
        frames = null;
        encoder = null;
        stats = null;
        readback?.Dispose();
        readback = null;
    }

    /// <summary>A frame for the encoder: pixels (rented), bottom-up rows, BGRA or RGBA, and when it was filmed (100 ns units since the clip started).</summary>
    internal readonly record struct Frame(byte[] Pixels, int Length, bool Bgra, long Time);

    /// <summary>
    /// A frame read back from the GPU (BGRA32, rows bottom-up), filmed at <paramref name="timestamp"/>
    /// (<see cref="Stopwatch.GetTimestamp"/>). Copied now; dropped if the encoder is behind (the slot repeats).
    /// </summary>
    public void Add(nint bgra, int length, long timestamp)
    {
        if (frames is null) return;
        var time = (timestamp - startTimestamp) * 10_000_000 / Stopwatch.Frequency;
        if (time < 0) return; // filmed before the clip started
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        fixed (byte* d = buffer) Buffer.MemoryCopy((void*)bgra, d, buffer.Length, length);
        if (!frames.TryAdd(new Frame(buffer, length, true, time)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (stats is { } s) Interlocked.Increment(ref s.DroppedBehind);
        }
    }

    /// <summary>Without GPU readback: copies the phone's screen into the clip with ReadPixels (main thread, every frame while recording).</summary>
    public void Capture(nint feed)
    {
        if (frames is null || clock is null) return;
        var now = clock.ElapsedTicks;
        if (lastCapture != long.MinValue && (now - lastCapture) * Fps * 10 < Stopwatch.Frequency * 9) return;
        lastCapture = now;
        int w = Unity.Call<int>(feed, "get_width"), h = Unity.Call<int>(feed, "get_height");

        var tk = Unity.Class("UnityEngine.Texture2D");
        if (readback is null || Unity.IsNull(readback.Target))
        {
            var t = tk.New();
            int tw = w, th = h, format = 4; // RGBA32
            var mips = (byte)0;
            tk.Method(".ctor", "System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean").Invoke(t, (nint)(&tw), (nint)(&th), (nint)(&format), (nint)(&mips));
            readback = new GameRef(t);
        }
        // RenderTexture.active = the screen; ReadPixels; the active one put back.
        var rtk = Unity.Class("UnityEngine.RenderTexture");
        var before = Unity.CallStatic(rtk, "get_active");
        Unity.CallStatic(rtk, "set_active", feed);
        try
        {
            var rect = stackalloc float[4] { 0, 0, w, h };
            int x = 0, y = 0;
            var recalc = (byte)0;
            var read = tk.Method("ReadPixels", "UnityEngine.Rect", "System.Int32", "System.Int32");
            if (!read.IsNull) read.Invoke(readback.Target, (nint)rect, (nint)(&x), (nint)(&y));
            else tk.Method("ReadPixelsImpl", "UnityEngine.Rect", "System.Int32", "System.Int32", "System.Boolean").Invoke(readback.Target, (nint)rect, (nint)(&x), (nint)(&y), (nint)(&recalc));
        }
        finally
        {
            Unity.CallStatic(rtk, "set_active", before);
        }
        var pixels = tk.Method("GetPixels32", 0).Invoke(readback.Target);
        var n = w * h * 4;
        if (pixels == 0 || Il2Cpp.ArrayLength(pixels) * 4 < n) throw new InvalidOperationException("the screen came back empty");
        var rgba = ArrayPool<byte>.Shared.Rent(n);
        Marshal.Copy(Il2Cpp.ArrayData(pixels), rgba, 0, n);
        // A frame is dropped if the encoder is behind.
        if (!frames.TryAdd(new Frame(rgba, n, false, now * 10_000_000 / Stopwatch.Frequency))) ArrayPool<byte>.Shared.Return(rgba);
    }

    public void Dispose() => Stop();

    // ---- the encoder thread: Media Foundation's sink writer ----

    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out nint type);
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out nint attributes, uint size);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint length, out nint buffer);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out nint sample);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSinkWriterFromURL(string url, nint stream, nint attributes, out nint writer);

    const uint MfVersion = 0x00020070;
    static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), Video = new("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"), H264 = new("34363248-0000-0010-8000-00aa00389b71"), Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    static readonly Guid AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d"), FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327"), NominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    static readonly Guid HardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    const uint H264High = 100;
    const uint Progressive = 2, Bt709 = 1, Range16To235 = 2;
    static readonly Guid Audio = new("73647561-0000-0010-8000-00aa00389b71"), Aac = new("00001610-0000-0010-8000-00aa00389b71"), Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), AvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    static readonly Guid BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");

    // COM method slots (IUnknown 0-2; IMFAttributes 3-32; IMFSample from 33; IMFMediaBuffer and IMFSinkWriter from 3).
    static void** Vt(nint o) => *(void***)o;
    static void Check(int hr, string what) { if (hr < 0) throw new InvalidOperationException($"{what} failed (0x{hr:X8})"); }
    static void Release(nint o) { if (o != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vt(o)[2])(o); }
    static void SetU32(nint a, Guid key, uint v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Vt(a)[21])(a, &key, v), "SetUINT32");
    static void SetU64(nint a, Guid key, ulong v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Vt(a)[22])(a, &key, v), "SetUINT64");
    static void SetGuid(nint a, Guid key, Guid v) => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vt(a)[24])(a, &key, &v), "SetGUID");

    static nint VideoType(Guid subtype, int w, int h)
    {
        Check(MFCreateMediaType(out var t), "MFCreateMediaType");
        SetGuid(t, MajorType, Video);
        SetGuid(t, SubType, subtype);
        SetU32(t, Interlace, Progressive);
        SetU64(t, FrameSize, ((ulong)w << 32) | (uint)h);
        SetU64(t, FrameRate, ((ulong)Fps << 32) | 1);
        SetU64(t, PixelAspect, (1UL << 32) | 1);
        SetU32(t, YuvMatrix, Bt709);
        SetU32(t, NominalRange, Range16To235);
        return t;
    }

    static nint AudioType(Guid subtype, int rate, uint bytesPerSecond)
    {
        Check(MFCreateMediaType(out var t), "MFCreateMediaType");
        SetGuid(t, MajorType, Audio);
        SetGuid(t, SubType, subtype);
        SetU32(t, Channels, 2);
        SetU32(t, SampleRate, (uint)rate);
        SetU32(t, BitsPerSample, 16);
        SetU32(t, AvgBytes, bytesPerSecond);
        if (subtype == Pcm) SetU32(t, BlockAlign, 4);
        return t;
    }

    /// <summary>
    /// BGRA or RGBA rows bottom-up to NV12 top-down (BT.709, studio range): what the H.264 encoders
    /// take as is, so no converter of Windows' sits in between. Rows in parallel.
    /// </summary>
    internal static void ToNv12(byte[] src, bool bgra, int w, int h, byte* dst)
    {
        var row = w * 4;
        int ri = bgra ? 2 : 0, bi = bgra ? 0 : 2;
        var uv = dst + w * h;
        fixed (byte* s0 = src)
        {
            var sp = (nint)s0;
            var dp = (nint)dst;
            var uvp = (nint)uv;
            Parallel.For(0, h / 2, pair =>
            {
                var s = (byte*)sp;
                for (var k = 0; k < 2; k++)
                {
                    var y = pair * 2 + k;
                    var line = s + (h - 1 - y) * row;
                    var yd = (byte*)dp + y * w;
                    for (var x = 0; x < w; x++)
                    {
                        var p = line + x * 4;
                        yd[x] = (byte)((47 * p[ri] + 157 * p[1] + 16 * p[bi] + 128 >> 8) + 16);
                    }
                }
                // Colour at half size: the average of each 2x2 block.
                byte* a = s + (h - 1 - pair * 2) * row, b = a - row;
                var ud = (byte*)uvp + pair * w;
                for (var x = 0; x < w; x += 2)
                {
                    int r = a[x * 4 + ri] + a[x * 4 + 4 + ri] + b[x * 4 + ri] + b[x * 4 + 4 + ri];
                    int g = a[x * 4 + 1] + a[x * 4 + 5] + b[x * 4 + 1] + b[x * 4 + 5];
                    int bl = a[x * 4 + bi] + a[x * 4 + 4 + bi] + b[x * 4 + bi] + b[x * 4 + 4 + bi];
                    ud[x] = (byte)Math.Clamp((-26 * r - 87 * g + 112 * bl + 512 >> 10) + 128, 16, 240);
                    ud[x + 1] = (byte)Math.Clamp((112 * r - 102 * g - 10 * bl + 512 >> 10) + 128, 16, 240);
                }
            });
        }
    }

    /// <summary>Writes frames until the queue completes, then finishes the file. Says on <paramref name="ready"/> once the file is open (null) or why not.</summary>
    static void Encode(string path, int w, int h, BlockingCollection<Frame> queue, TaskCompletionSource<string?> ready, Stats stats,
        IAudioTap? sound = null, long soundStart = 0, Action<string>? log = null)
    {
        Check(CoInitializeEx(0, 0), "COM"); // multithreaded
        nint writer = 0, output = 0, input = 0, audioOut = 0, audioIn = 0, attributes = 0;
        try
        {
            Check(MFStartup(MfVersion, 0), "Media Foundation");
            uint stream = 0;
            var audioStream = uint.MaxValue;
            // The graphics card's encoder first; Windows' software one if that won't take this clip.
            foreach (var hardware in new[] { true, false })
            {
                try
                {
                    Check(MFCreateAttributes(out attributes, 1), "attributes");
                    SetU32(attributes, HardwareTransforms, hardware ? 1u : 0u);
                    Check(MFCreateSinkWriterFromURL(path, 0, attributes, out writer), "opening the file");
                    output = VideoType(H264, w, h);
                    SetU32(output, AvgBitrate, (uint)Math.Min(w * (double)h * Fps * 0.25, 80_000_000));
                    SetU32(output, Profile, H264High);
                    Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Vt(writer)[3])(writer, output, &stream), "adding the video");
                    input = VideoType(Nv12, w, h);
                    SetU32(input, DefaultStride, (uint)w);
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Vt(writer)[4])(writer, stream, input, 0), "the encoder");
                    // The sound track: AAC at 192 kbit/s stereo, from 16-bit PCM.
                    audioStream = uint.MaxValue;
                    if (sound is not null && sound.Rate is 44100 or 48000)
                        try
                        {
                            audioOut = AudioType(Aac, sound.Rate, 24_000);
                            uint a;
                            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Vt(writer)[3])(writer, audioOut, &a), "adding the sound");
                            audioIn = AudioType(Pcm, sound.Rate, (uint)sound.Rate * 4);
                            Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Vt(writer)[4])(writer, a, audioIn, 0), "the sound encoder");
                            audioStream = a;
                        }
                        catch (InvalidOperationException e) { log?.Invoke($"clip without sound: {e.Message}"); }
                    Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(writer)[5])(writer), "starting the file");
                    stats.Hardware = hardware ? 1 : 0;
                    break;
                }
                catch (InvalidOperationException e) when (hardware)
                {
                    log?.Invoke($"clip: the graphics card's encoder won't take {w}x{h} ({e.Message}): Windows' software encoder");
                    Release(input); Release(output); Release(audioIn); Release(audioOut); Release(writer); Release(attributes);
                    input = output = audioIn = audioOut = writer = attributes = 0;
                    try { File.Delete(path); } catch (IOException) { }
                }
            }
            ready.TrySetResult(null);

            var len = w * h * 3 / 2;
            long slot = -1;
            Frame? previous = null;
            var streamIndex = stream;
            static long At(long k) => k * 10_000_000 / Fps; // 100 ns units

            void Write(Frame f, long k)
            {
                Check(MFCreateMemoryBuffer((uint)len, out var buffer), "frame");
                nint sample = 0;
                try
                {
                    byte* dst;
                    Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Vt(buffer)[3])(buffer, &dst, null, null), "frame");
                    ToNv12(f.Pixels, f.Bgra, w, h, dst);
                    Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(buffer)[4])(buffer), "frame");
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Vt(buffer)[6])(buffer, (uint)len), "frame");
                    Check(MFCreateSample(out sample), "frame");
                    Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Vt(sample)[42])(sample, buffer), "frame");
                    Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vt(sample)[36])(sample, At(k)), "frame");
                    Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vt(sample)[38])(sample, At(k + 1) - At(k)), "frame");
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)Vt(writer)[6])(writer, streamIndex, sample), "writing a frame");
                }
                finally
                {
                    Release(sample);
                    Release(buffer);
                }
                stats.Written++;
            }

            // ---- sound: the tap's frames from the clip's start, written a little behind the picture ----
            long soundAt = 0;
            var soundBuffer = new float[(sound?.Rate ?? 48000) / 10 * 2];
            void WriteSound(long until)
            {
                if (audioStream == uint.MaxValue) return;
                // Not past what's been mixed.
                until = Math.Min(until, sound!.Written - soundStart);
                while (soundAt < until)
                {
                    var n = (int)Math.Min(until - soundAt, sound.Rate / 10);
                    var bytes = n * 4;
                    Check(MFCreateMemoryBuffer((uint)bytes, out var buffer), "sound");
                    nint sample = 0;
                    try
                    {
                        byte* dst;
                        Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Vt(buffer)[3])(buffer, &dst, null, null), "sound");
                        var f = soundBuffer.AsSpan(0, n * 2);
                        sound.Read(soundStart + soundAt, f);
                        var pcm = (short*)dst;
                        for (var i = 0; i < f.Length; i++) pcm[i] = (short)Math.Clamp((int)(f[i] * 32767), -32768, 32767);
                        Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(buffer)[4])(buffer), "sound");
                        Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Vt(buffer)[6])(buffer, (uint)bytes), "sound");
                        Check(MFCreateSample(out sample), "sound");
                        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Vt(sample)[42])(sample, buffer), "sound");
                        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vt(sample)[36])(sample, soundAt * 10_000_000 / sound.Rate), "sound");
                        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vt(sample)[38])(sample, (long)n * 10_000_000 / sound.Rate), "sound");
                        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)Vt(writer)[6])(writer, audioStream, sample), "writing sound");
                    }
                    finally
                    {
                        Release(sample);
                        Release(buffer);
                    }
                    soundAt += n;
                }
            }
            long SoundAt(long k) => sound is null ? 0 : k * sound.Rate / Fps;

            foreach (var f in queue.GetConsumingEnumerable())
            {
                var k = (f.Time * Fps + 5_000_000) / 10_000_000; // the slot it was filmed in
                // A frame just past its slot's middle, landing on the slot before it: the next slot (timing wobble, not a repeat).
                if (k == slot && f.Time * Fps > slot * 10_000_000L) k = slot + 1;
                if (f.Length < w * h * 4 || k <= slot)
                {
                    if (k <= slot) stats.Late++;
                    ArrayPool<byte>.Shared.Return(f.Pixels);
                    continue;
                }
                // Slots the game missed: the frame before, again (a second at most: a pause is a jump).
                if (previous is { } p)
                    for (var gap = slot + 1; gap < k && gap - slot <= Fps; gap++) { Write(p, gap); stats.Repeated++; }
                Write(f, k);
                slot = k;
                if (previous is { } old) ArrayPool<byte>.Shared.Return(old.Pixels);
                previous = f;
                WriteSound(SoundAt(k));
            }
            if (previous is { } last) ArrayPool<byte>.Shared.Return(last.Pixels);
            // The sound to the end of the last frame (the mixer runs ahead: it's there, or soon is).
            for (var wait = 0; wait < 20 && sound is not null && sound.Written - soundStart < SoundAt(slot + 1); wait++) Thread.Sleep(10);
            WriteSound(SoundAt(slot + 1));
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(writer)[11])(writer), "finishing the file");
        }
        finally
        {
            Release(input);
            Release(output);
            Release(audioIn);
            Release(audioOut);
            Release(writer);
            Release(attributes);
            MFShutdown();
            CoUninitialize();
        }
    }

    /// <summary>For tests: a tone made up on the spot, as a tap.</summary>
    internal sealed class ToneTap(int rate) : IAudioTap
    {
        public int Rate => rate;
        public long Written => long.MaxValue / 4;
        public long IndexAt(long timestamp) => 0;
        public void Read(long from, Span<float> dst)
        {
            for (var i = 0; i < dst.Length / 2; i++) dst[2 * i] = dst[2 * i + 1] = 0.25f * MathF.Sin((from + i) * 2 * MathF.PI * 440 / rate);
        }
    }

    /// <summary>For tests: encodes <paramref name="count"/> generated frames without the game. Returns its stats.</summary>
    internal static Stats EncodeForTest(string path, int w, int h, int count, bool withSound = false, bool skip = true)
    {
        var queue = new BlockingCollection<Frame>(count + 1);
        for (var i = 0; i < count; i++)
        {
            var n = w * h * 4;
            var px = ArrayPool<byte>.Shared.Rent(n);
            for (var k = 0; k < n; k += 4)
            {
                px[k] = (byte)((k / 4 % w + i * 4) % 256);
                px[k + 1] = 80;
                px[k + 2] = 160;
                px[k + 3] = 255;
            }
            // Every third frame skipped: the encoder fills the gaps.
            if (!skip || i % 3 != 2) queue.Add(new Frame(px, n, false, i * 10_000_000L / Fps));
            else ArrayPool<byte>.Shared.Return(px);
        }
        queue.CompleteAdding();
        var ready = new TaskCompletionSource<string?>();
        var stats = new Stats();
        Encode(path, w, h, queue, ready, stats, withSound ? new ToneTap(48000) : null);
        return stats;
    }
}
