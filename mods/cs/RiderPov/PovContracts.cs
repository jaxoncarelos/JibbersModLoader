using System.Numerics;

namespace RiderPov;

/// <summary>A ray hit. <paramref name="SurfaceId"/> identifies the collider; <paramref name="Terrain"/> is the snow itself.</summary>
internal readonly record struct WorldHit(float Distance, Vector3 Point, Vector3 Normal, int SurfaceId, bool Terrain);

/// <summary>The map, as far as the gaze needs it: one ray cast that ignores the rider's own body.</summary>
internal interface IWorld
{
    WorldHit? Cast(Vector3 origin, Vector3 direction, float length);
}

/// <summary>One measurement of the rider, taken after the game moved everything this frame.</summary>
/// <param name="Head">Head bone position.</param>
/// <param name="HeadRotation">Head bone rotation (its Z looks forward, Y up).</param>
/// <param name="ChestForward">Where the torso faces (perpendicular to the shoulder line).</param>
/// <param name="ChestUp">Hips to neck.</param>
/// <param name="Hips">Hips bone position, the closest thing to the centre of mass.</param>
/// <param name="Clearance">How high the lowest part of the body is above what's under it.</param>
/// <param name="UnderFeet">What's straight under the lowest foot.</param>
/// <param name="PelvisForward">Where the hips face (perpendicular to the thighs): unlike the shoulders, they don't wind up for a spin.</param>
/// <param name="HeadHeight">How high the head is above what's under it.</param>
internal readonly record struct RiderFrame(
    float DeltaTime,
    Vector3 Head,
    Quaternion HeadRotation,
    Vector3 ChestForward,
    Vector3 ChestUp,
    Vector3 Hips,
    float Clearance,
    WorldHit? UnderFeet,
    Vector3 PelvisForward,
    float HeadHeight);

internal enum GazeMode { Smart, Head, Travel }

internal enum GazePhase { Riding, Approach, Airborne, Grinding, Crashing }

internal sealed record PovOptions
{
    public GazeMode Mode { get; init; } = GazeMode.Smart;
    /// <summary>How far ahead on the snow you look while riding, in seconds of travel.</summary>
    public float LookAheadSeconds { get; init; } = 1.2f;
    /// <summary>How far below what you're looking at the head is held on the snow, degrees: brings the ski tips into view.</summary>
    public float LookDown { get; init; } = 12;
    public bool SpotLandings { get; init; } = true;
    /// <summary>In the air, how strongly the landing paces the view's turning (radians, under 1 so the view never stops or reverses).</summary>
    public float SpotPull { get; init; } = 0.6f;
    public bool FollowRails { get; init; } = true;
    public bool ReadJumps { get; init; } = true;
    /// <summary>Riding switch, the head turns over one shoulder towards where you're going.</summary>
    public bool LookOverShoulder { get; init; } = true;
    /// <summary>How far the head turns from the shoulders on the snow (neck), degrees.</summary>
    public float NeckTurn { get; init; } = 95;
    /// <summary>The head's top turning speed relative to the shoulders, degrees per second (on the snow at most 400).</summary>
    public float HeadSpeed { get; init; } = 500;
    /// <summary>0 = raw head (every bump shakes the view), 1 = very steady.</summary>
    public float Steadiness { get; init; } = 0.6f;
    /// <summary>How much of the view's roll is removed on the snow, 0..1. In the air only what a neck can take out (35°).</summary>
    public float LevelOnSnow { get; init; } = 0.7f;
    public bool ThirdPersonWhenCrashing { get; init; } = false;
    public float FieldOfView { get; init; } = 95;
    public float EyeUp { get; init; } = 0.12f;
    public float EyeForward { get; init; } = 0.1f;
}

/// <summary>What the camera shows this frame. Inactive = give the game its own camera back.</summary>
internal readonly record struct PovShot(
    bool Active,
    Vector3 Position,
    Quaternion Rotation,
    float FieldOfView,
    GazePhase Phase,
    Vector3? Target,
    bool Spotting);
