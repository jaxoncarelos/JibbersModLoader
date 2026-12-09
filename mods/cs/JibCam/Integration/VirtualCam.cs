using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using Jibbers.Sdk.Symbols;
using JibCam.Imaging;
using Follow = Jibbers.Sdk.Game.Camera.Follow;
using ReplayRecorder = Jibbers.Sdk.Game.Replay.Recorder;

namespace JibCam.Integration;

/// <summary>
/// The phone's camera in the replay: a camera of our own (the game's is left alone), aimed by the
/// phone itself (its gyro: tilt as the phone is tilted, heading offset to the replay), nudged by
/// drags, moved by tap-and-hold teleports and the lift buttons, and able to keep the rider in shot.
/// It renders 60 times a second into a texture that is read back from the GPU without stalling the
/// game, then goes to the phone as JPEGs (encoded on a thread of its own) and into MP4 clips.
/// Main thread only.
/// </summary>
internal sealed unsafe class VirtualCam : IDisposable
{
    const float BaseFov = 60, MoveSpeed = 5, ShotsPerSecond = ClipRecorder.Fps, EyeHeight = 1.6f;
    const int JpegQuality = 70;

    readonly Action<string> log;
    readonly Stopwatch clock = Stopwatch.StartNew();
    public readonly ClipRecorder Recorder;
    /// <summary>The game's sound (FMOD), heard from this camera while filming, for the clips.</summary>
    public readonly GameAudio Sound;
    GameRef? camera, video, small, readTex;
    (int W, int H) smallSize;

    // Where the camera is and looks. Yaw/pitch in degrees (yaw 0 = +Z, pitch up +).
    Vector3 pos, vel;
    float yaw, pitch, wantYaw, wantPitch, fov;
    bool faceRider;
    Quaternion rot = Quaternion.Identity;
    // Gyro: the camera turns as the phone does; only its heading is offset (to the replay, by drags,
    // to face the rider). Its tilt is the phone's own tilt (plus vertical drags).
    float yawOffset, pitchOffset;
    bool gyroAligned;
    bool placed;
    Vector3? lastRider;
    bool wantVertical;

    // Capture: render on 60 slots a second, read back the frame after, pick up a frame or few later.
    readonly GpuReadback? gpu;
    readonly List<GpuReadback.Pending> pending = new();
    double nextShotAt;
    bool shotRendered;
    long shotTimestamp, shotMs;
    readonly BlockingCollection<(byte[] Bgra, int Length, int W, int H, long Ms)> toJpeg = new(2);
    Thread? jpegThread;
    PhoneLink? publishTo;
    DateTime? savedAt;
    string lastNote = "";
    DateTime messageAt;

    public bool Active { get; private set; }
    public bool Following { get; private set; }
    public bool Vertical { get; private set; }
    public DateTime? RecordingSince { get; private set; }
    public bool JustSaved => savedAt is { } s && (DateTime.UtcNow - s).TotalSeconds < 5;
    /// <summary>A short note for the phone, shown for a few seconds.</summary>
    public string Message { get; private set; } = "";
    /// <summary>What the camera films (a render texture), or 0.</summary>
    public nint Picture => Active && Alive(video) ? video!.Target : 0;
    public (int W, int H) VideoSize { get; private set; }

    public VirtualCam(Action<string> log)
    {
        this.log = log;
        Recorder = new ClipRecorder(log);
        Sound = new GameAudio(log);
        gpu = new GpuReadback();
        log(gpu.Supported ? "pictures read back from the GPU in the background" : "this PC can't read the GPU in the background: pictures are copied the slow way");
    }

    static bool Alive(GameRef? r) => r is not null && !Unity.IsNull(r.Target);

    static void TryCall(nint o, string method)
    {
        var m = Il2Cpp.ClassOf(o).Method(method, 0);
        if (!m.IsNull) m.Invoke(o);
    }

    void Say(string message)
    {
        Message = message;
        messageAt = DateTime.UtcNow;
        log(message);
    }

    void Note(string message)
    {
        if (message == lastNote) return;
        lastNote = message;
        log($"camera: {message}");
    }

    // ---- replay lifetime ----

    /// <summary>A replay opened: the camera starts again where the game's camera is, aim unlocked.</summary>
    public void EnterReplay()
    {
        placed = false;
        lastRider = null;
        faceRider = false;
    }

    /// <summary>Stops filming (the phone left, the replay closed): the clip is finished and our camera stops rendering.</summary>
    public void Hold()
    {
        if (RecordingSince is not null) StopRecording();
        Sound.ListenFromGame();
        DropPending();
        shotRendered = false;
        if (!Active) return;
        Active = false;
        if (Alive(camera)) UnityProperties.Set(camera!.Target, "set_enabled", false);
    }

    void DropPending()
    {
        foreach (var p in pending) GpuReadback.Release(p);
        pending.Clear();
    }

    public void Leave()
    {
        Hold();
        placed = false;
        lastRider = null;
    }

    // ---- recording ----

    void ToggleRecording()
    {
        if (RecordingSince is not null)
        {
            StopRecording();
            Say("Saving…");
            return;
        }
        if (!Alive(video)) return;
        try
        {
            var path = Recorder.Start(VideoSize.W, VideoSize.H, Sound.Start());
            RecordingSince = DateTime.UtcNow;
            savedAt = null;
            log($"recording to {path}");
        }
        catch (InvalidOperationException e)
        {
            log($"couldn't start recording: {e.Message}");
            Say("Couldn't start recording");
        }
    }

    void StopRecording()
    {
        Recorder.Stop();
        RecordingSince = null;
        savedAt = DateTime.UtcNow;
    }

    // ---- the game's camera and ours ----

    nint GameCamera(nint follow)
    {
        var main = Unity.MainCamera;
        if (main != 0 && !Unity.IsNull(main) && !(Alive(camera) && main == camera!.Target)) return main;
        if (follow == 0 || Unity.IsNull(follow)) return 0;
        var found = Unity.GetComponentsInChildren(follow, Unity.Class("UnityEngine.Camera"), includeInactive: false);
        return found.FirstOrDefault(c => !Unity.IsNull(c) && !(Alive(camera) && c == camera!.Target));
    }

    /// <summary>The game camera's look on ours: <c>Camera.CopyFrom</c> where this build kept it, else the settings that matter.</summary>
    static void CopyLook(nint from, nint to)
    {
        var k = Il2Cpp.ClassOf(to);
        var copy = k.Method("CopyFrom", 1);
        if (!copy.IsNull)
        {
            copy.Invoke(to, from);
            return;
        }
        void Same<T>(string name) where T : unmanaged
        {
            var get = k.Method("get_" + name, 0);
            if (get.IsNull || k.Method("set_" + name, 1).IsNull) return;
            UnityProperties.Set(to, "set_" + name, get.Invoke<T>(from));
        }
        Same<int>("cullingMask");
        Same<int>("clearFlags");
        Same<Color>("backgroundColor");
        Same<float>("farClipPlane");
        Same<bool>("allowHDR");
        Same<bool>("useOcclusionCulling");
    }

    /// <summary>URP's per-camera settings (post-processing, anti-aliasing) copied, so the picture looks like the game's.</summary>
    void CopyUrp(nint from, nint to)
    {
        try
        {
            var k = Unity.Class("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData");
            if (k.IsNull) return;
            var src = Unity.GetComponent(from, k);
            if (src == 0 || Unity.IsNull(src)) return;
            var dst = Unity.GetComponent(to, k);
            if (dst == 0 || Unity.IsNull(dst))
            {
                var go = Unity.Call(to, "get_gameObject");
                dst = Il2Cpp.ClassOf(go).Method("AddComponent", "System.Type").Invoke(go, k.SystemType);
            }
            if (dst == 0) return;
            var dk = Il2Cpp.ClassOf(dst);
            void Same<T>(string name) where T : unmanaged
            {
                var get = dk.Method("get_" + name, 0);
                if (get.IsNull || dk.Method("set_" + name, 1).IsNull) return;
                UnityProperties.Set(dst, "set_" + name, get.Invoke<T>(src));
            }
            Same<bool>("renderPostProcessing");
            Same<int>("antialiasing");
            Same<int>("antialiasingQuality");
            Same<bool>("renderShadows");
            Same<bool>("dithering");
            Same<int>("volumeLayerMask");
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException or MissingMemberException)
        {
            Note($"couldn't copy the game's post-processing: {e.Message}");
        }
    }

    nint Camera(nint game)
    {
        if (Alive(camera)) return camera!.Target;
        using var go = OwnedGameObject.Create("Mod_JibCam");
        Unity.CallStatic(Unity.Class("UnityEngine.Object"), "DontDestroyOnLoad", go.Target);
        var cam = go.AddComponent("UnityEngine.Camera");
        CopyLook(game, cam);
        CopyUrp(game, cam);
        UnityProperties.Set(cam, "set_nearClipPlane", 0.05f);
        UnityProperties.Set(cam, "set_depth", Unity.Call<float>(game, "get_depth") - 1);
        UnityProperties.Set(cam, "set_enabled", false);
        camera = new GameRef(cam);
        VideoSize = default;
        log("phone camera made");
        go.AttachTo(0); // kept: the camera lives on in DontDestroyOnLoad
        return cam;
    }

    static nint NewRenderTexture(int w, int h, int depth)
    {
        var k = Unity.Class("UnityEngine.RenderTexture");
        var rt = k.New();
        k.Method(".ctor", "System.Int32", "System.Int32", "System.Int32").Invoke(rt, (nint)(&w), (nint)(&h), (nint)(&depth));
        TryCall(rt, "Create");
        Unity.CallStatic(Unity.Class("UnityEngine.Object"), "DontDestroyOnLoad", rt);
        return rt;
    }

    static void Free(ref GameRef? texture)
    {
        if (Alive(texture))
        {
            TryCall(texture!.Target, "Release");
            Unity.Destroy(texture.Target);
        }
        texture?.Dispose();
        texture = null;
    }

    /// <summary>The camera's texture at the clip's size (made again when the size or shape changes, never mid-clip).</summary>
    nint Video(string quality, nint cam)
    {
        var want = CamMath.VideoSize(quality, Vertical);
        if (Alive(video) && (RecordingSince is not null || VideoSize == want)) return video!.Target;
        if (Alive(camera)) Unity.Call(camera!.Target, "set_targetTexture", (nint)0);
        Free(ref video);
        video = new GameRef(NewRenderTexture(want.W, want.H, 24));
        VideoSize = want;
        Unity.Call(cam, "set_targetTexture", video.Target);
        if (!Il2Cpp.ClassOf(cam).Method("ResetAspect", 0).IsNull) TryCall(cam, "ResetAspect");
        log($"filming at {want.W}x{want.H}");
        return video.Target;
    }

    // ---- the rider ----

    /// <summary>The rider's position: what the game camera follows, else the replay's ragdoll.</summary>
    static Vector3? RiderPosition(nint follow)
    {
        try
        {
            if (follow != 0 && !Unity.IsNull(follow))
            {
                var t = new Follow(follow).Target.Ptr;
                if (t != 0 && !Unity.IsNull(t)) return Unity.Position(t);
            }
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or SymbolException) { }
        try
        {
            var rec = ReplayRecorder.Instance;
            if (!rec.IsNull && rec.Ragdoll is { IsNull: false } r && !Unity.IsNull(r.Ptr)) return Unity.Position(r.Ptr);
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or SymbolException) { }
        return null;
    }

    // ---- aiming ----

    static (float Yaw, float Pitch) Angles(Vector3 dir)
    {
        var d = CamMath.Normalize(dir, new(0, 0, 1));
        return (MathF.Atan2(d.X, d.Z) * 180 / MathF.PI, MathF.Asin(Math.Clamp(d.Y, -1, 1)) * 180 / MathF.PI);
    }

    static Quaternion FromAngles(float yawDeg, float pitchDeg)
    {
        float y = yawDeg * MathF.PI / 180, p = pitchDeg * MathF.PI / 180;
        return CamMath.LookRotation(new(MathF.Sin(y) * MathF.Cos(p), MathF.Sin(p), MathF.Cos(y) * MathF.Cos(p)), new(0, 1, 0));
    }

    /// <summary>
    /// The offsets (heading, tilt) that put <paramref name="toTarget"/> in the middle of the picture
    /// with the phone held as it is: the tilt first (the offset tilts about the phone's own sideways
    /// axis), the least that reaches the target's height; then the heading.
    /// </summary>
    internal static (float Yaw, float Pitch) FaceOffsets(Quaternion phone, Vector3 toTarget)
    {
        var (wantYaw, wantPitch) = Angles(toTarget);
        Vector3 f = CamMath.Rotate(phone, new(0, 0, 1)), u = CamMath.Rotate(phone, new(0, 1, 0));
        // Tilted up by p, the view's height is sin(p)·u.y + cos(p)·f.y = R·sin(p + phi).
        float pitchOffset = 0, r = MathF.Sqrt(u.Y * u.Y + f.Y * f.Y);
        if (r > 1e-3f)
        {
            var phi = MathF.Atan2(f.Y, u.Y);
            var a = MathF.Asin(Math.Clamp(MathF.Sin(wantPitch * MathF.PI / 180) / r, -1, 1));
            float p1 = Wrap((a - phi) * 180 / MathF.PI), p2 = Wrap((MathF.PI - a - phi) * 180 / MathF.PI);
            pitchOffset = Math.Clamp(Math.Abs(p1) <= Math.Abs(p2) ? p1 : p2, -80, 80);
        }
        var (heading, _) = Angles(CamMath.Rotate(CamMath.Mul(phone, CamMath.PitchUp(pitchOffset)), new(0, 0, 1)));
        return (Wrap(wantYaw - heading), pitchOffset);
    }

    static float Wrap(float a) => ((a % 360) + 540) % 360 - 180;

    void SnapTo(nint game)
    {
        var tr = Unity.Transform(game);
        pos = Unity.Call<Vector3>(tr, "get_position");
        (yaw, pitch) = Angles(CamMath.Rotate(Unity.Call<Quaternion>(tr, "get_rotation"), new(0, 0, 1)));
        (wantYaw, wantPitch) = (yaw, pitch);
        vel = default;
        rot = FromAngles(yaw, pitch);
        gyroAligned = false;
        pitchOffset = 0;
        fov = 0;
        lastRider = null;
        placed = true;
    }

    void Apply(string command, nint game, Vector3? rider)
    {
        if (PhoneLink.TryTeleport(command, out var tx, out var ty))
        {
            Teleport(tx, ty);
            return;
        }
        switch (command)
        {
            case "record":
                ToggleRecording();
                break;
            case "recenter":
                gyroAligned = false;
                break;
            case "snap":
                SnapTo(game);
                break;
            case "follow":
                Following = !Following;
                lastRider = null;
                break;
            case "rider":
            case "lock":
                // Like a map's recenter button, once: turn to face the rider. Only the heading
                // changes (the tilt stays the phone's); from then on the phone aims as before.
                if (rider is null) Say("No rider found");
                else faceRider = true;
                break;
            case "vertical":
                wantVertical = !wantVertical;
                break;
            case "portrait":
                wantVertical = true;
                break;
            case "landscape":
                wantVertical = false;
                break;
        }
    }

    // ---- teleport ----

    /// <summary>Moves the camera to where the picture's point (<paramref name="x"/>, <paramref name="y"/>) hits the ground, at eye height.</summary>
    void Teleport(float x, float y)
    {
        var aspect = VideoSize.H > 0 ? (float)VideoSize.W / VideoSize.H : 16f / 9;
        var dir = CamMath.RayThrough(rot, fov > 0 ? fov : BaseFov, aspect, x, y);
        if (Ground(pos, dir) is not { } hit) { Say("Can't move there"); return; }
        pos = hit + new Vector3(0, EyeHeight, 0);
        vel = default;
        lastRider = null;
    }

    /// <summary>Where a ray from <paramref name="from"/> first meets the world: physics colliders, else the terrain.</summary>
    Vector3? Ground(Vector3 from, Vector3 dir)
    {
        try
        {
            var physics = Unity.Class("UnityEngine.Physics");
            var raycast = physics.Method("Raycast", "UnityEngine.Vector3", "UnityEngine.Vector3", "UnityEngine.RaycastHit&", "System.Single");
            if (!raycast.IsNull)
            {
                var hit = stackalloc byte[64]; // RaycastHit: point first
                var (o, d, max) = (from, dir, 2000f);
                var r = raycast.Invoke(0, (nint)(&o), (nint)(&d), (nint)hit, (nint)(&max));
                if (r != 0 && Il2Cpp.Unbox<bool>(r)) return *(Vector3*)hit;
            }
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException) { Note($"raycast: {e.Message}"); }
        try
        {
            // The terrain: march along the ray until it's under the ground, then home in.
            var terrain = Unity.CallStatic(Unity.Class("UnityEngine.Terrain"), "get_activeTerrain");
            if (terrain == 0 || Unity.IsNull(terrain)) return null;
            var baseY = Unity.Position(terrain).Y;
            float Below(Vector3 p) => p.Y - (baseY + Unity.Call<float>(terrain, "SampleHeight", (nint)(&p)));
            float a = 0, step = 1;
            for (var t = step; t < 1500; t += step, step *= 1.04f)
            {
                if (Below(from + dir * t) > 0) { a = t; continue; }
                for (var i = 0; i < 20; i++)
                {
                    var mid = (a + t) / 2;
                    if (Below(from + dir * mid) > 0) a = mid; else t = mid;
                }
                var p = from + dir * t;
                return new Vector3(p.X, baseY + Unity.Call<float>(terrain, "SampleHeight", (nint)(&p)), p.Z);
            }
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException) { Note($"terrain: {e.Message}"); }
        return null;
    }

    /// <summary>One frame of filming (the FollowCam.LateUpdate pre-hook, in a replay, with the phone connected).</summary>
    public void Frame(nint follow, string quality, string preview, PhoneLink link)
    {
        var game = GameCamera(follow);
        if (game == 0) throw new InvalidOperationException("no game camera");
        var cam = Camera(game);
        if (RecordingSince is null) Vertical = wantVertical; // the shape changes between clips, never during one
        var rt = Video(quality, cam);
        if (!placed) SnapTo(game);
        var rider = RiderPosition(follow);
        while (link.NextCommand(out var c)) Apply(c, game, rider);
        if (link.Input() is not { } p) return; // nothing from the phone yet

        var dt = Math.Clamp(Il2Cpp.Unbox<float>(Unity.CallStatic(Unity.Class("UnityEngine.Time"), "get_unscaledDeltaTime")), 0, 0.1f);
        var (dragYaw, dragPitch) = link.TakeLook();

        // Ride along: the rider's movement moves the camera too.
        if (Following && rider is { } r)
        {
            if (lastRider is { } before && CamMath.Length(r - before) < 50) pos += r - before; // not across a scrub
            lastRider = r;
        }
        else lastRider = null;

        // Walking (from older pages) and the lift buttons, eased in and out.
        float y = yaw * MathF.PI / 180;
        Vector3 flat = new(MathF.Sin(y), 0, MathF.Cos(y)), right = new(flat.Z, 0, -flat.X);
        var wantVel = (right * p.MoveX + flat * p.MoveY + new Vector3(0, p.Lift, 0)) * (MoveSpeed * p.Speed);
        vel += (wantVel - vel) * (1 - MathF.Exp(-dt * 10));
        pos += vel * dt;

        // The phone's aim replayed evenly a moment behind (Wi-Fi delivers it unevenly), else the latest.
        if (p.Gyro is not null && (link.AimNow() ?? p.Gyro) is { } g)
        {
            // The phone's own rotation in the world: its tilt is real; its heading is offset.
            var phone = CamMath.LookRotation(g.Forward, g.Up);
            var phoneHeading = CamMath.HeadingOf(phone);
            if (!gyroAligned)
            {
                yawOffset = Wrap(yaw - phoneHeading); // start facing where the camera faces
                gyroAligned = true;
            }
            pitchOffset = Math.Clamp(pitchOffset + dragPitch, -80, 80);
            if (faceRider && rider is { } target)
                (yawOffset, pitchOffset) = FaceOffsets(phone, target + new Vector3(0, 0.9f, 0) - pos);
            yawOffset = Wrap(yawOffset + dragYaw);
            // Straight from the phone, no easing: the camera turns exactly as the phone turns.
            rot = CamMath.Mul(CamMath.Mul(CamMath.Yaw(yawOffset), phone), CamMath.PitchUp(pitchOffset));
            (yaw, pitch) = Angles(CamMath.Rotate(rot, new(0, 0, 1)));
            (wantYaw, wantPitch) = (yaw, pitch);
        }
        else
        {
            // No motion sensors: drags aim; the rider button turns to face the rider once.
            gyroAligned = false;
            if (faceRider && rider is { } target)
            {
                var (ty, tp) = Angles(target + new Vector3(0, 0.9f, 0) - pos);
                (wantYaw, wantPitch) = (ty, Math.Clamp(tp, -89, 89));
            }
            wantYaw += dragYaw;
            wantPitch = Math.Clamp(wantPitch + dragPitch, -89, 89);
            yaw = Wrap(wantYaw);
            pitch = wantPitch;
            wantYaw = yaw;
            rot = FromAngles(yaw, pitch);
        }

        faceRider = false;

        var fovWant = Math.Clamp(BaseFov / p.Zoom, 7, 120);
        fov = fov == 0 ? fovWant : fov + (fovWant - fov) * (1 - MathF.Exp(-dt * 14));

        var tr = Unity.Transform(cam);
        var (at, q) = (pos, rot);
        Unity.Call(tr, "SetPositionAndRotation", (nint)(&at), (nint)(&q));
        UnityProperties.Set(cam, "set_fieldOfView", fov);
        Active = true;
        Sound.Start();
        Sound.Poll();
        Sound.ListenFrom(cam);

        Capture(cam, rt, preview, link);
        if (Message.Length > 0 && (DateTime.UtcNow - messageAt).TotalSeconds > 4) Message = "";
    }

    // ---- pictures ----

    /// <summary>
    /// The camera renders on 60 slots a second only (no more, however fast the game runs).
    /// The frame after a render, its picture is asked of the GPU (a small copy for the phone, the full
    /// one for a clip); a frame or few later it arrives and is handed to the JPEG thread and the
    /// recorder. Nothing here waits for the GPU.
    /// </summary>
    void Capture(nint cam, nint rt, string preview, PhoneLink link)
    {
        publishTo = link;
        var now = clock.Elapsed.TotalSeconds;

        // Pictures that arrived.
        for (var i = 0; i < pending.Count; i++)
        {
            var job = pending[i];
            var state = gpu!.Poll(job, out var pixels, out var length);
            if (state == GpuReadback.State.Waiting) continue;
            pending.RemoveAt(i--);
            if (state == GpuReadback.State.Ready)
            {
                if (job.Tag is "clip") Recorder.Add(pixels, length, job.Time);
                else ToJpeg(pixels, length, job.Width, job.Height, job.Time);
            }
            else Note("a picture got lost on the GPU");
            GpuReadback.Release(job);
        }

        // Last frame rendered a shot: ask for it.
        if (shotRendered)
        {
            shotRendered = false;
            var small = Small(preview, rt);
            if (gpu is { Supported: true } && pending.Count < 16)
            {
                pending.Add(gpu.Request(small, smallSize.W, smallSize.H, shotMs, null));
                if (RecordingSince is not null) pending.Add(gpu.Request(rt, VideoSize.W, VideoSize.H, shotTimestamp, "clip"));
            }
            else
            {
                // The slow way: ReadPixels, which waits for the GPU.
                try { link.PublishFrame(EncodeNow(small), shotMs); }
                catch (Exception e) when (e is InvalidOperationException or Il2CppException or MissingMethodException) { Note($"preview: {e.Message}"); }
                if (RecordingSince is not null)
                {
                    try { Recorder.Capture(rt); }
                    catch (InvalidOperationException e) { Note($"recording: {e.Message}"); }
                }
            }
        }

        // Render this frame if a slot is due.
        // A frame a little early still takes its slot: with the game at about 60 fps, a strict check
        // would skip one now and then (and the clip would repeat a frame there).
        var due = now >= nextShotAt - 0.3 / ShotsPerSecond;
        if (due)
        {
            nextShotAt = now - nextShotAt > 0.1 ? now + 1 / ShotsPerSecond : Math.Max(nextShotAt, now - 0.3 / ShotsPerSecond) + 1 / ShotsPerSecond;
            shotRendered = true;
            shotTimestamp = Stopwatch.GetTimestamp();
            shotMs = link.NowMs;
        }
        UnityProperties.Set(cam, "set_enabled", due);
    }

    /// <summary>The phone's small copy of the picture (a GPU blit).</summary>
    nint Small(string preview, nint rt)
    {
        var want = CamMath.PreviewSize(preview, Vertical);
        if (!Alive(small) || smallSize != want)
        {
            Free(ref small);
            readTex?.Dispose();
            readTex = null;
            small = new GameRef(NewRenderTexture(want.W, want.H, 0));
            smallSize = want;
        }
        var blit = Unity.Class("UnityEngine.Graphics").Method("Blit", "UnityEngine.Texture", "UnityEngine.RenderTexture");
        if (blit.IsNull) throw new InvalidOperationException("Graphics.Blit is missing in this game build");
        blit.Invoke(0, rt, small!.Target);
        return small.Target;
    }

    void ToJpeg(nint pixels, int length, int w, int h, long ms)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        fixed (byte* d = buffer) Buffer.MemoryCopy((void*)pixels, d, buffer.Length, length);
        if (jpegThread is null)
        {
            jpegThread = new Thread(JpegLoop) { IsBackground = true, Name = "JibCam JPEG" };
            jpegThread.Start();
        }
        // Behind? The newest picture wins.
        if (!toJpeg.TryAdd((buffer, length, w, h, ms)))
        {
            if (toJpeg.TryTake(out var old)) ArrayPool<byte>.Shared.Return(old.Bgra);
            if (!toJpeg.TryAdd((buffer, length, w, h, ms))) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    void JpegLoop()
    {
        using var encoder = new JpegEncoder();
        foreach (var (bgra, length, w, h, ms) in toJpeg.GetConsumingEnumerable())
        {
            try
            {
                if (length >= w * h * 4) publishTo?.PublishFrame(encoder.Encode(bgra.AsSpan(0, w * h * 4), w, h, JpegQuality / 100f), ms);
            }
            catch (InvalidOperationException e) { log($"camera: phone picture: {e.Message}"); }
            finally { ArrayPool<byte>.Shared.Return(bgra); }
        }
    }

    /// <summary>The slow way (no GPU readback on this PC): ReadPixels and Unity's JPEG encoder on the main thread.</summary>
    byte[] EncodeNow(nint smallRt)
    {
        var (w, h) = smallSize;
        var tk = Unity.Class("UnityEngine.Texture2D");
        if (!Alive(readTex))
        {
            readTex?.Dispose();
            var t = tk.New();
            int tw = w, th = h, format = 4; // RGBA32
            var mips = (byte)0;
            tk.Method(".ctor", "System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean").Invoke(t, (nint)(&tw), (nint)(&th), (nint)(&format), (nint)(&mips));
            readTex = new GameRef(t);
        }
        var rtk = Unity.Class("UnityEngine.RenderTexture");
        var before = Unity.CallStatic(rtk, "get_active");
        Unity.CallStatic(rtk, "set_active", smallRt);
        try
        {
            var rect = stackalloc float[4] { 0, 0, w, h };
            int x = 0, y = 0;
            var recalc = (byte)0;
            var read = tk.Method("ReadPixels", "UnityEngine.Rect", "System.Int32", "System.Int32");
            if (!read.IsNull) read.Invoke(readTex!.Target, (nint)rect, (nint)(&x), (nint)(&y));
            else tk.Method("ReadPixelsImpl", "UnityEngine.Rect", "System.Int32", "System.Int32", "System.Boolean").Invoke(readTex!.Target, (nint)rect, (nint)(&x), (nint)(&y), (nint)(&recalc));
        }
        finally
        {
            Unity.CallStatic(rtk, "set_active", before);
        }
        var encode = Unity.Class("UnityEngine.ImageConversion").Method("EncodeToJPG", "UnityEngine.Texture2D", "System.Int32");
        if (encode.IsNull) throw new InvalidOperationException("ImageConversion.EncodeToJPG is missing in this game build");
        var q = JpegQuality;
        var jpg = encode.Invoke(0, readTex!.Target, (nint)(&q));
        var n = Il2Cpp.ArrayLength(jpg);
        if (n == 0) throw new InvalidOperationException("the JPEG came back empty");
        var bytes = new byte[n];
        Marshal.Copy(Il2Cpp.ArrayData(jpg), bytes, 0, n);
        return bytes;
    }

    public void Dispose()
    {
        Active = false;
        Recorder.Stop();
        Sound.Dispose();
        DropPending();
        toJpeg.CompleteAdding();
        Cleanup.Run(
            () => { if (Alive(camera)) Unity.Destroy(Unity.Call(camera!.Target, "get_gameObject")); },
            () => Free(ref video), () => Free(ref small),
            () => { if (Alive(readTex)) Unity.Destroy(readTex!.Target); },
            () => camera?.Dispose(), () => readTex?.Dispose());
        camera = readTex = null;
    }
}
