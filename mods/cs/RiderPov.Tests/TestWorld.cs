using System.Numerics;
using RiderPov;

/// <summary>A small map for the tests: a height field of snow plus boxes (rails, decks).</summary>
sealed class TestWorld : IWorld
{
    readonly Func<float, float, float> ground;
    readonly List<(Vector3 Min, Vector3 Max, int Id)> boxes = new();
    public int Casts;

    public TestWorld(Func<float, float, float>? ground = null) => this.ground = ground ?? ((_, _) => 0);

    public TestWorld Box(Vector3 min, Vector3 max, int id)
    {
        boxes.Add((min, max, id));
        return this;
    }

    public float Height(float x, float z) => ground(x, z);

    public WorldHit? Cast(Vector3 origin, Vector3 direction, float length)
    {
        Casts++;
        WorldHit? best = null;
        foreach (var (min, max, id) in boxes)
            if (Slab(origin, direction, length, min, max) is { } hit && (best is null || hit.Distance < best.Value.Distance))
                best = hit with { SurfaceId = id };
        if (Snow(origin, direction, best?.Distance ?? length) is { } snow)
            best = snow;
        return best;
    }

    WorldHit? Snow(Vector3 origin, Vector3 direction, float length)
    {
        float Above(float t)
        {
            var p = origin + direction * t;
            return p.Y - ground(p.X, p.Z);
        }
        if (Above(0) < 0)
            return null;
        const float step = 0.05f;
        for (var t = step; t <= length + 1e-4f; t += step)
        {
            var at = MathF.Min(t, length);
            if (Above(at) > 0)
                continue;
            float lo = at - step, hi = at;
            for (var i = 0; i < 20; i++)
            {
                var mid = (lo + hi) / 2;
                if (Above(mid) > 0) lo = mid; else hi = mid;
            }
            var p = origin + direction * hi;
            const float e = 0.05f;
            var normal = Vector3.Normalize(new Vector3(ground(p.X - e, p.Z) - ground(p.X + e, p.Z), 2 * e, ground(p.X, p.Z - e) - ground(p.X, p.Z + e)));
            return new WorldHit(hi, p, normal, 1, true);
        }
        return null;
    }

    static WorldHit? Slab(Vector3 o, Vector3 d, float length, Vector3 min, Vector3 max)
    {
        float tMin = 0, tMax = length;
        var normal = Vector3.Zero;
        for (var axis = 0; axis < 3; axis++)
        {
            float origin = axis == 0 ? o.X : axis == 1 ? o.Y : o.Z;
            float dir = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
            float lo = axis == 0 ? min.X : axis == 1 ? min.Y : min.Z;
            float hi = axis == 0 ? max.X : axis == 1 ? max.Y : max.Z;
            if (MathF.Abs(dir) < 1e-8f)
            {
                if (origin < lo || origin > hi) return null;
                continue;
            }
            var t1 = (lo - origin) / dir;
            var t2 = (hi - origin) / dir;
            var n = -MathF.Sign(dir);
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin)
            {
                tMin = t1;
                normal = axis == 0 ? new(n, 0, 0) : axis == 1 ? new(0, n, 0) : new(0, 0, n);
            }
            tMax = MathF.Min(tMax, t2);
            if (tMin > tMax) return null;
        }
        return new WorldHit(tMin, o + d * tMin, normal, 0, false);
    }
}

/// <summary>Builds what the game adapter would measure for a rider at a pose.</summary>
static class Riders
{
    public const float Dt = 1f / 60;

    /// <param name="body">The shoulders' rotation.</param>
    /// <param name="head">The head bone's rotation (default: the shoulders').</param>
    /// <param name="hips">Where the hips face (default: where the shoulders face).</param>
    public static RiderFrame At(TestWorld world, Vector3 hips, Quaternion body, float dt = Dt, Quaternion? head = null, Vector3? pelvis = null)
    {
        var up = Vector3.Transform(Vector3.UnitY, body);
        var forward = Vector3.Transform(Vector3.UnitZ, body);
        var feet = hips - up * Terrain.HipHeight;
        var lowest = MathF.Min(feet.Y, hips.Y - 0.2f);
        var under = world.Cast(new Vector3(feet.X, lowest + 0.5f, feet.Z), -Vector3.UnitY, 40);
        var clearance = under is { } u ? u.Distance - 0.5f : 30;
        var headPoint = hips + up * 0.65f;
        var headHeight = world.Cast(headPoint + Vector3.UnitY * 0.5f, -Vector3.UnitY, 40) is { } h0 ? h0.Distance - 0.5f : 30;
        return new RiderFrame(dt, headPoint, head ?? body, forward, up, hips, MathF.Max(MathF.Min(clearance, headHeight), 0),
            under is { } h ? h with { Distance = MathF.Max(h.Distance - 0.5f, 0) } : null, pelvis ?? forward, MathF.Max(headHeight, 0));
    }

    public static Quaternion Facing(Vector3 forward) => PovMath.LookRotation(forward, Vector3.UnitY);
}
