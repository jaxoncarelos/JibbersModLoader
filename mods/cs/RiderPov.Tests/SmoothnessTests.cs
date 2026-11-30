using System.Numerics;
using RiderPov;
using static Riders;

/// <summary>
/// "No instant changes": whatever the rider does, the view's turning speed may only change gradually and
/// the eye may only move as far as the rider does. The bodies here shake like the game's ragdoll and
/// rotations start and stop the way real ones do (they build up, they don't begin at full speed).
/// </summary>
static class SmoothnessTests
{
    static readonly Vector3 Up = Vector3.UnitY;
    static float Degrees(float r) => r * 180 / MathF.PI;

    /// <summary>A few degrees of ragdoll shake on the shoulders, several times a second.</summary>
    static Quaternion Shake(float t) =>
        Quaternion.CreateFromAxisAngle(Up, 0.05f * MathF.Sin(t * 47) + 0.03f * MathF.Sin(t * 83 + 1)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.04f * MathF.Sin(t * 59 + 2)) *
        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.03f * MathF.Sin(t * 71 + 3));

    /// <summary>Runs a scenario and checks every frame for jumps; returns the worst values for the message.</summary>
    static void Smooth(string name, TestWorld world, float seconds, Func<float, (Vector3 Hips, Quaternion Body, Vector3 Pelvis)> rider, PovOptions? options = null)
    {
        var director = new GazeDirector();
        var o = options ?? new PovOptions();
        PovShot? previous = null;
        Vector3? previousSpin = null;
        Vector3? previousHips = null;
        var worstAcceleration = 0f;
        var worstAt = 0f;
        var worstMove = 0f;
        var log = new List<(float T, string Line)>();
        for (var t = 0f; t < seconds; t += Dt)
        {
            var (hips, body, pelvis) = rider(t);
            var frame = At(world, hips, body * Shake(t), pelvis: pelvis);
            var shot = director.Update(frame, world, o);
            var headPosition = frame.Head;
            if (previous is { } p && previousHips is { } ph && t > 0.3f)
            {
                var spin = PovMath.AngularVelocity(p.Rotation, shot.Rotation, Dt);
                if (previousSpin is { } ps)
                {
                    var acceleration = Degrees((spin - ps).Length()) / Dt;
                    if (acceleration > worstAcceleration) (worstAcceleration, worstAt) = (acceleration, t);
                    var d = director.Debug;
                    var f = Vector3.Transform(Vector3.UnitZ, shot.Rotation);
                    var u = Vector3.Transform(Vector3.UnitY, shot.Rotation);
                    log.Add((t, $"t={t:0.000} jump {acceleration * Dt:0} spin {Degrees(spin.Length()):0} f {f.X:0.00} {f.Y:0.00} {f.Z:0.00} up {u.X:0.00} {u.Y:0.00} {u.Z:0.00} head {Degrees(d.Head.X):0} {Degrees(d.Head.Y):0} eyes {Degrees(d.Eyes.X):0} {Degrees(d.Eyes.Y):0} air {d.Air:0.00} spinW {d.Spin:0.00} open {d.Opening:0.00} body w {Degrees(d.AngularVelocity.Length()):0}"));
                }
                previousSpin = spin;
                // The eye moves with the head, plus at most a little of its own.
                worstMove = MathF.Max(worstMove, (shot.Position - p.Position).Length() - (headPosition - ph).Length());
            }
            previous = shot;
            previousHips = headPosition;
        }
        if (worstAcceleration >= 9000)
            foreach (var (t, line) in log.Where(l => MathF.Abs(l.T - worstAt) < 0.06f))
                Console.WriteLine($"  {name} {line}");
        // 250 deg/s of change in one 60 fps frame is a visible jolt; real head and eye movements stay below.
        Assert.True(worstAcceleration < 9000, $"{name}: the view's turning jumped by {worstAcceleration * Dt:0} deg/s in one frame at t={worstAt:0.00}");
        Assert.True(worstMove < 0.05f, $"{name}: the eye jumped {worstMove:0.00} m");
    }

    static float Ease(float s) => s * s * (3 - 2 * s);

    [Test]
    static void RidingABumpySlopeIsSmooth()
    {
        // Bumps that keep the rider near the in-the-air threshold: the worst case for flickering modes.
        static float Ground(float x, float z) => -0.25f * z + 0.35f * MathF.Sin(z * 0.9f) + 0.2f * MathF.Sin(z * 2.3f + 1);
        var world = new TestWorld(Ground);
        Smooth("bumps", world, 8, t =>
        {
            var z = 11 * t;
            var bob = 0.3f * MathF.Max(0, MathF.Sin(t * 5));   // little hops off the bumps
            return (new Vector3(0, Ground(0, z) + Terrain.HipHeight + bob, z), Facing(Vector3.UnitZ), Vector3.UnitZ);
        });
    }

    [Test]
    static void CarvingIsSmooth()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var position = Vector3.Zero;
        var lastT = 0f;
        Smooth("carving", world, 8, t =>
        {
            var heading = 0.6f * MathF.Sin(t * 1.8f);
            var travel = new Vector3(MathF.Sin(heading), 0, MathF.Cos(heading));
            position += travel * 12 * (t - lastT);
            lastT = t;
            position.Y = -0.25f * position.Z + Terrain.HipHeight;
            var lean = Quaternion.CreateFromAxisAngle(travel, -0.5f * MathF.Cos(t * 1.8f));
            return (position, lean * Facing(travel), travel);
        });
    }

    [Test]
    static void SwitchCarvingIsSmooth()
    {
        var world = new TestWorld((x, z) => -0.25f * z);
        var position = Vector3.Zero;
        var lastT = 0f;
        Smooth("switch carving", world, 8, t =>
        {
            var heading = 0.5f * MathF.Sin(t * 2.2f);
            var travel = new Vector3(MathF.Sin(heading), 0, MathF.Cos(heading));
            position += travel * 9 * (t - lastT);
            lastT = t;
            position.Y = -0.25f * position.Z + Terrain.HipHeight;
            return (position, Facing(-travel), -travel);
        });
    }

    /// <summary>Rides 1.5 s, winds up, then flies off a 0.6 m step with the shoulders turning by <paramref name="pose"/>.</summary>
    static void Trick(string name, Func<float, Quaternion> pose, float vy = 8)
    {
        var world = new TestWorld();
        const float g = 9.81f;
        var air = 2 * vy / g;
        Smooth(name, world, 1.5f + air + 1.5f, t =>
        {
            if (t < 1.5f)
            {
                // The wind-up: shoulders turn 60 degrees against the spin before takeoff, hips straight.
                var wind = Quaternion.CreateFromAxisAngle(Up, -1f * Ease(Math.Clamp((t - 0.9f) / 0.6f, 0, 1)));
                return (new Vector3(0, Terrain.HipHeight, 10 * (t - 1.5f)), wind * Facing(Vector3.UnitZ), Vector3.UnitZ);
            }
            var a = t - 1.5f;
            if (a < air)
            {
                var s = Ease(Math.Clamp(a / (air - 0.2f), 0, 1));
                var unwind = Quaternion.CreateFromAxisAngle(Up, -1f * (1 - Ease(Math.Clamp(a / 0.2f, 0, 1))));
                var y = MathF.Max(0.6f + vy * a - g / 2 * a * a, 0);
                return (new Vector3(0, Terrain.HipHeight + y, 10 * a), unwind * pose(s), Vector3.UnitZ);
            }
            var end = pose(1);
            var facing = Vector3.Transform(Vector3.UnitZ, end);
            return (new Vector3(0, Terrain.HipHeight, 10 * a), end, new Vector3(facing.X, 0, facing.Z));
        });
    }

    [Test]
    static void A720IsSmooth() => Trick("720", s => Quaternion.CreateFromAxisAngle(Up, 4 * MathF.PI * s));

    [Test]
    static void A1080IsSmooth() => Trick("1080", s => Quaternion.CreateFromAxisAngle(Up, 6 * MathF.PI * s), 9);

    [Test]
    static void ABackflipIsSmooth() => Trick("backflip", s => Quaternion.CreateFromAxisAngle(Vector3.UnitX, -2 * MathF.PI * s));

    [Test]
    static void ADub10IsSmooth() => Trick("dub 10", s => Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 1, 0)), 6 * MathF.PI * s), 10);

    [Test]
    static void ARailIsSmooth()
    {
        var world = new TestWorld().Box(new(-0.05f, 0, 15), new(0.05f, 0.6f, 25), 2);
        Smooth("rail", world, 4.5f, t =>
        {
            var z = 7 * t;
            var onRail = z is > 15.3f and < 25;
            var y = onRail ? 0.6f + Terrain.HipHeight : Terrain.HipHeight + (z is > 13.5f and <= 15.3f ? (z - 13.5f) / 1.8f * 0.6f : 0);
            return (new Vector3(0, y, z), Facing(Vector3.UnitZ), Vector3.UnitZ);
        });
    }
}
