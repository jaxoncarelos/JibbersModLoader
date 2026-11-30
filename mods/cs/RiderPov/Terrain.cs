// Reading the slope ahead the way a rider does: where the snow goes, where a jump's lip is, where a
// jump or rail drops you, and where a rail ends. Everything is ray casts against IWorld.
using System.Numerics;
using static RiderPov.PovMath;

namespace RiderPov;

internal readonly record struct Landing(Vector3 Point, float Seconds, Vector3 Normal);

/// <summary>A jump's lip ahead: where you take off, how fast and which way, and where that drops you.</summary>
internal readonly record struct Lip(Vector3 Point, float Distance, Vector3 TakeoffVelocity, Landing? Landing);

/// <summary>A rail or box ahead (or under you): where you get on and where it ends.</summary>
internal readonly record struct Rail(int SurfaceId, Vector3 Start, Vector3 End, float Distance);

internal readonly record struct Scan(Vector3? AheadPoint, Lip? Lip, Rail? Rail);

internal static class Terrain
{
    /// <summary>Height of the hips above the feet: trajectories are of the hips, landings are of the feet.</summary>
    public const float HipHeight = 0.75f;
    const float RailHalfWidthProbe = 0.45f;
    const float LipDrop = 0.9f;

    /// <summary>
    /// Where a body flying from <paramref name="origin"/> at <paramref name="velocity"/> meets the map: the
    /// ballistic arc split into short straight casts.
    /// </summary>
    public static Landing? PredictLanding(IWorld world, Vector3 origin, Vector3 velocity, float gravity, float maxSeconds = 4, float step = 0.08f)
    {
        var position = origin;
        var current = velocity;
        var fall = new Vector3(0, -gravity, 0);
        for (var time = 0f; time < maxSeconds; time += step)
        {
            var next = position + current * step + fall * (0.5f * step * step);
            current += fall * step;
            var segment = next - position;
            var length = segment.Length();
            if (length > 1e-4f && world.Cast(position, segment / length, length) is { } hit)
                return new(hit.Point, time + step * hit.Distance / length, hit.Normal);
            position = next;
        }
        return null;
    }

    /// <summary>
    /// Whether the thing under <paramref name="point"/> is a rail or box: something standing above what's
    /// beside it. Half a metre to each side there must be nothing at about the same height. Which object a
    /// side hit belongs to doesn't matter: maps build the ground from many separate pieces, and a tile next
    /// to a tile is still ground.
    /// </summary>
    public static bool IsNarrow(IWorld world, Vector3 point, Vector3 travel, int surfaceId)
    {
        var across = Normalize(Vector3.Cross(Up, Horizontal(travel)), Vector3.UnitX);
        foreach (var side in new[] { -RailHalfWidthProbe, RailHalfWidthProbe })
        {
            if (world.Cast(point + across * side + Up * 0.5f, -Up, 1.5f) is { } hit && hit.Point.Y > point.Y - 0.15f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Follows a rail from <paramref name="start"/> along the travel, stepping over its top, and returns the
    /// last point still on the same object. Sloped and kinked rails are followed because each step casts
    /// down from the height of the previous one.
    /// </summary>
    public static Vector3 FindRailEnd(IWorld world, Vector3 start, Vector3 travel, int surfaceId, float maxLength = 45, float step = 0.4f)
    {
        var direction = Normalize(Horizontal(travel), Vector3.UnitZ);
        var last = start;
        for (var walked = step; walked <= maxLength; walked += step)
        {
            var probe = last + direction * step;
            if (world.Cast(new Vector3(probe.X, last.Y + 0.9f, probe.Z), -Up, 1.8f) is not { } hit || hit.SurfaceId != surfaceId)
                break;
            last = hit.Point;
        }
        return last;
    }

    /// <summary>
    /// Samples the snow along the travel: the point you'd look at while riding, the first jump lip (the
    /// ground drops away from the slope you're on) and the first rail, whichever comes first.
    /// </summary>
    public static Scan ScanAhead(IWorld world, Vector3 hips, Vector3 velocity, float lookAheadSeconds, float gravity)
    {
        var flat = Horizontal(velocity);
        var speed = flat.Length();
        if (speed < 1.5f)
            return new(null, null, null);
        var direction = flat / speed;
        var reach = Math.Clamp(speed * MathF.Max(lookAheadSeconds, 0.3f) * 1.8f, 8, 45);
        const int samples = 24;
        var step = reach / samples;
        var lookDistance = Math.Clamp(speed * lookAheadSeconds, 3, 35);
        var feet = hips.Y - HipHeight;
        Vector3? ahead = null;
        // Start from your own feet and the slope you're riding, so a lip right in front still shows.
        float? previousHeight = feet, previousSlope = Math.Clamp(velocity.Y / speed, -3, 3);
        var previousPoint = new Vector3(hips.X, feet, hips.Z);
        for (var index = 1; index <= samples; index++)
        {
            var distance = index * step;
            var column = hips + direction * distance;
            var hit = world.Cast(new Vector3(column.X, feet + 6, column.Z), -Up, 40);
            if (hit is { } ground)
            {
                // A low, narrow object on the line is a rail or box: you look at where it ends.
                var expected = previousHeight is { } h ? h + (previousSlope ?? 0) * step : feet;
                if (!ground.Terrain && ground.Point.Y - expected < 1.8f && ground.Point.Y - expected > -1.5f && IsNarrow(world, ground.Point, direction, ground.SurfaceId))
                {
                    // Only something that runs on for a while is a rail or box to ride.
                    var end = FindRailEnd(world, ground.Point, direction, ground.SurfaceId);
                    if (Vector3.Dot(end - ground.Point, direction) > 1.5f)
                        return new(ahead ?? ground.Point, null, new Rail(ground.SurfaceId, ground.Point, end, distance));
                }
            }
            var height = hit?.Point.Y;
            if (previousHeight is { } last && previousSlope is { } slope && (height is null || height < last + slope * step - LipDrop))
            {
                // The snow falls away from the line you're riding: a lip (kicker, step-down, cliff).
                var lipDirection = Normalize(direction + Up * slope, direction);
                var takeoff = lipDirection * MathF.Max(speed, velocity.Length());
                var landing = PredictLanding(world, previousPoint + Up * (HipHeight + 0.05f), takeoff, gravity);
                var lip = new Lip(previousPoint, distance - step, takeoff, landing);
                // Tiny rollers aren't jumps: only count it if you'd really fly.
                if (landing is null || landing.Value.Seconds > 0.35f)
                    return new(ahead ?? previousPoint, lip, null);
            }
            if (hit is { } sample)
            {
                if (ahead is null && distance >= lookDistance)
                    ahead = sample.Point;
                previousSlope = previousHeight is { } before ? (sample.Point.Y - before) / step : 0;
                previousHeight = sample.Point.Y;
                previousPoint = sample.Point;
            }
        }
        return new(ahead ?? (previousHeight is not null ? previousPoint : null), null, null);
    }
}

/// <summary>
/// Fits the flight so far with a parabola. The hips swing round the centre of mass during flips, so
/// their raw velocity is noisy; the fitted arc is smooth and also measures the game's gravity.
/// </summary>
internal sealed class FlightFit
{
    readonly List<(float T, Vector3 P)> samples = new();
    float clock;

    public void Reset()
    {
        samples.Clear();
        clock = 0;
    }

    public void Add(float deltaTime, Vector3 position)
    {
        clock += deltaTime;
        if (samples.Count >= 400)
            samples.RemoveAt(0);
        samples.Add((clock, position));
    }

    public float Span => samples.Count < 2 ? 0 : samples[^1].T - samples[0].T;

    /// <summary>Position, velocity and gravity of the fitted arc now, or null with too little flight to fit.</summary>
    public (Vector3 Position, Vector3 Velocity, float Gravity)? Solve()
    {
        if (samples.Count < 8 || Span < 0.15f)
            return null;
        var t0 = samples[^1].T;
        // Least squares in time relative to now: x = a + b t (horizontal), y = a + b t + c t².
        double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, sx = 0, sxt = 0, sz = 0, szt = 0, sy = 0, syt = 0, sytt = 0;
        foreach (var (time, p) in samples)
        {
            double t = time - t0, tt = t * t;
            s0 += 1; s1 += t; s2 += tt; s3 += tt * t; s4 += tt * tt;
            sx += p.X; sxt += p.X * t; sz += p.Z; szt += p.Z * t;
            sy += p.Y; syt += p.Y * t; sytt += p.Y * tt;
        }
        var linear = s0 * s2 - s1 * s1;
        if (Math.Abs(linear) < 1e-9)
            return null;
        double bx = (s0 * sxt - s1 * sx) / linear, ax = (sx - bx * s1) / s0;
        double bz = (s0 * szt - s1 * sz) / linear, az = (sz - bz * s1) / s0;
        // 3x3 normal equations for y.
        var m = new double[3, 4] { { s0, s1, s2, sy }, { s1, s2, s3, syt }, { s2, s3, s4, sytt } };
        if (!SolveInPlace(m))
            return null;
        double ay = m[0, 3], by = m[1, 3], cy = m[2, 3];
        var gravity = (float)(-2 * cy);
        var result = (new Vector3((float)ax, (float)ay, (float)az), new Vector3((float)bx, (float)by, (float)bz), gravity);
        return IsFinite(result.Item1) && IsFinite(result.Item2) && float.IsFinite(gravity) ? result : null;
    }

    static bool SolveInPlace(double[,] m)
    {
        for (var column = 0; column < 3; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < 3; row++)
                if (Math.Abs(m[row, column]) > Math.Abs(m[pivot, column]))
                    pivot = row;
            if (Math.Abs(m[pivot, column]) < 1e-12)
                return false;
            for (var k = 0; k < 4; k++)
                (m[column, k], m[pivot, k]) = (m[pivot, k], m[column, k]);
            for (var row = 0; row < 3; row++)
            {
                if (row == column)
                    continue;
                var factor = m[row, column] / m[column, column];
                for (var k = column; k < 4; k++)
                    m[row, k] -= factor * m[column, k];
            }
        }
        for (var row = 0; row < 3; row++)
            m[row, 3] /= m[row, row];
        return true;
    }
}
