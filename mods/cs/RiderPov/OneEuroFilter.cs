// The 1€ filter (Casiez, Roussel and Vogel, CHI 2012): a low-pass whose cutoff rises with speed.
// Slow movement is smoothed hard (no jitter while riding); fast movement passes almost untouched
// (a flip or a spin turns the view at once). Here on a rotation, measuring speed in rad/s.
using System.Numerics;

namespace RiderPov;

internal sealed class RotationFilter
{
    Quaternion? value;
    float speed;

    /// <summary>Cutoff at rest, Hz: lower is steadier.</summary>
    public float MinCutoff { get; set; } = 1.2f;
    /// <summary>How much the cutoff rises per rad/s of turning.</summary>
    public float Beta { get; set; } = 0.9f;
    const float SpeedCutoff = 1.5f;

    static float Alpha(float cutoff, float deltaTime)
    {
        var tau = 1 / (2 * MathF.PI * cutoff);
        return 1 / (1 + tau / deltaTime);
    }

    public void Reset() => value = null;

    public Quaternion Filter(Quaternion sample, float deltaTime)
    {
        if (value is not { } previous || deltaTime <= 0)
        {
            value = sample;
            speed = 0;
            return sample;
        }
        if (Quaternion.Dot(previous, sample) < 0)
            sample = -sample;
        var rate = PovMath.AngularVelocity(previous, sample, deltaTime).Length();
        speed += (rate - speed) * Alpha(SpeedCutoff, deltaTime);
        var cutoff = MinCutoff + Beta * speed;
        var filtered = Quaternion.Normalize(Quaternion.Slerp(previous, sample, Alpha(cutoff, deltaTime)));
        value = filtered;
        return filtered;
    }
}

internal sealed class PointFilter
{
    Vector3? value;
    Vector3 velocity;
    public float MinCutoff { get; set; } = 2f;
    public float Beta { get; set; } = 1.5f;
    const float SpeedCutoff = 1.5f;

    static float Alpha(float cutoff, float deltaTime) => 1 / (1 + 1 / (2 * MathF.PI * cutoff) / deltaTime);

    public void Reset() => value = null;

    public Vector3 Filter(Vector3 sample, float deltaTime)
    {
        if (value is not { } previous || deltaTime <= 0)
        {
            value = sample;
            velocity = Vector3.Zero;
            return sample;
        }
        velocity = Vector3.Lerp(velocity, (sample - previous) / deltaTime, Alpha(SpeedCutoff, deltaTime));
        var filtered = Vector3.Lerp(previous, sample, Alpha(MinCutoff + Beta * velocity.Length(), deltaTime));
        value = filtered;
        return filtered;
    }
}

/// <summary>
/// A critically damped rotation spring that also follows a reference turning rate. Shake well above its
/// natural frequency is removed; a steady spin at the reference rate is followed without lag; and its own
/// turning rate only ever changes gradually, so the output never jolts.
/// </summary>
internal sealed class RotationSpring
{
    Quaternion? value;
    Vector3 velocity;
    /// <summary>Natural frequency, rad/s.</summary>
    public float Stiffness { get; set; } = 14;

    public void Reset() => value = null;

    public Quaternion Filter(Quaternion target, Vector3 referenceVelocity, float deltaTime)
    {
        if (value is not { } current || deltaTime <= 0)
        {
            value = target;
            velocity = referenceVelocity;
            return target;
        }
        var steps = (int)Math.Clamp(MathF.Ceiling(deltaTime * Stiffness / 0.2f), 1, 16);
        var h = deltaTime / steps;
        for (var i = 0; i < steps; i++)
        {
            // Turn at the reference rate plus a correction towards the target that is capped, so a lag is
            // made up gently and the output never turns further than the body did.
            var error = PovMath.AngularVelocity(current, target, 1);   // rotation vector from current to target
            var correction = error * Stiffness;
            if (correction.Length() > 4f)
                correction *= 4f / correction.Length();
            var command = referenceVelocity + correction;
            velocity += (command - velocity) * MathF.Min(1, h * Stiffness * 2);
            var angle = velocity.Length() * h;
            if (angle > 1e-7f)
                current = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(velocity / velocity.Length(), angle) * current);
        }
        value = current;
        return current;
    }
}

/// <summary>
/// The head's inertia: the final view follows where it should look closely (a steady spin is followed
/// without lag), but its turning rate can only change by a bounded amount per second, like a real head
/// with mass. Whatever the decisions upstream do, the picture can't jolt.
/// </summary>
internal sealed class ViewInertia
{
    Quaternion? value, lastTarget;
    Vector3 velocity;
    /// <summary>How tightly it follows, rad/s.</summary>
    public float Stiffness { get; set; } = 25;
    /// <summary>Top angular acceleration, rad/s².</summary>
    public float MaxAcceleration { get; set; } = 90;
    /// <summary>How quickly a lag is made up (1/s), and the top speed of making it up (rad/s).</summary>
    public float CatchUpRate { get; set; } = 8;
    public float CatchUp { get; set; } = 1.5f;

    public void Reset()
    {
        value = lastTarget = null;
        velocity = Vector3.Zero;
    }

    public Quaternion Follow(Quaternion target, float deltaTime)
    {
        if (value is not { } current || lastTarget is not { } previous || deltaTime <= 0)
        {
            value = lastTarget = target;
            velocity = Vector3.Zero;
            return target;
        }
        var targetVelocity = PovMath.AngularVelocity(previous, target, deltaTime);
        if (!PovMath.IsFinite(targetVelocity) || targetVelocity.Length() > 40)
            targetVelocity = Vector3.Zero;
        lastTarget = target;
        var steps = (int)Math.Clamp(MathF.Ceiling(deltaTime * Stiffness / 0.2f), 1, 16);
        var h = deltaTime / steps;
        for (var i = 0; i < steps; i++)
        {
            // Aim for the target's own turning rate plus a gentle, capped catch-up: a lag is made up at no
            // more than CatchUp, so the view never races past and never turns further than it should.
            var error = PovMath.AngularVelocity(current, target, 1);
            var catchUp = error * CatchUpRate;
            if (catchUp.Length() > CatchUp)
                catchUp *= CatchUp / catchUp.Length();
            var acceleration = (targetVelocity + catchUp - velocity) * Stiffness;
            if (acceleration.Length() > MaxAcceleration)
                acceleration *= MaxAcceleration / acceleration.Length();
            velocity += acceleration * h;
            var angle = velocity.Length() * h;
            if (angle > 1e-7f)
                current = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(velocity / velocity.Length(), angle) * current);
        }
        value = current;
        return current;
    }
}
