using System.Runtime.InteropServices;
using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using Jibbers.Sdk.Symbols;

namespace JibCam.Integration;

/// <summary>
/// The game's own sound, for clips. Jibbers plays its sound with FMOD (fmodstudio.dll): an
/// <see cref="FmodTap"/> on its mix keeps the last few seconds of what's played. While the phone
/// films, FMOD's listener is moved onto the phone's camera (the game's own StudioListener component,
/// added to our camera; the game's own is switched off meanwhile), so what's heard is where the
/// camera is. Main thread.
/// </summary>
internal sealed unsafe class GameAudio : IDisposable
{
    [DllImport("fmodstudio.dll")] static extern int FMOD_Studio_System_IsValid(nint system);
    [DllImport("fmodstudio.dll")] static extern int FMOD_Studio_System_GetCoreSystem(nint system, out nint core);
    [DllImport("fmodstudio.dll")] static extern int FMOD_Studio_Bus_LockChannelGroup(nint bus);
    [DllImport("fmodstudio.dll")] static extern int FMOD_Studio_Bus_UnlockChannelGroup(nint bus);
    [DllImport("fmodstudio.dll")] static extern int FMOD_Studio_Bus_GetChannelGroup(nint bus, out nint group);

    readonly Action<string> log;
    bool tried;
    GameRef? ourListener;
    readonly List<GameRef> switchedOff = new();
    DateTime nextListenerCheck;
    bool listenerFailed;
    // The sound-effect buses the clip hears: locked (so their channel groups exist), each tapped once FMOD has made its group.
    readonly List<(nint Bus, string Path)> buses = new(), waiting = new();

    public GameAudio(Action<string> log) => this.log = log;

    /// <summary>The tap on the game's mix, once started.</summary>
    public FmodTap? Tap { get; private set; }

    /// <summary>Starts listening to the game's mix (once FMOD is up; tried once). The tap, or null.</summary>
    public FmodTap? Start()
    {
        if (Tap is not null || tried) return Tap;
        tried = true;
        try
        {
            // The Studio system from FMOD for Unity's RuntimeManager; FMOD checks the handle itself
            // (IsValid) before anything uses it, and gives the core system from it.
            var k = Il2Cpp.RequireClass("FMODUnity.dll", "FMODUnity.RuntimeManager");
            var boxed = k.Method("get_StudioSystem", 0).Invoke(0);
            var studio = boxed == 0 ? 0 : *(nint*)Il2CppApi.object_unbox(boxed);
            if (studio == 0 || FMOD_Studio_System_IsValid(studio) == 0) { log("game sound: FMOD isn't running: clips will be silent"); return null; }
            if (FMOD_Studio_System_GetCoreSystem(studio, out var core) != 0 || core == 0) { log("game sound: FMOD has no core system: clips will be silent"); return null; }
            var kept = FmodTap.SoundBuses(studio, out var leftOut);
            Tap = FmodTap.Attach(core, fromSources: kept.Count > 0, out var note);
            foreach (var b in kept)
                if (FMOD_Studio_Bus_LockChannelGroup(b.Bus) == 0) { buses.Add(b); waiting.Add(b); }
            log(kept.Count > 0
                ? $"game sound: {note}; the clip hears {string.Join(", ", kept.Select(b => b.Path[5..]))} (not {string.Join(", ", leftOut)})"
                : $"game sound: {note}; no buses found, the clip hears the whole mix");
            Poll();
            return Tap;
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException or SymbolException or DllNotFoundException or EntryPointNotFoundException)
        {
            log($"game sound: {e.Message}: clips will be silent");
            return null;
        }
    }

    /// <summary>Taps the buses whose channel groups FMOD has made since (a locked bus gets its group at FMOD's next update).</summary>
    public void Poll()
    {
        if (Tap is null) return;
        for (var i = waiting.Count - 1; i >= 0; i--)
        {
            if (FMOD_Studio_Bus_GetChannelGroup(waiting[i].Bus, out var g) != 0 || g == 0) continue; // not yet
            try { Tap.AddSource(g); }
            catch (InvalidOperationException e) { log($"game sound: {waiting[i].Path}: {e.Message}"); }
            waiting.RemoveAt(i);
        }
    }

    // ---- the listener ----

    static Il2CppClass ListenerClass => Il2Cpp.RequireClass("FMODUnity.dll", "FMODUnity.StudioListener");

    /// <summary>While filming: FMOD hears from <paramref name="camera"/> (the game's listeners are switched off).</summary>
    public void ListenFrom(nint camera)
    {
        if (listenerFailed) return;
        try
        {
            var k = ListenerClass;
            if (ourListener is null || Unity.IsNull(ourListener.Target))
            {
                SwitchOffGame(k);
                ourListener?.Dispose();
                var go = Unity.Call(camera, "get_gameObject");
                var added = Il2Cpp.ClassOf(go).Method("AddComponent", "System.Type").Invoke(go, k.SystemType);
                if (added == 0) throw new InvalidOperationException("AddComponent gave nothing");
                ourListener = new GameRef(added);
                log("game sound: heard from the phone's camera");
            }
            else if (DateTime.UtcNow >= nextListenerCheck) SwitchOffGame(k); // one the game made since
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException or SymbolException)
        {
            log($"game sound: couldn't move the listener ({e.Message}): it's heard from the game's camera");
            ListenFromGame();
            listenerFailed = true;
        }
    }

    void SwitchOffGame(Il2CppClass k)
    {
        nextListenerCheck = DateTime.UtcNow.AddSeconds(1);
        foreach (var l in Unity.FindObjects(k))
        {
            if (Unity.IsNull(l) || (ourListener is not null && l == ourListener.Target)) continue;
            if (!Unity.Call<bool>(l, "get_enabled")) continue;
            UnityProperties.Set(l, "set_enabled", false);
            switchedOff.Add(new GameRef(l));
        }
    }

    /// <summary>Not filming: the game's listeners back as they were.</summary>
    public void ListenFromGame()
    {
        listenerFailed = false;
        if (ourListener is null && switchedOff.Count == 0) return;
        Cleanup.Run(
            () => { if (ourListener is { } o && !Unity.IsNull(o.Target)) Unity.Destroy(o.Target); },
            () =>
            {
                foreach (var l in switchedOff)
                    if (!Unity.IsNull(l.Target)) UnityProperties.Set(l.Target, "set_enabled", true);
            });
        ourListener?.Dispose();
        ourListener = null;
        foreach (var l in switchedOff) l.Dispose();
        switchedOff.Clear();
    }

    public void Dispose()
    {
        ListenFromGame();
        Tap?.Dispose();
        Tap = null;
        foreach (var b in buses) FMOD_Studio_Bus_UnlockChannelGroup(b.Bus);
        buses.Clear();
        waiting.Clear();
    }
}
