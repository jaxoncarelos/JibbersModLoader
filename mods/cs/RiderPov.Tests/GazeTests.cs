using System.Numerics;
using RiderPov;
using static Riders;

static class GazeTests
{
    static readonly PovOptions Defaults = new();
    static readonly Vector3 Up = Vector3.UnitY;

    static Vector3 Forward(PovShot shot) => Vector3.Transform(Vector3.UnitZ, shot.Rotation);
    static Vector3 CameraUp(PovShot shot) => Vector3.Transform(Vector3.UnitY, shot.Rotation);
    static float Degrees(float radians) => radians * 180 / MathF.PI;
    static float AngleDeg(Vector3 a, Vector3 b) => Degrees(PovMath.Angle(a, b));

    /// <summary>Whether a point is in the picture: Unity's field of view is vertical, the screen 16:9.</summary>
    static bool OnScreen(PovShot shot, Vector3 point)
    {
        var local = Vector3.Transform(point - shot.Position, Quaternion.Conjugate(shot.Rotation));
        if (local.Z <= 0) return false;
        var halfHeight = MathF.Tan(shot.FieldOfView / 2 * MathF.PI / 180);
        return MathF.Abs(local.Y / local.Z) < halfHeight * 0.95f && MathF.Abs(local.X / local.Z) < halfHeight * 16 / 9 * 0.95f;
    }

    /// <summary>Rides straight down +Z on flat snow so velocity and state settle.</summary>
    static void Settle(GazeDirector director, TestWorld world, Vector3 start, float speed, Quaternion? body = null, float seconds = 1)
    {
        for (var t = 0f; t < seconds; t += Dt)
            director.Update(At(world, start + new Vector3(0, 0, speed * (t - seconds)), body ?? Facing(Vector3.UnitZ)), world, Defaults);
    }

    [Test]
    static void LookRotationMatchesUnity()
    {
        var q = PovMath.LookRotation(new Vector3(1, 0, 0), Up);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitZ, q), Vector3.UnitX) < 1e-4f);
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitY, q), Up) < 1e-4f);
        // Unity: looking along +X, the camera's right is -Z.
        Assert.True(Vector3.Distance(Vector3.Transform(Vector3.UnitX, q), -Vector3.UnitZ) < 1e-4f);
    }

    [Test]
    static void PredictsBallisticLandingOnFlatSnow()
    {
        var world = new TestWorld();
        var landing = Terrain.PredictLanding(world, new Vector3(0, 2, 0), new Vector3(0, 5, 10), 9.81f);
        Assert.True(landing is not null);
        var t = (5 + MathF.Sqrt(25 + 4 * 4.905f * 2)) / (2 * 4.905f);
        Assert.True(MathF.Abs(landing!.Value.Point.Z - 10 * t) < 0.15f, $"z {landing.Value.Point.Z} vs {10 * t}");
        Assert.True(MathF.Abs(landing.Value.Seconds - t) < 0.02f);
    }

    [Test]
    static void FlightFitMeasuresGravityAndVelocity()
    {
        var fit = new FlightFit();
        for (var t = 0f; t <= 0.8f; t += Dt)
            fit.Add(Dt, new Vector3(3 * t, 1 + 6 * t - 7 * t * t, -2 * t) + new Vector3(0, 0.03f * MathF.Sin(t * 40), 0));
        var solved = fit.Solve();
        Assert.True(solved is not null);
        Assert.True(MathF.Abs(solved!.Value.Gravity - 14) < 1, $"g {solved.Value.Gravity}");
        Assert.True(MathF.Abs(solved.Value.Velocity.X - 3) < 0.2f && MathF.Abs(solved.Value.Velocity.Z + 2) < 0.2f);
    }

    [Test]
    static void FindsTheEndOfARail()
    {
        var world = new TestWorld().Box(new(-0.05f, 0, 5), new(0.05f, 0.6f, 15), 2);
        var end = Terrain.FindRailEnd(world, new Vector3(0, 0.6f, 6), new Vector3(0, 0, 1), 2);
        Assert.True(MathF.Abs(end.Z - 15) < 0.5f, $"end {end}");
        Assert.True(Terrain.IsNarrow(world, new Vector3(0, 0.6f, 6), Vector3.UnitZ, 2));
        var deck = new TestWorld().Box(new(-2, 0, 5), new(2, 0.6f, 15), 3);
        Assert.True(!Terrain.IsNarrow(deck, new Vector3(0, 0.6f, 6), Vector3.UnitZ, 3));
    }

    [Test]
    static void FollowsADownRail()
    {
        var world = new TestWorld();
        for (var z = 0; z < 10; z++)
            world.Box(new(-0.05f, 0, z), new(0.05f, 3 - 0.25f * z, z + 1), 4);
        var end = Terrain.FindRailEnd(world, new Vector3(0, 3, 0.5f), Vector3.UnitZ, 4);
        Assert.True(end.Z > 9.4f, $"end {end}");
    }

    [Test]
    static void OnARailTheEyesGoToItsEndThenTheLanding()
    {
        var world = new TestWorld().Box(new(-0.05f, 0, 5), new(0.05f, 0.6f, 15), 2);
        var director = new GazeDirector();
        var body = Facing(Vector3.UnitZ);
        PovShot shot = default;
        for (var z = 5.5f; z < 10; z += 6 * Dt)
            shot = director.Update(At(world, new Vector3(0, 0.6f + Terrain.HipHeight, z), body), world, Defaults);
        Assert.Equal(GazePhase.Grinding, shot.Phase);
        Assert.True(shot.Target is { } t && MathF.Abs(t.Z - 16.2f) < 0.7f, $"target {shot.Target}");
        Assert.True(shot.Spotting);
        Assert.True(AngleDeg(Forward(shot), shot.Target!.Value - shot.Position) < Defaults.LookDown + 4, "eyes not on the rail's end");
        for (var z = 10f; z < 14.8f; z += 6 * Dt)
            shot = director.Update(At(world, new Vector3(0, 0.6f + Terrain.HipHeight, z), body), world, Defaults);
        Assert.True(shot.Target is { } exit && exit.Z > 16 && exit.Y < 0.45f, $"exit target {shot.Target}");
    }

    [Test]
    static void GroundMadeOfSeparatePiecesIsNotARail()
    {
        // A schoolyard: the ground is concrete tiles, each its own collider and none of them terrain.
        var world = new TestWorld((x, z) => -100);
        var id = 10;
        for (var x = -6; x < 6; x++)
            for (var z = -4; z < 40; z++)
                world.Box(new(x, -1, z), new(x + 1, 0, z + 1), id++);
        var director = new GazeDirector();
        PovShot shot = default;
        var grinding = 0;
        for (var t = 0f; t < 3; t += Dt)
        {
            shot = director.Update(At(world, new Vector3(0.5f, Terrain.HipHeight, 9 * t), Facing(Vector3.UnitZ)), world, Defaults);
            if (shot.Phase == GazePhase.Grinding) grinding++;
        }
        Assert.Equal(0, grinding);
        var pitch = Degrees(MathF.Asin(Forward(shot).Y));
        Assert.True(pitch > -35, $"looking {pitch:0} degrees down on flat ground");
    }

    [Test]
    static void ACurbEdgeDoesntMakeTheGroundARail()
    {
        // A big concrete slab with a 0.3 m step down on one side. The rider lands right on the edge (where
        // one side really is lower), then rides on across the slab: the slab must not count as a rail.
        var world = new TestWorld((x, z) => -100)
            .Box(new(-1, -1, -5), new(8, 0, 60), 77)
            .Box(new(-6, -1.3f, -5), new(-1, -0.3f, 60), 78);
        var director = new GazeDirector();
        var grinding = 0;
        PovShot shot = default;
        for (var t = 0f; t < 4; t += Dt)
        {
            var x = MathF.Min(-0.95f + 1.5f * t, 3);   // from the edge out onto the slab
            shot = director.Update(At(world, new Vector3(x, Terrain.HipHeight, 9 * t), Facing(Vector3.UnitZ)), world, Defaults);
            if (t > 0.6f && shot.Phase == GazePhase.Grinding) grinding++;
        }
        Assert.Equal(0, grinding);
        Assert.True(Degrees(MathF.Asin(Forward(shot).Y)) > -35, "looking down at the slab");
    }

    [Test]
    static void ApproachingARailLooksAtItsEnd()
    {
        var world = new TestWorld().Box(new(-0.05f, 0, 12), new(0.05f, 0.6f, 22), 2);
        var director = new GazeDirector();
        Settle(director, world, new Vector3(0, Terrain.HipHeight, 0), 6);
        PovShot shot = default;
        for (var z = 0f; z < 5; z += 6 * Dt)
            shot = director.Update(At(world, new Vector3(0, Terrain.HipHeight, z), Facing(Vector3.UnitZ)), world, Defaults);
        Assert.Equal(GazePhase.Approach, shot.Phase);
        Assert.True(shot.Target is { } t && MathF.Abs(t.Z - 22) < 1, $"target {shot.Target}");
    }

    static float Kicker(float x, float z) => z < 20 ? 0 : z < 24 ? (z - 20) * 0.45f : 0;

    [Test]
    static void ApproachingAJumpLooksAtTheLipThenTheLanding()
    {
        var world = new TestWorld(Kicker);
        var director = new GazeDirector();
        const float speed = 12;
        Vector3? early = null, late = null;
        for (var z = 0f; z < 23.6f; z += speed * Dt)
        {
            var shot = director.Update(At(world, new Vector3(0, Kicker(0, z) + Terrain.HipHeight, z), Facing(Vector3.UnitZ)), world, Defaults);
            if (z is > 13 and < 13.3f) early = shot.Target;
            late = shot.Target;
            if (z > 13) Assert.Equal(GazePhase.Approach, shot.Phase);
        }
        Assert.True(early is { } lip && MathF.Abs(lip.Z - 24) < 1.5f && lip.Y > 0.9f, $"lip target {early}");
        Assert.True(late is { } land && land.Z > 26 && land.Y < 1.2f, $"landing target {late}");
    }

    const float NeckAir = 95 + 50;

    /// <summary>
    /// Flies off flat snow with the shoulders turned by <paramref name="pose"/>(s), s from 0 to 1 over the air
    /// time (finished 0.2 s before touchdown, as riders open up). Returns every shot with its frame's body.
    /// </summary>
    static List<(PovShot Shot, Quaternion Body, float T, float Air)> Fly(Func<float, Quaternion> pose, float vy = 8)
    {
        var world = new TestWorld();
        var director = new GazeDirector();
        Settle(director, world, new Vector3(0, Terrain.HipHeight, 0), 10);
        const float g = 9.81f;
        var air = 2 * vy / g;
        var shots = new List<(PovShot, Quaternion, float, float)>();
        for (var t = Dt; t < air - Dt; t += Dt)
        {
            var hips = new Vector3(0, Terrain.HipHeight + 0.6f + vy * t - g / 2 * t * t, 10 * t);
            // Rotations build up and wind down as real ones do (a body can't start at full spin).
            var s = MathF.Min(t / (air - 0.2f), 1);
            var body = pose(s * s * (3 - 2 * s));
            shots.Add((director.Update(At(world, hips, body), world, Defaults), body, t, air));
        }
        return shots;
    }

    static Quaternion Spin(float turns, float s) => Quaternion.CreateFromAxisAngle(Up, turns * 2 * MathF.PI * s);

    /// <summary>
    /// Corks: whole turns about an axis tipped 45 degrees off vertical (the off-axis inversions), plus an
    /// extra flat half turn for a 1260 to land switch.
    /// </summary>
    static Quaternion Cork(float offAxisTurns, float extraSpin, float s) =>
        Quaternion.CreateFromAxisAngle(Up, extraSpin * 2 * MathF.PI * s) * Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 1, 0)), offAxisTurns * 2 * MathF.PI * s);

    static void NeverPastTheNeck(List<(PovShot Shot, Quaternion Body, float T, float Air)> shots)
    {
        foreach (var (shot, body, t, _) in shots)
            Assert.True(AngleDeg(Forward(shot), Vector3.Transform(Vector3.UnitZ, body)) < NeckAir + 8, $"looking past the neck at t={t:0.00}");
    }

    /// <summary>The share of the air time the landing is in the picture.</summary>
    static float SpottedShare(List<(PovShot Shot, Quaternion Body, float T, float Air)> shots) =>
        shots.Count(s => s.Shot.Target is { } land && OnScreen(s.Shot, land)) / (float)shots.Count;

    /// <summary>How many times the landing comes back into the picture after being out of it.</summary>
    static int Respots(List<(PovShot Shot, Quaternion Body, float T, float Air)> shots)
    {
        var runs = 0;
        var was = true;
        foreach (var (shot, _, t, _) in shots)
        {
            if (t < 0.15f) continue;
            var seen = shot.Target is { } land && OnScreen(shot, land);
            if (seen && !was) runs++;
            was = seen;
        }
        return runs;
    }

    [Test]
    static void ABackflipTurnsTheWorldOver()
    {
        var shots = Fly(s => Quaternion.CreateFromAxisAngle(Vector3.UnitX, -2 * MathF.PI * s));
        NeverPastTheNeck(shots);
        var inverted = shots.Any(x => MathF.Abs(x.T / (x.Air - 0.2f) - 0.5f) < 0.08f && CameraUp(x.Shot).Y < -0.5f);
        Assert.True(inverted, "the view never turned over at the top of the flip");
        Assert.True(shots[^1].Shot.Spotting, "not on the landing as the flip opens up");
    }

    [Test]
    static void A1080HoldsTheLandingMostOfEachTurn()
    {
        var shots = Fly(s => Spin(3, s), vy: 9);
        NeverPastTheNeck(shots);
        Assert.True(Respots(shots) >= 2, $"picked the landing up again {Respots(shots)} times");
        Assert.True(SpottedShare(shots) > 0.35f, $"the landing was in the picture {SpottedShare(shots):P0} of the air time");
        Assert.True(shots[^1].Shot.Target is { } end && OnScreen(shots[^1].Shot, end), "the landing isn't in the picture at the end");
    }

    [Test]
    static void ADub12KeepsFindingTheLanding()
    {
        // Double cork 1260: three turns about a tipped axis and a half turn more, landing switch.
        var shots = Fly(s => Cork(3, 0.5f, s), vy: 10);
        NeverPastTheNeck(shots);
        Assert.True(Respots(shots) >= 2, $"picked the landing up again {Respots(shots)} times");
        Assert.True(SpottedShare(shots) > 0.3f, $"the landing was in the picture {SpottedShare(shots):P0} of the air time");
        var end = shots[^1].Shot;
        var where = end.Target is { } spot ? Vector3.Transform(spot - end.Position, Quaternion.Conjugate(end.Rotation)) : default;
        Assert.True(end.Target is { } land && OnScreen(end, land), $"the landing isn't in the picture at touchdown (camera-space {where})");
    }

    [Test]
    static void TheSnapPassesInFrontOfTheFace()
    {
        var shots = Fly(s => Spin(1.2f, s), vy: 7);
        Vector3? before = null;
        foreach (var (shot, body, t, _) in shots)
        {
            var local = Vector3.Transform(Forward(shot), Quaternion.Conjugate(body));
            if (before is { } previous && previous.X * local.X < 0)
                Assert.True(local.Z > 0 || previous.Z > 0, $"the snap went round the back at t={t:0.00}");
            before = local;
        }
    }

    [Test]
    static void TheViewNeverSnapsAhead()
    {
        foreach (var pose in new Func<float, Quaternion>[] { s => Spin(3, s), s => Cork(3, 0.5f, s), s => Quaternion.CreateFromAxisAngle(Vector3.UnitX, -2 * MathF.PI * s) })
        {
            var shots = Fly(pose, vy: 9).Where(x => x.T > 0.1f).ToList();
            // A snap is the view turning faster than the body is already turning it: the head and eyes racing
            // ahead. Holding a spot (slower than the body) or riding with the body is not.
            const int window = 6;   // a tenth of a second: a quick flick of the eyes is fine
            var worst = 0f;
            var worstT = 0f;
            for (var i = window; i < shots.Count; i++)
            {
                var view = AngleDeg(Forward(shots[i - window].Shot), Forward(shots[i].Shot));
                var body = AngleDeg(Vector3.Transform(Vector3.UnitZ, shots[i - window].Body), Vector3.Transform(Vector3.UnitZ, shots[i].Body));
                if (view - body > worst) (worst, worstT) = (view - body, shots[i].T);
            }
            Assert.True(worst < 45, $"the view raced {worst:0} degrees ahead of the body in a tenth of a second at t={worstT:0.00} of {shots[^1].T:0.00}");
        }
    }

    [Test]
    static void RidingShowsTheSkiTips()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var director = new GazeDirector();
        PovShot shot = default;
        for (var t = 0f; t < 2; t += Dt)
        {
            var z = 10 * t;
            shot = director.Update(At(world, new Vector3(0, -0.25f * z + Terrain.HipHeight, z), Facing(Vector3.UnitZ), pelvis: Vector3.UnitZ), world, Defaults);
        }
        // Ski tips: 0.9 m ahead of the feet. Unity's field of view is vertical.
        var feet = new Vector3(0, -0.25f * 20, 20);
        var tips = feet + new Vector3(0, -0.25f * 0.9f, 0.9f);
        var below = AngleDeg(Forward(shot), tips - shot.Position);
        Assert.True(below < Defaults.FieldOfView / 2 - 2, $"ski tips {below:0} degrees from the centre of a {Defaults.FieldOfView:0} degree view");
    }

    [Test]
    static void WindingUpForASpinDoesntMoveTheEyes()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var director = new GazeDirector();
        Vector3? start = null;
        var worst = 0f;
        for (var t = 0f; t < 2.5f; t += Dt)
        {
            var z = 10 * t;
            // From 1.2 s the shoulders and head wind up 75 degrees; the hips and skis keep going straight.
            var wind = Quaternion.CreateFromAxisAngle(Up, -1.3f * PovMath.Smoothstep(1.2f, 1.7f, t));
            var shot = director.Update(At(world, new Vector3(0, -0.25f * z + Terrain.HipHeight, z), wind * Facing(Vector3.UnitZ), pelvis: Vector3.UnitZ), world, Defaults);
            if (t < 1.1f) continue;
            start ??= Forward(shot);
            worst = MathF.Max(worst, AngleDeg(start.Value, Forward(shot)));
        }
        Assert.True(worst < 6, $"the eyes moved {worst:0.0} degrees during the wind-up");
    }

    [Test]
    static void CrouchingIsNotACrash()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var director = new GazeDirector();
        var tuck = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 1.25f);   // the back 70 degrees forward
        for (var t = 0f; t < 3; t += Dt)
        {
            var z = 12 * t;
            var body = t < 1 ? Facing(Vector3.UnitZ) : tuck;
            var hips = new Vector3(0, -0.25f * z + (t < 1 ? Terrain.HipHeight : 0.5f), z);
            var shot = director.Update(At(world, hips, body, pelvis: Vector3.UnitZ), world, Defaults);
            Assert.True(shot.Active, $"handed back at t={t:0.00}");
        }
    }

    [Test]
    static void BodyShakeIsSteadied()
    {
        var world = new TestWorld((x, z) => -0.3f * z);
        var director = new GazeDirector();
        var raw = new List<Vector3>();
        var seen = new List<Vector3>();
        for (var t = 0f; t < 3; t += Dt)
        {
            var z = 12 * t;
            var shake = Quaternion.CreateFromAxisAngle(Up, 0.06f * MathF.Sin(t * 55)) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.05f * MathF.Sin(t * 47 + 1));
            var body = Facing(Vector3.UnitZ) * shake;
            var shot = director.Update(At(world, new Vector3(0, -0.3f * z + Terrain.HipHeight, z), body, pelvis: Vector3.UnitZ), world, Defaults);
            if (t < 1) continue;
            raw.Add(Vector3.Transform(Vector3.UnitZ, body));
            seen.Add(Forward(shot));
        }
        static float Jitter(List<Vector3> v) => v.Zip(v.Skip(1), (a, b) => AngleDeg(a, b)).Average();
        Assert.True(Jitter(seen) < Jitter(raw) * 0.35f, $"camera jitter {Jitter(seen):0.00} vs body {Jitter(raw):0.00} degrees per frame");
    }

    [Test]
    static void SwitchCarvesStayOnOneShoulder()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var director = new GazeDirector();
        var position = new Vector3(0, Terrain.HipHeight, 0);
        var sides = new HashSet<float>();
        var ahead = 0f;
        var samples = 0;
        for (var t = 0f; t < 5; t += Dt)
        {
            // Carving S-turns, riding backwards: the heading swings 30 degrees each way.
            var heading = 0.5f * MathF.Sin(t * 2.4f);
            var travel = new Vector3(MathF.Sin(heading), 0, MathF.Cos(heading));
            position += travel * 9 * Dt;
            position.Y = -0.25f * position.Z + Terrain.HipHeight;
            var shot = director.Update(At(world, position, Facing(-travel), pelvis: -travel), world, Defaults);
            if (t < 1.2f) continue;
            Assert.True(director.Switch, $"not riding switch at t={t:0.00}");
            sides.Add(director.ShoulderSide);
            ahead += Vector3.Dot(Vector3.Normalize(new Vector3(Forward(shot).X, 0, Forward(shot).Z)), travel);
            samples++;
        }
        Assert.Equal(1, sides.Count);
        Assert.True(ahead / samples > 0.1f, $"looking {ahead / samples:0.00} along the travel");
    }

    [Test]
    static void RidingLooksAtTheSnowAheadWithALevelHorizon()
    {
        var world = new TestWorld((x, z) => -0.3f * z);
        var director = new GazeDirector();
        PovShot shot = default;
        // The body leans into a carve: 20 degrees of roll.
        var leaning = Facing(Vector3.UnitZ) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.35f);
        for (var t = 0f; t < 2; t += Dt)
        {
            var z = 10 * t;
            shot = director.Update(At(world, new Vector3(0, -0.3f * z + Terrain.HipHeight, z), leaning, pelvis: Vector3.UnitZ), world, Defaults);
        }
        Assert.Equal(GazePhase.Riding, shot.Phase);
        var forward = Forward(shot);
        // Down the line, held the look-down below it, and not off to the side.
        var toTarget = Vector3.Normalize(shot.Target!.Value - shot.Position);
        var under = AngleDeg(forward, toTarget);
        Assert.True(forward.Y < toTarget.Y && MathF.Abs(under - Defaults.LookDown) < 4, $"view {under:0} degrees under the line");
        Assert.True(MathF.Abs(forward.X) < 0.04f, $"forward {forward}");
        var roll = Degrees(MathF.Asin(Math.Clamp(Vector3.Transform(Vector3.UnitX, shot.Rotation).Y, -1, 1)));
        Assert.True(MathF.Abs(roll) < 20 * 0.4f, $"roll {roll:0.0} degrees");
    }

    [Test]
    static void HeadModeIsTheHead()
    {
        var world = new TestWorld();
        var director = new GazeDirector();
        var options = Defaults with { Mode = GazeMode.Head, LevelOnSnow = 0 };
        var head = Facing(new Vector3(0.3f, -0.2f, 1));
        PovShot shot = default;
        for (var t = 0f; t < 1; t += Dt)
            shot = director.Update(At(world, new Vector3(0, Terrain.HipHeight, 8 * t), Facing(Vector3.UnitZ), head: head), world, options);
        Assert.True(AngleDeg(Forward(shot), Vector3.Transform(Vector3.UnitZ, head)) < 0.5f);
    }

    [Test]
    static void CrashingHandsTheCameraBack()
    {
        var world = new TestWorld();
        var director = new GazeDirector();
        Settle(director, world, new Vector3(0, Terrain.HipHeight, 0), 5);
        var options = Defaults with { ThirdPersonWhenCrashing = true };
        var lying = PovMath.LookRotation(-Up, Vector3.UnitZ);
        PovShot shot = default;
        for (var t = 0f; t < 0.8f; t += Dt)
            shot = director.Update(At(world, new Vector3(0, 0.25f, 0), lying), world, options);
        Assert.True(!shot.Active && shot.Phase == GazePhase.Crashing);
        for (var t = 0f; t < 0.8f; t += Dt)
            shot = director.Update(At(world, new Vector3(0, Terrain.HipHeight, 0), Facing(Vector3.UnitZ)), world, options);
        Assert.True(shot.Active);
    }

    [Test]
    static void LearnsTheGamesGravity()
    {
        var world = new TestWorld();
        var director = new GazeDirector();
        Settle(director, world, new Vector3(0, Terrain.HipHeight, 0), 10);
        const float vy = 8, g = 15;
        for (var jump = 0; jump < 4; jump++)
        {
            for (var t = Dt; t < 2 * vy / g + 0.3f; t += Dt)
            {
                var y = MathF.Max(0.6f + vy * t - g / 2 * t * t, 0);
                director.Update(At(world, new Vector3(0, Terrain.HipHeight + y, 10 * t + jump * 30), Facing(Vector3.UnitZ)), world, Defaults);
            }
        }
        Assert.True(MathF.Abs(director.Gravity - g) < 2, $"gravity {director.Gravity}");
    }

    [Test]
    static void CastBudgetStaysSmall()
    {
        var world = new TestWorld(Kicker);
        var director = new GazeDirector();
        var frames = 0;
        for (var z = 0f; z < 23; z += 12 * Dt, frames++)
            director.Update(At(world, new Vector3(0, Kicker(0, z) + Terrain.HipHeight, z), Facing(Vector3.UnitZ)), world, Defaults);
        var perFrame = (world.Casts - frames) / (float)frames;
        Assert.True(perFrame < 20, $"{perFrame:0.0} casts per frame");
    }
}
