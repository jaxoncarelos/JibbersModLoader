// Your eyes, frame by frame.
//
// What a rider looks at (eye tracking of expert skiers and freestyle coaching):
//   riding       the line about 1.2 s ahead (experts look a gate or two ahead, beginners at the snow in
//                front of them), steady; the ski tips sit at the bottom of the view.
//   winding up   the eyes stay on the takeoff and the horizon while the shoulders wind up under them.
//   approach     the lip, then the landing as you go up the takeoff.
//   spins, corks the landing, picked up over the shoulder soon after the rotation starts and held by the
//                eyes and neck while the hips keep turning; once it has gone round behind you the head
//                eases back and rides with the body until it comes round again.
//   flips        the world turns over (a neck bends far less forwards and back than it turns); the
//                landing is found as it comes back into view.
//   opening up   the last half second: the landing, over the shoulder if you land switch.
//   rails        the far end, then the landing as you come off.
//   switch       over one shoulder, turned with the upper back, the same shoulder all the way.
//
// How it moves: the shoulders set the frame (steadied, as the inner ear steadies what you see); the head
// turns from them and the eyes from the head (eye-head coordination). The eyes hold a spot while the body
// moves (vestibulo-ocular reflex), the neck partly holds the head (vestibulocollic reflex), and both are
// springs with a top speed and a top acceleration. Nothing in here switches from one frame to the next:
// every mode (in the air, riding switch, spinning, opening up, a target being in view) is a weight that
// fades in and out, so the view can only ever move smoothly.
using System.Numerics;
using static RiderPov.PovMath;

namespace RiderPov;

internal sealed class GazeDirector
{
    const float DefaultGravity = 9.81f;
    /// <summary>Seconds before reaching a lip or a rail's end when the eyes move on to the landing.</summary>
    const float CommitSeconds = 0.55f;
    const float RailExitSeconds = 0.4f;

    readonly FlightFit flight = new();
    readonly RotationSpring bodyFilter = new();
    readonly RotationFilter headFilter = new();
    readonly PointFilter eyeOffset = new() { MinCutoff = 3, Beta = 0.8f };
    readonly ViewInertia inertia = new();
    Vector3? lastHips;
    Vector3 velocity;
    Quaternion? lastBody, lastRawBody;
    Vector3 angularVelocity;
    float gravity = DefaultGravity;
    float airTimer, groundTimer, lowTimer, upTimer;
    bool airborne, crashing;
    int railId;
    float railTraceAge;
    // Rail evidence: re-checked under the feet several times a second; it takes consecutive agreeing checks.
    int railVotes;
    float railCheckAge;
    Vector3 railEnd;
    Scan scan;
    float scanAge = float.MaxValue;
    int lipSeen, railSeen;
    Landing? landing;
    int frame;
    Vector3? smoothedTarget;

    // Mode weights, 0..1, each fading in and out over time.
    float air, switchWeight, spin, opening;
    bool riddenSwitch;
    float switchTimer, shoulderSide = 1;
    float? hipsYaw;

    // Head (in the shoulders' yaw/pitch) and eyes (in the head's yaw/pitch), radians, with their speeds.
    Vector2 head, headVelocity, eyes, eyeVelocity;
    Vector3? headDirection, cameraDirection;
    PovShot last;
    /// <summary>Diagnostics: the steadied shoulders and the view before the inertia, last frame.</summary>
    public (Quaternion Body, Quaternion BeforeInertia, Quaternion Neck) Layers { get; private set; }

    public GazePhase Phase { get; private set; }
    public float Gravity => gravity;
    public Vector3 Velocity => velocity;
    public bool Airborne => airborne;
    public bool Switch => riddenSwitch;
    public float ShoulderSide => shoulderSide;
    public string? HandBackReason { get; private set; }
    public Vector3? RailEnd => OnRail ? railEnd : null;
    bool OnRail => railId != 0 && railVotes >= 2;
    /// <summary>The collider being ridden as a rail, or 0.</summary>
    public int RailSurface => OnRail ? railId : 0;
    public Landing? PredictedLanding => landing;
    /// <summary>The internal state, for the diagnostic trace.</summary>
    public (float Air, float Switch, float Spin, float Opening, Vector2 Head, Vector2 Eyes, Vector3 AngularVelocity, bool Crashing) Debug =>
        (air, switchWeight, spin, opening, head, eyes, angularVelocity, crashing);

    public void Reset()
    {
        flight.Reset();
        bodyFilter.Reset();
        headFilter.Reset();
        eyeOffset.Reset();
        lastHips = null;
        lastBody = lastRawBody = null;
        velocity = angularVelocity = Vector3.Zero;
        airTimer = groundTimer = lowTimer = upTimer = 0;
        airborne = crashing = false;
        railId = 0;
        railVotes = 0;
        railCheckAge = 0;
        scanAge = float.MaxValue;
        lipSeen = railSeen = 0;
        landing = null;
        smoothedTarget = null;
        air = switchWeight = spin = opening = 0;
        riddenSwitch = false;
        switchTimer = 0;
        hipsYaw = null;
        ResetGaze();
        Phase = GazePhase.Riding;
    }

    void ResetGaze()
    {
        head = headVelocity = eyes = eyeVelocity = Vector2.Zero;
        headDirection = cameraDirection = null;
        inertia.Reset();
    }

    public PovShot Update(in RiderFrame rider, IWorld world, PovOptions options)
    {
        var dt = rider.DeltaTime;
        if (!float.IsFinite(dt) || dt < 1e-4f)
            return last;
        dt = MathF.Min(dt, 0.1f);
        frame++;
        if (lastHips is { } previous && (rider.Hips - previous).Length() > 8)
            Reset();   // respawn or teleport

        var steadiness = Math.Clamp(options.Steadiness, 0, 1);
        headFilter.MinCutoff = 3f + (0.7f - 3f) * steadiness;
        headFilter.Beta = 0.8f + (0.35f - 0.8f) * steadiness;
        bodyFilter.Stiffness = 22 - 12 * steadiness;
        var chestForward = Normalize(rider.ChestForward, Rotate(rider.HeadRotation, Vector3.UnitZ));
        var chestUp = Normalize(rider.ChestUp, Up);
        var rawBody = LookRotation(chestForward, chestUp);
        Measure(rider, rawBody, dt);
        var body = bodyFilter.Filter(rawBody, angularVelocity, dt);
        lastBody = body;
        Classify(rider, world, dt);

        if (crashing && options.ThirdPersonWhenCrashing)
        {
            Phase = GazePhase.Crashing;
            HandBackReason = "crashed (lying on the snow)";
            smoothedTarget = null;
            ResetGaze();
            return last = last with { Active = false, Phase = GazePhase.Crashing, Target = null, Spotting = false };
        }
        HandBackReason = null;

        // The eye: the head bone plus the eye offset, filtered relative to the hips (filtering it in the
        // world would leave the eye behind the head at speed).
        var eyePoint = rider.Head + Rotate(rider.HeadRotation, new Vector3(0, options.EyeUp, options.EyeForward));
        var eye = rider.Hips + eyeOffset.Filter(eyePoint - rider.Hips, dt);
        var fov = Math.Clamp(options.FieldOfView, 40, 140);
        UpdateWeights(dt);

        if (options.Mode == GazeMode.Head)
        {
            // A plain helmet cam: the head bone, steadied and levelled on the snow.
            var helmet = headFilter.Filter(Quaternion.Normalize(rider.HeadRotation), dt);
            var forward = Rotate(helmet, Vector3.UnitZ);
            var up = Level(forward, Rotate(helmet, Vector3.UnitY), options);
            Phase = airborne ? GazePhase.Airborne : GazePhase.Riding;
            return last = new PovShot(true, eye, inertia.Follow(LookRotation(forward, up), dt), fov, Phase, null, false);
        }

        UpdateSwitch(rider, dt);
        var target = ChooseTarget(rider, world, options, eye, Rotate(body, Vector3.UnitZ), dt);
        if (target is { } wanted)
        {
            // Targets change (the snow ahead, a lip, a landing): the eyes move between them, never jump.
            var rate = 5 + 5 * air;
            smoothedTarget = smoothedTarget is { } current ? Vector3.Lerp(current, wanted, Blend(dt, rate)) : wanted;
        }

        var (rotation, spotting) = Gaze(body, eye, options, dt);
        var gazeOnly = rotation;
        // Spinning (in the air, or already on the snow) the view turns with the body, paced by the target
        // (see AirView); opening up for the landing, and otherwise on the snow, it's the head-and-eyes gaze.
        var airWeight = MathF.Max(air, spin) * (1 - opening);
        if (airWeight > 1e-3f)
        {
            var (airRotation, airSpotting) = AirView(body, eye, options);
            rotation = Quaternion.Slerp(rotation, airRotation, airWeight);
            spotting = airWeight > 0.5f ? airSpotting : spotting;
        }
        Layers = (body, rotation, gazeOnly);
        rotation = inertia.Follow(rotation, dt);
        return last = new PovShot(true, eye, rotation, fov, Phase, smoothedTarget, spotting);
    }

    /// <summary>
    /// The view in the air. Holding the landing still and then swinging round to catch up (what eyes do in
    /// real life, unseen because vision is suppressed during the swing) reads on a screen as extra spinning:
    /// a 900 felt like a 2100. So the view turns exactly as far as the body does, and the landing only paces
    /// it: the view is pulled towards the landing by <c>pull × sin(angle)</c>, which slows the turning while
    /// the landing passes through the middle of the picture and speeds it up while it's behind you, but,
    /// with the pull under one radian, never stops or reverses it. Flips and corks still turn the world over.
    /// </summary>
    (Quaternion Rotation, bool Spotting) AirView(Quaternion body, Vector3 eye, PovOptions options)
    {
        var forward = Rotate(body, Vector3.UnitZ);
        var pull = Math.Clamp(options.SpotPull, 0, 0.9f);
        var rotation = body;
        var spotting = false;
        if (smoothedTarget is { } point && pull > 0)
        {
            var toTarget = Normalize(point - eye, forward);
            var axis = Vector3.Cross(forward, toTarget) * pull;   // |axis| = pull × sin(angle)
            var angle = axis.Length();
            if (angle > 1e-5f)
                rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis / angle, angle) * body);
            spotting = Angle(Rotate(rotation, Vector3.UnitZ), toTarget) < Radians(15);
        }
        var view = Rotate(rotation, Vector3.UnitZ);
        var up = Level(view, Rotate(rotation, Vector3.UnitY), options);
        return (LookRotation(view, up), spotting);
    }

    /// <summary>Every mode fades in and out: nothing the view does can flip from one frame to the next.</summary>
    void UpdateWeights(float dt)
    {
        static float Follow(float value, float target, float rateUp, float rateDown, float dt) =>
            value + (target - value) * Blend(dt, target > value ? rateUp : rateDown);
        air = Follow(air, airborne ? 1 : 0, 8, 5, dt);
        switchWeight = Follow(switchWeight, riddenSwitch ? 1 : 0, 2.5f, 2.5f, dt);
        // A spin is a spin from the moment the body really turns, which in the game often starts on the snow
        // (from a slide) before the takeoff; a wind-up or a carve turns far slower.
        // Measured in the game: wind-ups turn the shoulders at 100-140 deg/s, a spin starting from a slide at
        // about 600 deg/s; on the snow only the latter counts.
        var spinning = airborne ? Smoothstep(1.5f, 4f, angularVelocity.Length()) : Smoothstep(3.5f, 6.5f, angularVelocity.Length());
        spin = Follow(spin, spinning, 6, 3, dt);
        var soon = airborne && landing is { } l ? Smoothstep(0.9f, 0.45f, l.Seconds) : 0;
        opening = Follow(opening, soon, 6, 4, dt);
    }

    /// <summary>
    /// The head turns from the shoulders and the eyes from the head. Reflexes first hold the head (partly)
    /// and the eyes (fully, as far as they turn) steady in the world while the body moves; then the head and
    /// eyes move towards where the gaze should be, as springs with a top speed and acceleration.
    /// </summary>
    (Quaternion Rotation, bool Spotting) Gaze(Quaternion body, Vector3 eye, PovOptions options, float dt)
    {
        var inverse = Quaternion.Conjugate(body);
        var bodyForward = Rotate(body, Vector3.UnitZ);
        var desired = smoothedTarget is { } point ? Normalize(point - eye, bodyForward) : bodyForward;

        // How far the gaze reaches from the shoulders. Riding switch and opening up for the landing the
        // upper back twists in; mid-spin only the neck.
        var total = Math.Clamp(options.NeckTurn, 40, 160);
        var twist = MathF.Max(switchWeight * (1 - air), air * Math.Max(opening, 1 - spin));
        var neckYaw = MathF.Min(total + 45 * twist, 170) - 30;
        var eyeRange = new NeckRange(Radians(30), Radians(20), Radians(30));
        var neckRange = new NeckRange(Radians(neckYaw), Radians(25 + 5 * air), Radians(35 + 10 * air));
        var gazeRange = new NeckRange(neckRange.Yaw + eyeRange.Yaw, neckRange.Up + eyeRange.Up, neckRange.Down + eyeRange.Down);

        // 1. Reflexes. They ease off towards the end of their range instead of stopping dead there.
        if (headDirection is { } lastHead)
        {
            var carried = neckRange.ClampVector(Rotate(inverse, lastHead));
            if ((carried - head).Length() < 1.2f)
                head = Vector2.Lerp(head, carried, (0.85f - 0.15f * air) * (1 - Smoothstep(0.7f, 1, neckRange.Reach(carried))));
        }
        if (cameraDirection is { } lastView)
        {
            var carried = eyeRange.ClampVector(Rotate(Quaternion.Conjugate(body * Turn(head)), lastView));
            eyes = Vector2.Lerp(eyes, carried, 1 - Smoothstep(0.55f, 1, eyeRange.Reach(carried)));
        }

        // 2. Where the gaze should be. In view: on the target. Out of view: spinning, eased back to the
        // middle a little towards where it will come round; otherwise over a shoulder (the committed one
        // riding switch). The two blend by how far into view the target is, so there's no edge to snap at.
        var local = Rotate(inverse, desired);
        var (wantYaw, wantPitch) = Angles(local);
        var reach = local.Z < -0.2f ? 2 : gazeRange.Reach(new Vector2(wantYaw, wantPitch));
        var inView = 1 - Smoothstep(0.85f, 1.1f, reach);
        var tracking = gazeRange.ClampAngles(new Vector2(wantYaw, wantPitch));
        var sweep = Vector3.Cross(Rotate(inverse, angularVelocity), Vector3.UnitZ);
        var lead = new Vector2(sweep.X, sweep.Y);
        var waiting = lead.Length() > 0.5f ? gazeRange.EdgeVector(MathF.Atan2(lead.Y, lead.X)) * 0.35f : Vector2.Zero;
        // Riding switch: the committed shoulder. Otherwise (in the air, opening up for a landing) the side the
        // target is on, or for one straight behind, the side the eyes already look to: never the long way round.
        var current = head.X + eyes.X;
        var side = air < 0.5f && switchWeight > 0.5f ? shoulderSide
            : MathF.Abs(wantYaw) < Radians(160) ? MathF.Sign(wantYaw + 1e-6f)
            : current != 0 ? MathF.Sign(current) : 1;
        var shoulder = new Vector2(side * gazeRange.Yaw, Math.Clamp(wantPitch, -gazeRange.Down, gazeRange.Up));
        var away = Vector2.Lerp(shoulder, waiting, spin * (1 - opening));
        var gazeGoal = Vector2.Lerp(away, tracking, inView);
        var headGoal = neckRange.ClampAngles(gazeGoal + (lead.Length() > 0.5f ? Vector2.Normalize(lead) * Radians(20) * spin * (1 - opening) : Vector2.Zero));

        // 3. The head: smooth, with a top speed and acceleration (slower on the snow).
        var steadiness = Math.Clamp(options.Steadiness, 0, 1);
        var headStiffness = Lerp(6.5f - 2.5f * steadiness, 9, air);
        // With nothing in view to go to (the landing has gone round behind you) the head returns at an
        // easy pace; it only moves quickly towards something it's tracking.
        var headTop = Lerp(MathF.Min(options.HeadSpeed, 300), options.HeadSpeed, air) * Lerp(0.45f, 1, inView);
        var headPush = Lerp(2000, 4000, air);
        Spring(ref head, ref headVelocity, headGoal, headStiffness, Radians(headTop), Radians(headPush), dt);
        head = neckRange.ClampAngles(head);

        // 4. The eyes cover what the head doesn't: smoothly, never a flick, and unhurried when there's
        // nothing in view to go to.
        var eyeGoal = eyeRange.ClampAngles(gazeGoal - head);
        Spring(ref eyes, ref eyeVelocity, eyeGoal, Lerp(14, 20, air), Radians(Lerp(250, 350, air) * Lerp(0.4f, 1, inView)), Radians(Lerp(3000, 5000, air)), dt);
        eyes = eyeRange.ClampAngles(eyes);

        var headRotation = Quaternion.Normalize(body * Turn(head));
        var view = Quaternion.Normalize(headRotation * Turn(eyes));
        var gaze = Rotate(view, Vector3.UnitZ);
        cameraDirection = gaze;
        headDirection = Rotate(headRotation, Vector3.UnitZ);
        var spotting = inView > 0.5f && smoothedTarget is not null && Angle(gaze, desired) < Radians(12);

        // On the snow riders hold the head a little down: the line high in the view, the ski tips at the
        // bottom. Fades out in the air and when already looking steeply down.
        var down = Radians(Math.Clamp(options.LookDown, 0, 40)) * (1 - air) * Smoothstep(-0.95f, -0.75f, gaze.Y);
        var forward = down > 1e-4f ? RotateTowards(gaze, -Up, down) : gaze;
        var up = Level(forward, Rotate(view, Vector3.UnitY), options);
        return (LookRotation(forward, up), spotting);
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>Unity: +yaw about Y turns right, +angle about X looks down.</summary>
    static Quaternion Turn(Vector2 yawPitch) =>
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawPitch.X) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, -yawPitch.Y);

    /// <summary>A critically damped spring with a top speed and a top acceleration: smooth starts and stops, no jumps.</summary>
    static void Spring(ref Vector2 value, ref Vector2 velocity, Vector2 goal, float stiffness, float top, float push, float dt)
    {
        var steps = (int)Math.Clamp(MathF.Ceiling(dt * stiffness / 0.25f), 1, 16);
        var h = dt / steps;
        for (var i = 0; i < steps; i++)
        {
            var acceleration = (goal - value) * (stiffness * stiffness) - velocity * (2 * stiffness);
            if (acceleration.Length() > push)
                acceleration *= push / acceleration.Length();
            velocity += acceleration * h;
            if (velocity.Length() > top)
                velocity *= top / velocity.Length();
            value += velocity * h;
        }
    }

    /// <summary>
    /// On the snow the horizon is (mostly) level; in the air the neck can only take out about 35 degrees of
    /// roll, so flips and corks turn the world over. Fades out smoothly when looking straight up or down.
    /// </summary>
    Vector3 Level(Vector3 forward, Vector3 up, PovOptions options)
    {
        var levelUp = Up - forward * Vector3.Dot(Up, forward);
        if (levelUp.LengthSquared() < 1e-6f)
            return up;
        levelUp = Vector3.Normalize(levelUp);
        var roll = Angle(up, levelUp);
        // Upside down the neck can't level anything (and which way to roll back is undecided near 180°),
        // so the air correction fades out as the roll grows.
        var wanted = (1 - air) * roll * Math.Clamp(options.LevelOnSnow, 0, 1) + air * MathF.Min(roll, Radians(35)) * Smoothstep(Radians(140), Radians(90), roll);
        // Near straight up or down "level" isn't defined and swings with the smallest change: fade out early.
        return RotateTowards(up, levelUp, wanted * Smoothstep(0.92f, 0.7f, MathF.Abs(forward.Y)));
    }

    static (float Yaw, float Pitch) Angles(Vector3 local)
    {
        var v = Normalize(local, Vector3.UnitZ);
        return (MathF.Atan2(v.X, v.Z), MathF.Asin(Math.Clamp(v.Y, -1, 1)));
    }

    /// <summary>What a neck (or eyes) can reach: yaw either side, pitch up and down.</summary>
    readonly record struct NeckRange(float Yaw, float Up, float Down)
    {
        /// <summary>The edge of the range in screen direction <paramref name="azimuth"/> (0 right, π/2 up).</summary>
        public Vector2 EdgeVector(float azimuth)
        {
            var sin = MathF.Sin(azimuth);
            return new Vector2(Yaw * MathF.Cos(azimuth), (sin >= 0 ? Up : Down) * sin);
        }

        /// <summary>How far towards the edge a yaw/pitch is: 0 straight ahead, 1 at the edge.</summary>
        public float Reach(Vector2 v) => MathF.Max(MathF.Abs(v.X) / Yaw, v.Y >= 0 ? v.Y / Up : -v.Y / Down);

        public Vector2 ClampAngles(Vector2 v) => new(Math.Clamp(v.X, -Yaw, Yaw), Math.Clamp(v.Y, -Down, Up));

        public Vector2 ClampVector(Vector3 local)
        {
            var (yaw, pitch) = Angles(local);
            if (local.Z < 0 && MathF.Abs(pitch) < 1.2f)
                return new Vector2(MathF.Sign(yaw) * Yaw, Math.Clamp(pitch, -Down, Up));
            return ClampAngles(new Vector2(yaw, pitch));
        }
    }

    /// <summary>Riding switch is decided by the hips against the travel (the shoulders wind up for spins, the hips don't).</summary>
    void UpdateSwitch(in RiderFrame rider, float dt)
    {
        var flat = Horizontal(velocity);
        var speed = flat.Length();
        var hipsFlat = Horizontal(rider.PelvisForward);
        if (hipsFlat.Length() > 0.3f)
        {
            var yaw = MathF.Atan2(hipsFlat.X, hipsFlat.Z);
            hipsYaw = hipsYaw is { } h ? h + Wrap(yaw - h) * Blend(dt, 5) : yaw;
        }
        if (airborne)
            return;   // spins don't change which way you ride until you land
        if (speed > 3 && hipsYaw is { } facing)
        {
            var off = Wrap(MathF.Atan2(flat.X, flat.Z) - facing);
            var backwards = MathF.Abs(off) > Radians(115);
            var forwards = MathF.Abs(off) < Radians(75);
            switchTimer = riddenSwitch ? (forwards ? switchTimer + dt : 0) : (backwards ? switchTimer + dt : 0);
            if (switchTimer > 0.4f)
            {
                riddenSwitch = !riddenSwitch;
                switchTimer = 0;
                // Commit to the shoulder the travel is nearer to, until you ride forwards again.
                if (riddenSwitch)
                    shoulderSide = off >= 0 ? 1 : -1;
            }
        }
        else if (speed < 1)
        {
            riddenSwitch = false;
            switchTimer = 0;
        }
    }

    static float Wrap(float radians)
    {
        while (radians > MathF.PI) radians -= 2 * MathF.PI;
        while (radians < -MathF.PI) radians += 2 * MathF.PI;
        return radians;
    }

    void Measure(in RiderFrame rider, Quaternion body, float dt)
    {
        if (lastHips is { } previous)
        {
            var raw = (rider.Hips - previous) / dt;
            if (raw.Length() < 120)
                velocity = Vector3.Lerp(velocity, raw, Blend(dt, 8));
        }
        lastHips = rider.Hips;
        // The shoulders' turning rate, smoothed: what spins and flips are made of (and the reference the
        // steadied frame follows, so a spin isn't left behind).
        if (lastRawBody is { } before)
        {
            var spinRate = AngularVelocity(before, body, dt);
            if (IsFinite(spinRate) && spinRate.Length() < 60)
                angularVelocity = Vector3.Lerp(angularVelocity, spinRate, Blend(dt, 25));
        }
        lastRawBody = body;
    }

    void Classify(in RiderFrame rider, IWorld world, float dt)
    {
        // In the air once the lowest part of the body is clear of what's under it for a moment.
        if (!airborne)
        {
            airTimer = rider.Clearance > 0.6f ? airTimer + dt : 0;
            if (airTimer > 0.1f)
            {
                airborne = true;
                groundTimer = 0;
                flight.Reset();
            }
        }
        else
        {
            groundTimer = rider.Clearance < 0.3f ? groundTimer + dt : 0;
            if (groundTimer > 0.05f)
            {
                airborne = false;
                airTimer = 0;
                if (flight.Solve() is { } fit && flight.Span > 0.4f && fit.Gravity is > 4 and < 30)
                    gravity += (fit.Gravity - gravity) * 0.3f;   // learn the game's gravity from real flights
                flight.Reset();
            }
        }
        if (airborne)
            flight.Add(dt, rider.Hips);

        // On a rail: something narrow under the feet that runs on ahead. Checked again and again where the
        // feet are now (one look when first touching a surface isn't enough: maps build the ground from big
        // pieces, and touching one at a curb or step edge must not make the whole piece a rail).
        if (!airborne && rider.UnderFeet is { Terrain: false } under && under.Distance < 0.45f && Horizontal(velocity).Length() > 1)
        {
            if (under.SurfaceId != railId)
            {
                railId = under.SurfaceId;
                railVotes = 0;
                railCheckAge = float.MaxValue;
            }
            railCheckAge += dt;
            if (railCheckAge > 0.1f)
            {
                railCheckAge = 0;
                var along = Normalize(Horizontal(velocity), Vector3.UnitZ);
                var narrow = Terrain.IsNarrow(world, under.Point, velocity, under.SurfaceId);
                var runsOn = narrow && Vector3.Dot(Terrain.FindRailEnd(world, under.Point, velocity, under.SurfaceId) - under.Point, along) > 1.2f;
                railVotes = runsOn ? Math.Min(railVotes + 1, 3) : 0;
                if (railVotes == 2)
                    railTraceAge = float.MaxValue;   // just confirmed: trace its end now
            }
        }
        else
        {
            railId = 0;
            railVotes = 0;
        }

        // Crashed: lying on the snow (head down at it and the body flat) for a while; back up: standing.
        var upright = lastRawBody is { } q ? Rotate(q, Vector3.UnitY).Y : 1;
        lowTimer = !airborne && rider.HeadHeight < 0.5f && upright < 0.4f ? lowTimer + dt : 0;
        upTimer = rider.HeadHeight > 0.95f && upright > 0.6f ? upTimer + dt : 0;
        if (!crashing && lowTimer > 0.5f)
            crashing = true;
        else if (crashing && upTimer > 0.4f)
            crashing = false;
    }

    Vector3? ChooseTarget(in RiderFrame rider, IWorld world, PovOptions options, Vector3 eye, Vector3 forward, float dt)
    {
        var speed = velocity.Length();
        if (options.Mode == GazeMode.Travel)
        {
            Phase = airborne ? GazePhase.Airborne : GazePhase.Riding;
            var travel = speed > 1.5f ? velocity / speed : Normalize(Horizontal(forward), Vector3.UnitZ);
            return eye + Normalize(travel - Up * 0.2f, travel) * 12;
        }

        if (airborne)
        {
            Phase = GazePhase.Airborne;
            if (!options.SpotLandings)
                return eye + Normalize(Horizontal(velocity), Vector3.UnitZ) * 15 - Up * 3;
            // The fitted arc once there's enough of it; until then the measured take-off.
            if (frame % 2 == 0 || landing is null)
            {
                var (origin, launch, g) = flight.Solve() is { } fit && fit.Gravity is > 4 and < 30
                    ? (fit.Position, fit.Velocity, fit.Gravity)
                    : (rider.Hips, velocity, gravity);
                var found = Terrain.PredictLanding(world, origin - Up * Terrain.HipHeight, launch, g);
                if (found is not null || landing is null)
                    landing = found;
            }
            // The landing zone: where you touch down plus a moment of run-out, not the snow under your feet.
            return landing is { } spot ? spot.Point + Horizontal(velocity) * 0.35f : eye + Normalize(Horizontal(velocity), Vector3.UnitZ) * 15 - Up * 6;
        }
        landing = null;

        if (OnRail && options.FollowRails)
        {
            Phase = GazePhase.Grinding;
            var feet = rider.UnderFeet?.Point ?? rider.Hips - Up * Terrain.HipHeight;
            railTraceAge += dt;
            if (railTraceAge > 0.25f)
            {
                railEnd = Terrain.FindRailEnd(world, feet, velocity, railId);
                railTraceAge = 0;
            }
            var along = Normalize(Horizontal(velocity), Vector3.UnitZ);
            var beyond = railEnd + along * 1.2f;
            var toEnd = Vector3.Dot(railEnd - feet, along);
            var secondsLeft = toEnd / MathF.Max(Horizontal(velocity).Length(), 1);
            if (!options.SpotLandings || secondsLeft > RailExitSeconds)
                return beyond;
            // Coming off: look at where you'll land.
            var exit = Terrain.PredictLanding(world, railEnd + Up * (Terrain.HipHeight * 0.6f), velocity, gravity);
            return exit is { } exitLanding ? Vector3.Lerp(beyond, exitLanding.Point, Smoothstep(RailExitSeconds, 0.1f, secondsLeft)) : beyond;
        }

        // Riding: re-read the slope ahead a dozen times a second. A jump or rail only takes the eyes
        // once it has been seen on consecutive reads, so a bump doesn't pull the view around.
        scanAge += dt;
        if (scanAge > 0.08f)
        {
            scan = Terrain.ScanAhead(world, rider.Hips, velocity, options.LookAheadSeconds, gravity);
            scanAge = 0;
            railSeen = scan.Rail is null ? Math.Max(railSeen - 1, 0) : Math.Min(railSeen + 1, 4);
            lipSeen = scan.Lip is null ? Math.Max(lipSeen - 1, 0) : Math.Min(lipSeen + 1, 4);
        }
        var flatSpeed = MathF.Max(Horizontal(velocity).Length(), 0.5f);
        if (scan.Rail is { } rail && railSeen >= 2 && options.FollowRails)
        {
            Phase = GazePhase.Approach;
            return rail.End;
        }
        if (scan.Lip is { } lip && lipSeen >= 2 && options.ReadJumps)
        {
            var secondsToLip = lip.Distance / flatSpeed;
            if (secondsToLip < MathF.Max(options.LookAheadSeconds, 0.8f) * 1.6f)
            {
                Phase = GazePhase.Approach;
                if (lip.Landing is not { } jumpLanding || !options.SpotLandings)
                    return lip.Point;
                // Eyes on the lip, then on the landing as you go up the takeoff.
                return Vector3.Lerp(lip.Point, jumpLanding.Point, Smoothstep(CommitSeconds, 0.15f, secondsToLip));
            }
        }
        Phase = GazePhase.Riding;
        if (scan.AheadPoint is { } aheadPoint)
            return aheadPoint;
        var facing = Normalize(Horizontal(flatSpeed > 1.5f ? velocity : forward), Vector3.UnitZ);
        return eye + Normalize(facing - Up * 0.3f, facing) * 8;
    }
}
