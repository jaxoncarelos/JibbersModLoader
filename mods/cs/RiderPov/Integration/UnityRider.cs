using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using N = System.Numerics;

namespace RiderPov;

/// <summary>
/// Finds the followed rider's bones (QuickRigCharacter_*) and measures them each frame: head, torso
/// orientation from the shoulder line and spine, and how high the body is above what's under it.
/// </summary>
internal sealed class UnityRider : IDisposable
{
    const string Prefix = "QuickRigCharacter_";
    readonly Action<string> log;
    GameRef? head, neck, hips, leftShoulder, rightShoulder, leftFoot, rightFoot, leftThigh, rightThigh;
    nint followed;
    float searchCooldown;
    // The rig's left/right naming decides the sign of shoulder-line forward; learned against the head.
    float sideVotes;
    int votes;
    bool loggedBones;

    public nint Root { get; private set; }
    /// <summary>The rider's character object (skis, poles and body all hang under it).</summary>
    public nint Character { get; private set; }
    public nint HeadBone => head?.Target ?? 0;

    public UnityRider(Action<string> log) => this.log = log;

    public RiderFrame? Read(nint target, IWorld world, float deltaTime)
    {
        if (target != followed || head is null || Unity.IsNull(head.Target) || hips is null || Unity.IsNull(hips.Target))
        {
            if (target != followed)
            {
                Release();
                followed = target;
                searchCooldown = 0;
            }
            if ((searchCooldown -= deltaTime) > 0 || target == 0 || Unity.IsNull(target))
                return null;
            searchCooldown = 1;
            if (!Find(target))
                return null;
        }

        var headPosition = Point(head)!.Value;
        var headRotation = Unity.Call<Quaternion>(head!.Target, "get_rotation");
        var rotation = N.Quaternion.Normalize(new N.Quaternion(headRotation.X, headRotation.Y, headRotation.Z, headRotation.W));
        var hipsPosition = Point(hips)!.Value;
        var neckPosition = Point(neck) ?? headPosition;
        var chestUp = PovMath.Normalize(neckPosition - hipsPosition, N.Vector3.UnitY);
        var headForward = N.Vector3.Transform(N.Vector3.UnitZ, rotation);
        var chestForward = headForward;
        if (Point(leftShoulder) is { } left && Point(rightShoulder) is { } right)
        {
            var across = N.Vector3.Cross(right - left, chestUp);
            if (across.LengthSquared() > 1e-6f)
            {
                across = N.Vector3.Normalize(across);
                if (votes < 240)
                {
                    sideVotes += N.Vector3.Dot(across, headForward);
                    votes++;
                }
                chestForward = sideVotes >= 0 ? across : -across;
            }
        }

        // The hips' facing from the thighs; the same left/right sign as the shoulder line.
        var pelvisForward = chestForward;
        if (Point(leftThigh) is { } leftHip && Point(rightThigh) is { } rightHip)
        {
            var across = N.Vector3.Cross(rightHip - leftHip, chestUp);
            if (across.LengthSquared() > 1e-6f)
                pelvisForward = N.Vector3.Normalize(across) * (sideVotes >= 0 ? 1 : -1);
        }

        var feet = new[] { Point(leftFoot), Point(rightFoot) }.Where(p => p is not null).Select(p => p!.Value).ToArray();
        var lowestFoot = feet.Length > 0 ? feet.MinBy(p => p.Y) : hipsPosition - chestUp * Terrain.HipHeight;
        const float lift = 0.5f;
        var under = world.Cast(lowestFoot + N.Vector3.UnitY * lift, -N.Vector3.UnitY, 40);
        var headHeight = Down(world, headPosition) - lift;
        var clearance = new[] { under?.Distance ?? 40, Down(world, hipsPosition) - 0.45f }.Min() - lift;
        var underFeet = under is { } hit ? hit with { Distance = MathF.Max(hit.Distance - lift, 0) } : (WorldHit?)null;
        return new RiderFrame(deltaTime, headPosition, rotation, chestForward, chestUp, hipsPosition, MathF.Max(clearance, 0), underFeet, pelvisForward, MathF.Max(headHeight, 0));
    }

    static float Down(IWorld world, N.Vector3 point) => world.Cast(point + N.Vector3.UnitY * 0.5f, -N.Vector3.UnitY, 40)?.Distance ?? 40;

    bool Find(nint target)
    {
        var root = Unity.Call(Unity.Transform(target), "get_root");
        if (root == 0 || Unity.IsNull(root))
            return false;
        var origin = Unity.Position(target);
        var bones = Unity.GetComponentsInChildren(root, Unity.Class("UnityEngine.Transform"), true)
            .Where(bone => !Unity.IsNull(bone))
            .Select(bone => (Bone: bone, Name: Unity.Name(bone)))
            .Where(bone => bone.Name.StartsWith(Prefix, StringComparison.Ordinal))
            .ToList();
        // Several riders can share a root (replays, other players): take each bone nearest the followed one.
        nint Nearest(params string[] names)
        {
            foreach (var name in names)
            {
                var found = bones.Where(bone => bone.Name == Prefix + name).Select(bone => bone.Bone)
                    .OrderBy(bone => (Unity.Position(bone) - origin).Magnitude).FirstOrDefault();
                if (found != 0)
                    return found;
            }
            return 0;
        }
        var headBone = Nearest("Head");
        var hipsBone = Nearest("Hips");
        if (headBone == 0 || hipsBone == 0)
        {
            if (!loggedBones)
            {
                loggedBones = true;
                log($"rider POV: the rider's head or hips bone wasn't found ({bones.Count} rig bones)");
            }
            return false;
        }
        GameRef? Own(nint bone) => bone == 0 ? null : new GameRef(bone);
        head = new GameRef(headBone);
        hips = new GameRef(hipsBone);
        neck = Own(Nearest("Neck"));
        leftShoulder = Own(Nearest("LeftShoulder", "LeftArm"));
        rightShoulder = Own(Nearest("RightShoulder", "RightArm"));
        leftFoot = Own(Nearest("LeftFoot"));
        rightFoot = Own(Nearest("RightFoot"));
        leftThigh = Own(Nearest("LeftUpLeg", "LeftThigh"));
        rightThigh = Own(Nearest("RightUpLeg", "RightThigh"));
        var character = Unity.Call(Unity.Transform(hipsBone), "get_parent");
        Character = character != 0 && !Unity.IsNull(character) ? character : Unity.Transform(hipsBone);
        Root = root;
        sideVotes = 0;
        votes = 0;
        log($"rider POV: rider found under '{Unity.Name(Character)}' (neck {(neck is null ? "no" : "yes")}, shoulders {(leftShoulder is null || rightShoulder is null ? "no" : "yes")}, feet {(leftFoot is null ? 0 : 1) + (rightFoot is null ? 0 : 1)}, thighs {(leftThigh is null || rightThigh is null ? "no" : "yes")})");
        return true;
    }

    static N.Vector3? Point(GameRef? bone)
    {
        if (bone is null || Unity.IsNull(bone.Target))
            return null;
        var p = Unity.Call<Vector3>(bone.Target, "get_position");
        return float.IsFinite(p.X + p.Y + p.Z) ? new N.Vector3(p.X, p.Y, p.Z) : null;
    }

    void Release()
    {
        foreach (var bone in new[] { head, neck, hips, leftShoulder, rightShoulder, leftFoot, rightFoot, leftThigh, rightThigh })
            bone?.Dispose();
        head = neck = hips = leftShoulder = rightShoulder = leftFoot = rightFoot = leftThigh = rightThigh = null;
        Root = 0;
        Character = 0;
    }

    public void Dispose() => Release();
}
