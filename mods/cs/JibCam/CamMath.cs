using Jibbers.Sdk;

namespace JibCam;

/// <summary>Vector and quaternion math in Unity's conventions (left-handed, Y up, +Z forward). No game calls.</summary>
internal static class CamMath
{
    public static float Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vector3 Cross(Vector3 a, Vector3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static float Length(Vector3 v) => MathF.Sqrt(Dot(v, v));

    public static Vector3 Normalize(Vector3 v, Vector3 fallback)
    {
        var l = Length(v);
        return l < 1e-6f ? fallback : v * (1 / l);
    }

    public static Quaternion Mul(Quaternion a, Quaternion b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    public static Vector3 Rotate(Quaternion q, Vector3 v)
    {
        var u = new Vector3(q.X, q.Y, q.Z);
        return u * (2 * Dot(u, v)) + v * (q.W * q.W - Dot(u, u)) + Cross(u, v) * (2 * q.W);
    }

    public static Quaternion Normalize(Quaternion q)
    {
        var l = MathF.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return l < 1e-6f ? Quaternion.Identity : new(q.X / l, q.Y / l, q.Z / l, q.W / l);
    }

    /// <summary>The rotation whose +Z is <paramref name="forward"/> and whose +Y leans to <paramref name="up"/> (Unity's Quaternion.LookRotation).</summary>
    public static Quaternion LookRotation(Vector3 forward, Vector3 up)
    {
        var z = Normalize(forward, new(0, 0, 1));
        var x = Cross(up, z);
        if (Length(x) < 1e-5f) x = Cross(Math.Abs(z.Y) < 0.9f ? new(0, 1, 0) : new(1, 0, 0), z);
        x = Normalize(x, new(1, 0, 0));
        var y = Cross(z, x);
        // Columns x, y, z of the rotation matrix.
        float m00 = x.X, m01 = y.X, m02 = z.X, m10 = x.Y, m11 = y.Y, m12 = z.Y, m20 = x.Z, m21 = y.Z, m22 = z.Z;
        var trace = m00 + m11 + m22;
        Quaternion q;
        if (trace > 0)
        {
            var s = MathF.Sqrt(trace + 1) * 2;
            q = new((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25f * s);
        }
        else if (m00 > m11 && m00 > m22)
        {
            var s = MathF.Sqrt(1 + m00 - m11 - m22) * 2;
            q = new(0.25f * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s);
        }
        else if (m11 > m22)
        {
            var s = MathF.Sqrt(1 + m11 - m00 - m22) * 2;
            q = new((m01 + m10) / s, 0.25f * s, (m12 + m21) / s, (m02 - m20) / s);
        }
        else
        {
            var s = MathF.Sqrt(1 + m22 - m00 - m11) * 2;
            q = new((m02 + m20) / s, (m12 + m21) / s, 0.25f * s, (m10 - m01) / s);
        }
        return Normalize(q);
    }

    /// <summary>A turn of <paramref name="degrees"/> about the world's up axis.</summary>
    public static Quaternion Yaw(float degrees)
    {
        var h = degrees * MathF.PI / 360;
        return new(0, MathF.Sin(h), 0, MathF.Cos(h));
    }

    /// <summary>A tilt of <paramref name="degrees"/> up (positive) about the local right axis.</summary>
    public static Quaternion PitchUp(float degrees)
    {
        var h = -degrees * MathF.PI / 360; // Unity: +X turns the view down
        return new(MathF.Sin(h), 0, 0, MathF.Cos(h));
    }

    /// <summary>
    /// The world direction through a point of the picture (<paramref name="x"/>, <paramref name="y"/>
    /// 0..1 from its top left) of a camera turned <paramref name="rotation"/> with a vertical field of
    /// view <paramref name="fovDegrees"/> and the picture's <paramref name="aspect"/> (width / height).
    /// </summary>
    public static Vector3 RayThrough(Quaternion rotation, float fovDegrees, float aspect, float x, float y)
    {
        var t = MathF.Tan(fovDegrees * MathF.PI / 360);
        var local = new Vector3((2 * x - 1) * t * aspect, (1 - 2 * y) * t, 1);
        return Normalize(Rotate(rotation, local), new(0, 0, 1));
    }

    /// <summary>
    /// Which way (degrees about up, 0 = +Z) a rotation faces. Pointing straight up or down, the
    /// top of the picture says it instead.
    /// </summary>
    public static float HeadingOf(Quaternion q)
    {
        var f = Rotate(q, new(0, 0, 1));
        if (f.X * f.X + f.Z * f.Z < 0.04f)
        {
            var u = Rotate(q, new(0, 1, 0));
            f = f.Y < 0 ? u : u * -1;
        }
        return MathF.Atan2(f.X, f.Z) * 180 / MathF.PI;
    }

    /// <summary>Spherical blend from <paramref name="a"/> towards <paramref name="b"/> by <paramref name="t"/> (0..1), the short way round.</summary>
    public static Quaternion Slerp(Quaternion a, Quaternion b, float t)
    {
        var d = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        if (d < 0) { b = new(-b.X, -b.Y, -b.Z, -b.W); d = -d; }
        if (d > 0.9995f)
            return Normalize(new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t));
        var th = MathF.Acos(Math.Clamp(d, -1, 1));
        var s = MathF.Sin(th);
        float wa = MathF.Sin((1 - t) * th) / s, wb = MathF.Sin(t * th) / s;
        return new(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
    }

    /// <summary>How far to move towards a target this frame for a smoothing of 0 (instant) to 1 (very slow).</summary>
    public static float Follow(float smoothing, float dt)
    {
        if (smoothing <= 0.001f) return 1;
        var rate = 60f * MathF.Pow(1 - Math.Clamp(smoothing, 0, 0.97f), 1.6f); // 60/s (snappy) down to ~2/s
        return 1 - MathF.Exp(-rate * dt);
    }

    /// <summary>The recording size for a quality name, 16:9 (or 9:16 upright).</summary>
    public static (int W, int H) VideoSize(string quality, bool portrait)
    {
        var lines = quality switch { "1440p" => 1440, "1080p" => 1080, "720p" => 720, _ => 1080 };
        var wide = lines * 16 / 9;
        return portrait ? (lines, wide) : (wide, lines);
    }

    /// <summary>The phone preview size: its short side in lines, same shape as the video.</summary>
    public static (int W, int H) PreviewSize(string preview, bool portrait)
    {
        var lines = preview.StartsWith("Low") ? 360 : preview.StartsWith("High") ? 720 : 540;
        var wide = (lines * 16 / 9 + 7) / 8 * 8;
        return portrait ? (lines, wide) : (wide, lines);
    }
}
