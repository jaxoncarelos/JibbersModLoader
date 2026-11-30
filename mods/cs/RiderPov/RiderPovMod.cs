using System.Text.Json.Nodes;
using Jibbers.Sdk;
using Jibbers.Sdk.Game.Camera;
using Jibbers.Sdk.Game.Event;
using Jibbers.Sdk.Symbols;

namespace RiderPov;

/// <summary>
/// First person from the rider's eyes, looking where a rider looks: down the line, at a jump's lip and
/// then its landing, at the end of a rail, and at the landing all through a spin or flip.
/// The decisions live in <see cref="GazeDirector"/>; this class only connects it to the game.
/// </summary>
public sealed class RiderPovMod : JibbersMod
{
    public override string Id => "rider_pov";
    public override string Name => "Rider POV";
    public override string Author => "Jaxon";
    public override string Description => "First person through your own eyes: the view is your head, so flips and spins turn it, steadied like your inner ear does, with your eyes going to the snow ahead, a jump's lip and landing, the end of a rail. F8 to switch on or off.";

    [KeyBinding("Switch the POV on / off", Key.F8, Key = "toggle_key", Section = "General")]
    public Key ToggleKey { get; private set; }

    [Choice("Where the eyes go", "Smart (look where a rider looks)", "Smart (look where a rider looks)", "Head (locked to the head)", "Travel (where you're going)", Key = "mode", Section = "General",
        Tooltip = "Smart: your eyes stay on your line, a jump's lip then its landing, a rail's end, and spot the landing through spins and flips. Head: a plain helmet cam. Travel: always down your line.")]
    public string Mode { get; private set; } = "Smart (look where a rider looks)";

    [Slider("Look down on the snow (degrees)", 12, 0, 35, 1, Key = "look_down", Section = "Gaze",
        Tooltip = "Riders hold the head a little down: your line sits higher in the view and your ski tips show at the bottom.")]
    public double LookDown { get; private set; } = 12;

    [Slider("Look ahead (seconds)", 1.2, 0.6, 3, 0.1, Key = "look_ahead", Section = "Gaze",
        Tooltip = "How far down the slope you look while riding, in seconds of travel. Riders look one to two seconds ahead.")]
    public double LookAhead { get; private set; } = 1.2;

    [Toggle("Spot landings", Key = "spot", Section = "Gaze",
        Tooltip = "In the air your eyes catch the landing whenever it comes into view: at the end of a flip, once each time round in a spin.")]
    public bool Spot { get; private set; } = true;

    [Toggle("Look at the end of rails", Key = "rails", Section = "Gaze", Tooltip = "On the way to a rail and on it, look at its far end, then at the landing as you come off.")]
    public bool Rails { get; private set; } = true;

    [Toggle("Read jumps", Key = "jumps", Section = "Gaze", Tooltip = "On the way to a jump, look at the lip, then at the landing just before takeoff.")]
    public bool Jumps { get; private set; } = true;

    [Toggle("Look over your shoulder riding switch", Key = "shoulder", Section = "Gaze",
        Tooltip = "Riding switch, your eyes look over one shoulder towards where you're going and stay on that shoulder until you ride forwards again.")]
    public bool Shoulder { get; private set; } = true;

    [Slider("Neck turn (degrees)", 95, 50, 150, 5, Key = "neck_turn", Section = "Gaze",
        Tooltip = "How far you can look from where your shoulders face, head and eyes together. In the air and riding switch your upper back twists too: that's how long you hold the landing in each spin.")]
    public double NeckTurn { get; private set; } = 95;

    [Slider("Head turn speed (deg/s)", 500, 200, 1000, 25, Key = "head_turn_speed", Section = "Gaze",
        Tooltip = "How fast your head can swing round in the air to find the landing again. It speeds up and slows down smoothly; your eyes do the quick part.")]
    public double HeadSpeed { get; private set; } = 500;

    [Slider("Steadiness", 0.6, 0, 1, 0.05, Key = "steadiness", Section = "Comfort",
        Tooltip = "How much of the body's shake is removed, like your inner ear does. Fast moves like flips always come through.")]
    public double Steadiness { get; private set; } = 0.6;

    [Slider("Level horizon on the snow", 0.7, 0, 1, 0.05, Key = "level", Section = "Comfort",
        Tooltip = "How much of the tilt is removed while riding. In the air the view turns over with you in flips and corks.")]
    public double Level { get; private set; } = 0.7;

    [Toggle("Third person while crashing", false, Key = "crash_third_person", Section = "Comfort", Tooltip = "The game's camera takes over while you lie in the snow after a crash, then the POV comes back.")]
    public bool CrashCamera { get; private set; }

    [Slider("Field of view", 95, 60, 130, 1, Key = "fov", Section = "View")]
    public double FieldOfView { get; private set; } = 95;

    [Slider("Eye height above the head bone (m)", 0.12, -0.1, 0.4, 0.01, Key = "eye_up", Section = "View")]
    public double EyeUp { get; private set; } = 0.12;

    [Slider("Eye forward of the head bone (m)", 0.1, -0.1, 0.4, 0.01, Key = "eye_forward", Section = "View")]
    public double EyeForward { get; private set; } = 0.1;

    [Toggle("Hide the head and helmet", Key = "hide_head", Section = "View")]
    public bool HideHead { get; private set; } = true;

    static readonly FieldRef CameraMode = new("camera.follow.mode");

    readonly GazeDirector director = new();
    UnityWorld? world;
    UnityRider? rider;
    PovCamera? camera;
    PovTrace? trace;
    PovOptions options = new();
    volatile bool on;
    volatile bool optionsChanged = true;
    bool applied, unloaded;
    string status = "off";
    string? loggedReason;
    int loggedRail, railLogs;
    PovShot lastShot;
    float grace;
    /// <summary>How long a passing hiccup (a frame without the rider, a blip of another camera state) keeps the POV.</summary>
    const float GraceSeconds = 0.3f;

    public override void OnLoad()
    {
        world = new UnityWorld();
        rider = new UnityRider(Log);
        camera = new PovCamera(Log);
        try
        {
            trace = new PovTrace();
        }
        catch (Exception error)
        {
            Log("rider POV: no diagnostic trace: " + error.Message);
        }
        Input.OnSetting(this, "toggle_key", () =>
        {
            if (!Input.Typing)
                on = !on;
        });
        Follow.LateUpdateMethod.Around((self, original) =>
        {
            original();
            if (!unloaded)
                Frame(self);
        });
        ChangeScene.Subscribe(_ => MainThread.Run(() =>
        {
            director.Reset();
            world?.Forget();
        }));
        Log("rider POV ready; F8 to switch on");
    }

    PovOptions ReadOptions() => new()
    {
        Mode = Mode.StartsWith("Head", StringComparison.Ordinal) ? GazeMode.Head : Mode.StartsWith("Travel", StringComparison.Ordinal) ? GazeMode.Travel : GazeMode.Smart,
        LookAheadSeconds = (float)LookAhead,
        LookDown = (float)LookDown,
        SpotLandings = Spot,
        FollowRails = Rails,
        ReadJumps = Jumps,
        LookOverShoulder = Shoulder,
        NeckTurn = (float)NeckTurn,
        HeadSpeed = (float)HeadSpeed,
        Steadiness = (float)Steadiness,
        LevelOnSnow = (float)Level,
        ThirdPersonWhenCrashing = CrashCamera,
        FieldOfView = (float)FieldOfView,
        EyeUp = (float)EyeUp,
        EyeForward = (float)EyeForward,
    };

    void Frame(nint follow)
    {
        if (world is null || rider is null || camera is null)
            return;
        try
        {
            if (!Enabled || !on)
            {
                Stand(on ? "disabled" : "off", now: true);
                return;
            }
            if (Blocked(follow) is { } blocked)
            {
                Stand(blocked);
                return;
            }
            if (optionsChanged)
            {
                optionsChanged = false;
                options = ReadOptions();
            }
            var view = new Follow(follow);
            world.Mask = view.GroundLayer == 0 ? -5 : view.GroundLayer;
            var dt = Unity.DeltaTime;
            world.Tick(dt);
            if (rider.Read(view.Target.Ptr, world, dt) is not { } frame)
            {
                Stand("the rider's bones aren't there");
                return;
            }
            if (world.Rider != rider.Character)
            {
                world.Forget();   // colliders were judged against the previous rider
                world.Rider = rider.Character;
            }
            var shot = director.Update(frame, world, options);
            trace?.Add(frame, shot, director, world.SelfHits);
            if (director.RailSurface != loggedRail)
            {
                loggedRail = director.RailSurface;
                if (loggedRail != 0 && railLogs++ < 30)
                    Log($"rider POV: riding a rail: {world.NameOf(loggedRail)}, its end {(director.RailEnd is { } end ? (end - frame.Hips).Length() : 0):0.0} m away");
            }
            if (!shot.Active)
            {
                Stand(director.HandBackReason ?? "crashing", now: true);
                return;
            }
            if (!camera.Attach(follow))
            {
                Stand("the follow camera has no Camera");
                return;
            }
            applied = true;   // before touching the camera, so a failure half way still gives everything back
            camera.Apply(shot, rider.HeadBone, HideHead);
            lastShot = shot;
            grace = GraceSeconds;
            if (loggedReason is not null)
            {
                Log("rider POV: back in first person");
                loggedReason = null;
            }
            status = $"{shot.Phase}{(shot.Spotting ? ", spotting" : "")}";
        }
        catch (Exception error)
        {
            on = false;
            Stand("stopped: " + error.Message);
            Log("rider POV stopped safely: " + error);
        }
    }

    /// <summary>Why the POV can't drive the camera now (a menu, a replay, photo mode, another camera), or null.</summary>
    static string? Blocked(nint follow)
    {
        if (follow == 0)
            return "no follow camera";
        if (!Input.GameFocused)
            return "the game isn't focused";
        if (Input.Typing)
            return "typing";
        var view = new Follow(follow);
        if (view.IsDead())
            return "no follow camera";
        if (view.PhotoMode)
            return "photo mode";
        if (view.LockInput)
            return "the game locked the camera (menu or cutscene)";
        if (Unity.DeltaTime <= 1e-4f)
            return "paused";
        var mode = CameraMode.Get<int>(follow);
        return mode == (int)CamState.Follow ? null : $"the game switched camera (state {mode})";
    }

    /// <summary>
    /// Gives the game its camera back. Passing hiccups are ridden out for a moment on the last view, so the
    /// POV doesn't flash to third person; every real hand-back is logged with its reason.
    /// </summary>
    void Stand(string why, bool now = false)
    {
        status = why;
        if (!applied)
            return;
        if (!now && grace > 0 && camera is not null)
        {
            grace -= MathF.Max(UnscaledDelta(), 0.001f);
            camera.Apply(lastShot, rider?.HeadBone ?? 0, HideHead);
            return;
        }
        applied = false;
        camera?.Release();
        trace?.Flush();
        if (why != loggedReason && why != "off")
            Log($"rider POV: third person ({why})");
        loggedReason = why;
    }

    static float UnscaledDelta()
    {
        try
        {
            return Jibbers.Sdk.Interop.Il2Cpp.Unbox<float>(Unity.CallStatic(Unity.Class("UnityEngine.Time"), "get_unscaledDeltaTime"));
        }
        catch
        {
            return 1f / 60;
        }
    }

    public override void OnSettingChanged(string key, JsonNode value)
    {
        optionsChanged = true;
        if (key == "enabled" && !Enabled)
            MainThread.Run(() => Stand("disabled"));
    }

    public override JsonNode? OnCommand(string command, JsonObject request)
    {
        if (command == "rider_pov.toggle")
        {
            on = !on;
            return new JsonObject { ["on"] = on };
        }
        if (command != "rider_pov.status")
            return null;
        var landing = director.PredictedLanding;
        return new JsonObject
        {
            ["on"] = on,
            ["status"] = status,
            ["phase"] = director.Phase.ToString(),
            ["airborne"] = director.Airborne,
            ["speed"] = director.Velocity.Length(),
            ["gravity"] = director.Gravity,
            ["spin"] = director.Debug.Spin,
            ["switch"] = director.Switch ? (director.ShoulderSide > 0 ? "right shoulder" : "left shoulder") : "no",
            ["landing"] = landing is { } l ? $"{l.Point.X:0.0} {l.Point.Y:0.0} {l.Point.Z:0.0} in {l.Seconds:0.00}s" : null,
            ["railEnd"] = director.RailEnd is { } r ? $"{r.X:0.0} {r.Y:0.0} {r.Z:0.0}" : null,
        };
    }

    public override void OnUnload()
    {
        unloaded = true;
        MainThread.Run(() => Cleanup.Run(() => camera?.Dispose(), () => rider?.Dispose()));
    }
}
