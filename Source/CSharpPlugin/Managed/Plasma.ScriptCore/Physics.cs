namespace Plasma;

/// <summary>Kinds of physics shapes a query considers. Matches the engine's <c>plPhysicsShapeType</c>.</summary>
[Flags]
public enum PhysicsShapeTypes : uint
{
    None = 0,
    Static = 1 << 0,
    Dynamic = 1 << 1,
    Query = 1 << 2,
    Trigger = 1 << 3,
    Character = 1 << 4,
    Ragdoll = 1 << 5,
    Rope = 1 << 6,
    Cloth = 1 << 7,
    Debris = 1 << 8,
    All = uint.MaxValue,
}

/// <summary>What a physics query hits: a collision layer, kinds of shapes, and up to four objects to skip.</summary>
public readonly record struct QueryFilter
{
    public QueryFilter()
    {
    }

    /// <summary>Collides like an object on this layer, as set up in the project's collision matrix.</summary>
    public uint CollisionLayer { get; init; }

    public PhysicsShapeTypes ShapeTypes { get; init; } = PhysicsShapeTypes.All;

    /// <summary>Hits on these objects, or anything below them, are skipped. At most four.</summary>
    public IReadOnlyList<GameObject>? Ignore { get; init; }

    /// <summary>Whether a sweep that starts inside a shape ignores that shape.</summary>
    public bool IgnoreInitialOverlap { get; init; }

    /// <summary>The default filter with one object skipped, typically the caller itself.</summary>
    public static QueryFilter Ignoring(GameObject self) => new() { Ignore = [self] };
}

/// <summary>Where a physics cast hit.</summary>
/// <param name="Position">The hit point.</param>
/// <param name="Normal">The surface normal at the hit point.</param>
/// <param name="Distance">How far along the cast the hit is.</param>
/// <param name="Object">The object of the hit body (the actor).</param>
/// <param name="ShapeObject">The object of the hit shape, which can be a child of <paramref name="Object"/>.</param>
/// <param name="ShapeId">The physics engine's id of the hit shape.</param>
public readonly record struct RaycastHit(
    Vec3 Position,
    Vec3 Normal,
    float Distance,
    GameObject Object,
    GameObject ShapeObject,
    uint ShapeId);

/// <summary>Raycasts, sweeps and overlaps against the world's colliders. Needs a physics plugin (Jolt)
/// in the project; without one every query throws.</summary>
public readonly unsafe struct WorldPhysics
{
    /// <summary>Layers a query can collide as, as in the project's collision matrix.</summary>
    public const uint MaxCollisionLayers = 32;
    private readonly World _world;

    internal WorldPhysics(World world) => _world = world;

    /// <summary>The world's gravity.</summary>
    public Vec3 Gravity
    {
        get
        {
            Vec3 gravity;
            SceneApi.ThrowIfFailed(SceneApi.Require().GetGravity((float*)&gravity), "Reading gravity");
            return gravity;
        }
    }

    /// <summary>The collision layer the project names <paramref name="name"/>.</summary>
    public uint GetCollisionLayer(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(name, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                uint layer;
                SceneApi.ThrowIfFailed(
                    SceneApi.Require().GetCollisionLayer(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), &layer),
                    $"Finding collision layer '{name}'");
                return layer;
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }

    // ---------------------------------------------------------------- casts

    /// <summary>The closest hit along <paramref name="ray"/> within <paramref name="maxDistance"/>.</summary>
    public bool Raycast(Ray ray, float maxDistance, out RaycastHit hit, in QueryFilter filter = default) =>
        CastOne(SceneShape.Ray, ray, maxDistance, default, Quat.Identity, filter, out hit);

    /// <summary>The closest hit from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public bool Linecast(Vec3 from, Vec3 to, out RaycastHit hit, in QueryFilter filter = default)
    {
        Vec3 delta = to - from;
        float length = delta.Length;
        if (length <= float.Epsilon)
        {
            hit = default;
            return false;
        }

        return Raycast(new Ray(from, delta), length, out hit, filter);
    }

    /// <summary>Every hit along the ray, nearest first, as a new array.</summary>
    public RaycastHit[] RaycastAll(Ray ray, float maxDistance, in QueryFilter filter = default)
    {
        var results = new List<RaycastHit>();
        RaycastAll(ray, maxDistance, results, filter);
        return [.. results];
    }

    /// <summary>Adds every hit along the ray, nearest first, to <paramref name="results"/>; returns how many.</summary>
    public int RaycastAll(Ray ray, float maxDistance, List<RaycastHit> results, in QueryFilter filter = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        ScenePhysicsQuery query = BuildQuery(SceneShape.Ray, ray, maxDistance, default, Quat.Identity, filter);
        query.Flags |= SceneQueryFlags.AllHits;

        Span<SceneHit> stack = stackalloc SceneHit[16];
        uint total;
        fixed (SceneHit* data = stack)
            SceneApi.ThrowIfFailed(SceneApi.Require().PhysicsCast(&query, data, (uint)stack.Length, &total), "Raycasting");

        if (total <= (uint)stack.Length)
        {
            AddHits(stack[..(int)total], results);
            return (int)total;
        }

        var all = new SceneHit[total];
        fixed (SceneHit* data = all)
            SceneApi.ThrowIfFailed(SceneApi.Require().PhysicsCast(&query, data, (uint)all.Length, &total), "Raycasting");
        int count = (int)Math.Min(total, (uint)all.Length);
        AddHits(all.AsSpan(0, count), results);
        return count;
    }

    /// <summary>Moves a sphere along the ray and reports the first thing it touches.</summary>
    /// <remarks>Only the closest hit is known to the engine: when that belongs to an ignored object, there is no hit.</remarks>
    public bool SphereCast(Ray ray, float radius, float maxDistance, out RaycastHit hit, in QueryFilter filter = default) =>
        CastOne(SceneShape.Sphere, ray, maxDistance, new Vec4(radius, 0, 0, 0), Quat.Identity, filter, out hit);

    /// <summary>Moves a box (half extents, rotated) along the ray and reports the first thing it touches.</summary>
    public bool BoxCast(Ray ray, Vec3 halfExtents, Quat rotation, float maxDistance, out RaycastHit hit, in QueryFilter filter = default) =>
        CastOne(SceneShape.Box, ray, maxDistance, new Vec4(halfExtents.X, halfExtents.Y, halfExtents.Z, 0), rotation, filter, out hit);

    /// <summary>Moves a capsule along the ray. <paramref name="height"/> is the length of its cylinder part;
    /// the capsule's axis is the rotated Z axis.</summary>
    public bool CapsuleCast(Ray ray, float radius, float height, Quat rotation, float maxDistance, out RaycastHit hit, in QueryFilter filter = default) =>
        CastOne(SceneShape.Capsule, ray, maxDistance, new Vec4(radius, height, 0, 0), rotation, filter, out hit);

    // ---------------------------------------------------------------- overlaps

    /// <summary>Objects whose colliders overlap the sphere, one entry per body.</summary>
    public GameObject[] OverlapSphere(Vec3 center, float radius, in QueryFilter filter = default)
    {
        ScenePhysicsQuery query = BuildQuery(SceneShape.Sphere, new Ray(center, Vec3.AxisX), 0, new Vec4(radius, 0, 0, 0), Quat.Identity, filter);
        using HandleBuffer handles = SceneQueries.Collect(new OverlapQuery(query), stackalloc NativeObject[SceneQueries.StackHandles], "Physics overlap");
        return SceneQueries.ToObjects(handles.Items);
    }

    /// <summary>Adds objects whose colliders overlap the sphere to <paramref name="results"/>; returns how many.</summary>
    public int OverlapSphere(Vec3 center, float radius, List<GameObject> results, in QueryFilter filter = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        ScenePhysicsQuery query = BuildQuery(SceneShape.Sphere, new Ray(center, Vec3.AxisX), 0, new Vec4(radius, 0, 0, 0), Quat.Identity, filter);
        using HandleBuffer handles = SceneQueries.Collect(new OverlapQuery(query), stackalloc NativeObject[SceneQueries.StackHandles], "Physics overlap");
        SceneQueries.AddObjects(handles.Items, results);
        return handles.Items.Length;
    }

    /// <summary>Objects whose colliders overlap the box (half extents, rotated).</summary>
    public GameObject[] OverlapBox(Vec3 center, Vec3 halfExtents, Quat rotation, in QueryFilter filter = default)
    {
        ScenePhysicsQuery query = BuildQuery(SceneShape.Box, new Ray(center, Vec3.AxisX), 0, new Vec4(halfExtents.X, halfExtents.Y, halfExtents.Z, 0), rotation, filter);
        using HandleBuffer handles = SceneQueries.Collect(new OverlapQuery(query), stackalloc NativeObject[SceneQueries.StackHandles], "Physics overlap");
        return SceneQueries.ToObjects(handles.Items);
    }

    /// <summary>Objects whose colliders overlap the capsule; its axis is the rotated Z axis.</summary>
    public GameObject[] OverlapCapsule(Vec3 center, float radius, float height, Quat rotation, in QueryFilter filter = default)
    {
        ScenePhysicsQuery query = BuildQuery(SceneShape.Capsule, new Ray(center, Vec3.AxisX), 0, new Vec4(radius, height, 0, 0), rotation, filter);
        using HandleBuffer handles = SceneQueries.Collect(new OverlapQuery(query), stackalloc NativeObject[SceneQueries.StackHandles], "Physics overlap");
        return SceneQueries.ToObjects(handles.Items);
    }

    // ---------------------------------------------------------------- helpers

    private bool CastOne(SceneShape shape, Ray ray, float maxDistance, Vec4 shapeParams, Quat rotation, in QueryFilter filter, out RaycastHit hit)
    {
        ScenePhysicsQuery query = BuildQuery(shape, ray, maxDistance, shapeParams, rotation, filter);
        SceneHit native;
        uint total;
        SceneApi.ThrowIfFailed(SceneApi.Require().PhysicsCast(&query, &native, 1, &total), shape == SceneShape.Ray ? "Raycasting" : "Sweeping");
        hit = total > 0 ? ToHit(native) : default;
        return total > 0;
    }

    private static ScenePhysicsQuery BuildQuery(SceneShape shape, Ray ray, float distance, Vec4 shapeParams, Quat rotation, in QueryFilter filter)
    {
        if (filter.CollisionLayer >= MaxCollisionLayers)
            throw new ArgumentOutOfRangeException(nameof(filter), filter.CollisionLayer, $"Collision layers are 0 to {MaxCollisionLayers - 1}.");

        // default(QueryFilter) skips the constructor: no shape types would mean nothing is hit.
        PhysicsShapeTypes shapeTypes = filter.ShapeTypes == PhysicsShapeTypes.None ? PhysicsShapeTypes.All : filter.ShapeTypes;
        var query = new ScenePhysicsQuery
        {
            Start = ray.Origin,
            Direction = ray.Direction,
            Distance = distance,
            Shape = shape,
            ShapeParams = shapeParams,
            Rotation = rotation,
            CollisionLayer = filter.CollisionLayer,
            ShapeTypes = (uint)shapeTypes,
            Flags = filter.IgnoreInitialOverlap ? SceneQueryFlags.IgnoreInitialOverlap : SceneQueryFlags.None,
        };

        if (filter.Ignore is { Count: > 0 } ignore)
        {
            if (ignore.Count > ScenePhysicsQuery.MaxIgnored)
                throw new ArgumentException($"A query can skip at most {ScenePhysicsQuery.MaxIgnored} objects.", nameof(filter));

            query.IgnoreCount = (uint)ignore.Count;
            query.Ignore0 = ignore[0].Native;
            if (ignore.Count > 1) query.Ignore1 = ignore[1].Native;
            if (ignore.Count > 2) query.Ignore2 = ignore[2].Native;
            if (ignore.Count > 3) query.Ignore3 = ignore[3].Native;
        }

        return query;
    }

    private static RaycastHit ToHit(in SceneHit hit) =>
        new(hit.Position, hit.Normal, hit.Distance, new GameObject(hit.Object), new GameObject(hit.ShapeObject), hit.ShapeId);

    private static void AddHits(ReadOnlySpan<SceneHit> hits, List<RaycastHit> results)
    {
        foreach (ref readonly SceneHit hit in hits)
            results.Add(ToHit(hit));
    }

    public override string ToString() => $"Physics of {_world}";
}

internal readonly unsafe struct OverlapQuery(ScenePhysicsQuery query) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal)
    {
        ScenePhysicsQuery copy = query;
        return api.PhysicsOverlap(&copy, pOut, capacity, pTotal);
    }
}
