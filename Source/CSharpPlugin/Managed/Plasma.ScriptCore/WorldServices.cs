namespace Plasma;

/// <summary>A set of spatial categories (render data, collision, and so on) as the engine registers them.</summary>
public readonly record struct SpatialCategory(uint Bitmask)
{
    /// <summary>Every category.</summary>
    public static SpatialCategory All => new(uint.MaxValue);

    /// <summary>The category the engine registered under <paramref name="name"/>, e.g. <c>RenderStatic</c>.</summary>
    /// <exception cref="PlasmaException">No category has that name.</exception>
    public static unsafe SpatialCategory Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(name, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                uint bitmask;
                SceneApi.ThrowIfFailed(
                    SceneApi.Require().ResolveSpatialCategory(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), &bitmask),
                    $"Finding spatial category '{name}'");
                return new SpatialCategory(bitmask);
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }

    public static SpatialCategory operator |(SpatialCategory a, SpatialCategory b) => new(a.Bitmask | b.Bitmask);
}

internal readonly unsafe struct SpatialQuery(SceneShape shape, Vec3 center, Vec3 extents, uint categories) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal)
    {
        Vec3 c = center, e = extents;
        return api.QuerySpatial(shape, (float*)&c, (float*)&e, categories, pOut, capacity, pTotal);
    }
}

/// <summary>Finds objects by their bounds in the world's spatial system. Cheaper than physics, but
/// only as precise as bounding boxes.</summary>
public readonly struct WorldQuery
{
    private readonly World _world;

    internal WorldQuery(World world) => _world = world;

    /// <summary>Objects whose bounds touch the sphere.</summary>
    public GameObject[] ObjectsInSphere(Vec3 center, float radius, SpatialCategory? categories = null)
    {
        using HandleBuffer handles = Run(SceneShape.Sphere, center, new Vec3(radius, 0, 0), categories, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.ToObjects(handles.Items);
    }

    /// <summary>Adds objects whose bounds touch the sphere to <paramref name="results"/>; returns how many.</summary>
    public int ObjectsInSphere(Vec3 center, float radius, List<GameObject> results, SpatialCategory? categories = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = Run(SceneShape.Sphere, center, new Vec3(radius, 0, 0), categories, stackalloc NativeObject[SceneQueries.StackHandles]);
        SceneQueries.AddObjects(handles.Items, results);
        return handles.Items.Length;
    }

    /// <summary>Objects whose bounds touch the box.</summary>
    public GameObject[] ObjectsInBox(BoundingBox box, SpatialCategory? categories = null)
    {
        using HandleBuffer handles = Run(SceneShape.Box, box.Center, box.HalfExtents, categories, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.ToObjects(handles.Items);
    }

    /// <summary>Adds objects whose bounds touch the box to <paramref name="results"/>; returns how many.</summary>
    public int ObjectsInBox(BoundingBox box, List<GameObject> results, SpatialCategory? categories = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = Run(SceneShape.Box, box.Center, box.HalfExtents, categories, stackalloc NativeObject[SceneQueries.StackHandles]);
        SceneQueries.AddObjects(handles.Items, results);
        return handles.Items.Length;
    }

    private static HandleBuffer Run(SceneShape shape, Vec3 center, Vec3 extents, SpatialCategory? categories, Span<NativeObject> stack) =>
        SceneQueries.Collect(new SpatialQuery(shape, center, extents, (categories ?? SpatialCategory.All).Bitmask), stack, "Querying the spatial system");

    public override string ToString() => $"Query of {_world}";
}

/// <summary>The world's random number generator. Every script in a world shares it, so seeding it makes a
/// whole run repeatable.</summary>
public readonly unsafe struct WorldRandom
{
    private readonly World _world;

    internal WorldRandom(World world) => _world = world;

    /// <summary>A number in [<paramref name="min"/>, <paramref name="max"/>).</summary>
    public unsafe double Double(double min = 0.0, double max = 1.0)
    {
        double value;
        SceneApi.ThrowIfFailed(SceneApi.Require().RandomDouble(min, max, &value), "Drawing a random number");
        return value;
    }

    /// <summary>A number in [<paramref name="min"/>, <paramref name="max"/>).</summary>
    public float Float(float min = 0f, float max = 1f) => (float)Double(min, max);

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
    public unsafe int Int(int min, int max)
    {
        int value;
        SceneApi.ThrowIfFailed(SceneApi.Require().RandomInt(min, max, &value), "Drawing a random number");
        return value;
    }

    /// <summary>True with probability <paramref name="probability"/> (0..1).</summary>
    public bool Chance(float probability) => Double() < probability;

    /// <summary>A direction of length 1, evenly spread over the sphere.</summary>
    public Vec3 UnitVector()
    {
        float z = Float(-1f, 1f);
        float angle = Float(0f, MathF.Tau);
        float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
        return new Vec3(r * MathF.Cos(angle), r * MathF.Sin(angle), z);
    }

    /// <summary>A point inside a sphere of <paramref name="radius"/>, evenly spread through its volume.</summary>
    public Vec3 PointInSphere(float radius = 1f) => UnitVector() * (radius * MathF.Cbrt(Float()));

    /// <summary>Restarts the sequence. The same seed gives the same numbers.</summary>
    public void Seed(ulong seed) =>
        SceneApi.ThrowIfFailed(SceneApi.Require().RandomSeed(seed), "Seeding the random number generator");

    public override string ToString() => $"Random of {_world}";
}

/// <summary>The world's clock. Game time stops while it is paused and runs at <see cref="Speed"/>.</summary>
public readonly unsafe struct WorldClock
{
    private readonly World _world;

    internal WorldClock(World world) => _world = world;

    /// <summary>How fast game time runs: 1 is normal, 0.5 slow motion. Change it with <see cref="SetSpeed"/>.</summary>
    public unsafe double Speed
    {
        get
        {
            double speed;
            Read(&speed, null, null, null);
            return speed;
        }
    }

    /// <summary>Whether game time is stopped. Change it with <see cref="SetPaused"/>.</summary>
    public unsafe bool Paused
    {
        get
        {
            uint paused;
            Read(null, &paused, null, null);
            return paused != 0;
        }
    }

    /// <summary>Sets how fast game time runs: 1 is normal, 0.5 slow motion, 0 stops it.</summary>
    public void SetSpeed(double speed) =>
        SceneApi.ThrowIfFailed(SceneApi.Require().SetClockSpeed(speed), "Setting the clock speed");

    /// <summary>Stops or restarts game time.</summary>
    public void SetPaused(bool paused) =>
        SceneApi.ThrowIfFailed(SceneApi.Require().SetClockPaused(paused ? 1u : 0u), "Pausing the clock");

    /// <summary>Game time since the world started.</summary>
    public unsafe Time Time
    {
        get
        {
            double seconds;
            Read(null, null, &seconds, null);
            return Time.FromSeconds(seconds);
        }
    }

    /// <summary>Game time that passed in this frame, after speed and pause.</summary>
    public unsafe Time DeltaTime
    {
        get
        {
            double seconds;
            Read(null, null, null, &seconds);
            return Time.FromSeconds(seconds);
        }
    }

    private static unsafe void Read(double* speed, uint* paused, double* accumulated, double* delta) =>
        SceneApi.ThrowIfFailed(SceneApi.Require().GetClock(speed, paused, accumulated, delta), "Reading the world clock");

    public override string ToString() => $"Clock of {_world}";
}
