using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using N = System.Numerics;

namespace RiderPov;

/// <summary>Physics.Raycast against the map, skipping anything that belongs to the rider.</summary>
internal sealed unsafe class UnityWorld : IWorld
{
    readonly Il2CppMethod ray, distance, point, normal, collider;
    readonly Dictionary<nint, (int Id, bool Terrain, bool Rider)> colliders = new();
    readonly Dictionary<int, string> names = new();

    /// <summary>A collider's name and its parents, for the log.</summary>
    public string NameOf(int id) => names.TryGetValue(id, out var name) ? name : $"#{id}";
    float cacheAge;
    public int Mask = -5;
    /// <summary>The rider's character transform: any collider under it is the rider's own body, skis or poles.</summary>
    public nint Rider;
    public int SelfHits { get; private set; }

    public UnityWorld()
    {
        var physics = Il2Cpp.RequireClass("UnityEngine.PhysicsModule.dll", "UnityEngine.Physics");
        var hit = Il2Cpp.RequireClass("UnityEngine.PhysicsModule.dll", "UnityEngine.RaycastHit");
        ray = physics.Method("Raycast", "UnityEngine.Vector3", "UnityEngine.Vector3", "UnityEngine.RaycastHit&", "System.Single", "System.Int32", "UnityEngine.QueryTriggerInteraction");
        distance = hit.Method("get_distance", 0);
        point = hit.Method("get_point", 0);
        normal = hit.Method("get_normal", 0);
        collider = hit.Method("get_collider", 0);
        if (ray.IsNull || distance.IsNull || point.IsNull || normal.IsNull || collider.IsNull || hit.ValueSize is <= 0 or > 512)
            throw new InvalidOperationException("Unsupported Physics.Raycast / RaycastHit layout");
    }

    /// <summary>Forgets cached colliders now and then: streamed map pieces come and go.</summary>
    public void Tick(float seconds)
    {
        if ((cacheAge += seconds) < 10)
            return;
        cacheAge = 0;
        colliders.Clear();
    }

    public void Forget() => colliders.Clear();

    public WorldHit? Cast(N.Vector3 origin, N.Vector3 direction, float length)
    {
        // A cast that starts inside the rider (feet, skis) would stop there: step past it and go on.
        var from = origin;
        var remaining = length;
        for (var attempt = 0; attempt < 3 && remaining > 0; attempt++)
        {
            if (Raw(from, direction, remaining) is not { } hit)
                return null;
            if (!hit.Rider)
                return new WorldHit(length - remaining + hit.Distance, hit.Point, hit.Normal, hit.Id, hit.Terrain);
            var skip = hit.Distance + 0.05f;
            from += direction * skip;
            remaining -= skip;
        }
        return null;
    }

    (float Distance, N.Vector3 Point, N.Vector3 Normal, int Id, bool Terrain, bool Rider)? Raw(N.Vector3 origin, N.Vector3 direction, float length)
    {
        var from = new Vector3(origin.X, origin.Y, origin.Z);
        var towards = new Vector3(direction.X, direction.Y, direction.Z);
        var buffer = stackalloc byte[512];
        new Span<byte>(buffer, 512).Clear();
        var mask = Mask;
        var ignoreTriggers = 1;
        var result = ray.Invoke(0, (nint)(&from), (nint)(&towards), (nint)buffer, (nint)(&length), (nint)(&mask), (nint)(&ignoreTriggers));
        if (result == 0 || !Il2Cpp.Unbox<bool>(result))
            return null;
        var hitDistance = distance.Invoke<float>((nint)buffer);
        var hitPoint = point.Invoke<Vector3>((nint)buffer);
        var hitNormal = normal.Invoke<Vector3>((nint)buffer);
        if (!float.IsFinite(hitDistance) || !float.IsFinite(hitPoint.X + hitPoint.Y + hitPoint.Z))
            return null;
        var (id, terrain, rider) = Describe(collider.Invoke((nint)buffer));
        return (hitDistance, new(hitPoint.X, hitPoint.Y, hitPoint.Z), new(hitNormal.X, hitNormal.Y, hitNormal.Z), id, terrain, rider);
    }

    (int Id, bool Terrain, bool Rider) Describe(nint hitCollider)
    {
        if (hitCollider == 0 || Unity.IsNull(hitCollider))
            return (0, true, false);
        if (colliders.TryGetValue(hitCollider, out var known))
            return known;
        var terrain = Il2Cpp.ClassOf(hitCollider).Name == "TerrainCollider";
        var rider = false;
        if (Rider != 0 && !Unity.IsNull(Rider))
        {
            var transform = Unity.Transform(hitCollider);
            rider = Unity.Call<byte>(transform, "IsChildOf", Rider) != 0;
        }
        if (rider)
            SelfHits++;
        var description = (Unity.Call<int>(hitCollider, "GetInstanceID"), terrain, rider);
        if (!names.ContainsKey(description.Item1) && names.Count < 4096)
        {
            var path = new List<string>();
            var node = Unity.Transform(hitCollider);
            for (var depth = 0; depth < 4 && node != 0 && !Unity.IsNull(node); depth++)
            {
                path.Add(Unity.Name(node));
                node = Unity.Call(node, "get_parent");
            }
            names[description.Item1] = $"'{string.Join(" < ", path)}' ({Il2Cpp.ClassOf(hitCollider).Name})";
        }
        colliders[hitCollider] = description;
        return description;
    }
}
