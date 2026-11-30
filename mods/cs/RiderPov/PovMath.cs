using System.Numerics;

namespace RiderPov;

/// <summary>Vector helpers in Unity's convention: Y up, Z forward, X right.</summary>
internal static class PovMath
{
    public static readonly Vector3 Up = Vector3.UnitY;

    /// <summary>Fraction of the remaining distance an exponential follow covers this frame.</summary>
    public static float Blend(float deltaTime, float rate) => 1 - MathF.Exp(-MathF.Max(rate, 0) * deltaTime);

    public static Vector3 Normalize(Vector3 v, Vector3 fallback)
    {
        var length = v.Length();
        return length > 1e-5f && float.IsFinite(length) ? v / length : fallback;
    }

    public static Vector3 Horizontal(Vector3 v) => new(v.X, 0, v.Z);

    public static float Smoothstep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    public static float Radians(float degrees) => degrees * MathF.PI / 180;
    public static float Degrees(float radians) => radians * 180 / MathF.PI;

    public static float Angle(Vector3 a, Vector3 b) => MathF.Acos(Math.Clamp(Vector3.Dot(Normalize(a, Vector3.UnitZ), Normalize(b, Vector3.UnitZ)), -1, 1));

    public static Vector3 Rotate(Quaternion rotation, Vector3 v) => Vector3.Transform(v, rotation);

    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>Any unit vector perpendicular to <paramref name="v"/>.</summary>
    public static Vector3 Perpendicular(Vector3 v)
    {
        var other = MathF.Abs(v.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        return Normalize(Vector3.Cross(v, other), Vector3.UnitX);
    }

    /// <summary>Turns unit vector <paramref name="from"/> towards <paramref name="to"/> by at most <paramref name="maxRadians"/>.</summary>
    public static Vector3 RotateTowards(Vector3 from, Vector3 to, float maxRadians)
    {
        var angle = Angle(from, to);
        if (angle < 1e-5f || maxRadians <= 0)
            return maxRadians <= 0 ? from : to;
        var axis = Vector3.Cross(from, to);
        axis = axis.LengthSquared() < 1e-10f ? Perpendicular(from) : Vector3.Normalize(axis);
        return Normalize(Rotate(Quaternion.CreateFromAxisAngle(axis, MathF.Min(angle, maxRadians)), from), to);
    }

    /// <summary>Unity's Quaternion.LookRotation: Z along <paramref name="forward"/>, Y as close to <paramref name="up"/> as possible.</summary>
    public static Quaternion LookRotation(Vector3 forward, Vector3 up)
    {
        var z = Normalize(forward, Vector3.UnitZ);
        var x = Vector3.Cross(up, z);
        if (x.LengthSquared() < 1e-8f)
            x = Vector3.Cross(Perpendicular(z), z);
        x = Vector3.Normalize(x);
        var y = Vector3.Cross(z, x);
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
        return Quaternion.Normalize(q);
    }

    /// <summary>Angular velocity (world, rad/s) that turns <paramref name="previous"/> into <paramref name="current"/> in <paramref name="deltaTime"/>.</summary>
    public static Vector3 AngularVelocity(Quaternion previous, Quaternion current, float deltaTime)
    {
        var delta = Quaternion.Normalize(current * Quaternion.Conjugate(previous));
        if (delta.W < 0)
            delta = new(-delta.X, -delta.Y, -delta.Z, -delta.W);
        var sinHalf = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y + delta.Z * delta.Z);
        if (sinHalf < 1e-6f || deltaTime <= 0)
            return Vector3.Zero;
        var angle = 2 * MathF.Atan2(sinHalf, delta.W);
        return new Vector3(delta.X, delta.Y, delta.Z) / sinHalf * (angle / deltaTime);
    }
}
