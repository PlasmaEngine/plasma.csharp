using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Plasma.ManagedTests;

/// <summary>
/// The public scene API against a fake "Plasma.Scene" table: what it passes to native code and how it reads
/// the answers back. The native side of the same calls is covered by the headless runtime tests.
/// </summary>
public sealed unsafe class SceneApiContractTests : IDisposable
{
    private static int s_childCount;
    private static string? s_lastName;
    private static ScenePhysicsQuery s_lastQuery;
    private static int s_lastRandomMin;
    private static int s_lastRandomMax;
    private static readonly List<string> s_profileCalls = [];
    private static bool s_recordProfileCalls = true;

    public SceneApiContractTests()
    {
        s_childCount = 0;
        s_lastName = null;
        s_lastQuery = default;
        s_profileCalls.Clear();
        s_spawnCalls = 0;
        s_recordProfileCalls = true;
        s_takeRootCalls = 0;

        SceneApi api = default;
        api.Size = (uint)sizeof(SceneApi);
        api.Version = 1;
        api.GetChildren = &FakeGetChildren;
        api.FindObjectsByName = &FakeFindObjectsByName;
        api.PhysicsCast = &FakePhysicsCast;
        api.RandomInt = &FakeRandomInt;
        api.InternProfileName = &FakeInternProfileName;
        api.BeginProfileScope = &FakeBeginProfileScope;
        api.EndProfileScope = &FakeEndProfileScope;
        api.InstantiatePrefab = &FakeInstantiatePrefab;
        api.TakeInstantiatedRoots = &FakeTakeInstantiatedRoots;
        SceneApi.SetOverrideForTests(api);
        Profile.Reset();
    }

    public void Dispose()
    {
        SceneApi.SetOverrideForTests(null);
        Profile.Reset();
    }

    private static NativeObject Object(ulong id) => new(id, 1, NativeObjectKind.GameObject);

    [Fact]
    public void ChildrenBeyondTheStackBufferAreAllReturned()
    {
        s_childCount = SceneQueries.StackHandles * 2 + 3;
        GameObject parent = new(Object(1000));

        GameObject[] children = parent.GetChildren();

        Assert.Equal(s_childCount, children.Length);
        Assert.Equal(Enumerable.Range(1, s_childCount).Select(static index => (ulong)index), children.Select(static child => child.Native.Id));

        var list = new List<GameObject>();
        Assert.Equal(s_childCount, parent.GetChildren(list));
        Assert.Equal(s_childCount, list.Count);
    }

    [Fact]
    public void NamesReachNativeCodeAsUtf8()
    {
        var world = new World(default);

        GameObject[] found = world.FindObjectsByName("Crâte");

        Assert.Equal("Crâte", s_lastName);
        Assert.Single(found);
        Assert.Equal(77UL, found[0].Native.Id);
        Assert.Empty(world.FindObjectsByName("Missing"));
    }

    [Fact]
    public void RaycastSendsANormalizedRayAndReadsTheHit()
    {
        var world = new World(default);
        GameObject self = new(Object(5));

        bool didHit = world.Physics.Raycast(
            new Ray(Vec3.Zero, new Vec3(0, 0, -3)),
            50f,
            out RaycastHit hit,
            QueryFilter.Ignoring(self));

        Assert.True(didHit);
        Assert.Equal(SceneShape.Ray, s_lastQuery.Shape);
        Assert.Equal(new Vec3(0, 0, -1), s_lastQuery.Direction);
        Assert.Equal(50f, s_lastQuery.Distance);
        Assert.Equal(1u, s_lastQuery.IgnoreCount);
        Assert.Equal(5UL, s_lastQuery.Ignore0.Id);
        Assert.Equal(new Vec3(0, 0, -7), hit.Position);
        Assert.Equal(7f, hit.Distance);
        Assert.Equal(42UL, hit.Object.Native.Id);
    }

    [Fact]
    public void RandomIntegersIncludeBothEnds()
    {
        var world = new World(default);

        Assert.Equal(6, world.Random.Int(1, 6));
        Assert.Equal(1, s_lastRandomMin);
        Assert.Equal(6, s_lastRandomMax);
    }

    [Fact]
    public void ProfileScopesInternTheirNameOnceAndCloseAtTheirDepth()
    {
        using (Profile.Scope("Pathfinding"))
        {
        }
        using (Profile.Scope("Pathfinding"))
        {
        }

        Assert.Equal(["intern Pathfinding", "begin 7", "end 0", "begin 7", "end 0"], s_profileCalls);
    }

    [Fact]
    public void DisposingACopyOfAProfileScopeClosesItOnce()
    {
        ProfileScope scope = Profile.Scope("Pathfinding");
        ProfileScope copy = scope;

        copy.Dispose();
        scope.Dispose();
        default(ProfileScope).Dispose();

        Assert.Equal(["intern Pathfinding", "begin 7", "end 0"], s_profileCalls);
    }

    [Fact]
    public void WarmProfileScopesAllocateNothing()
    {
        using (Profile.Scope("Pathfinding"))
        {
        }

        // The fake table's call log allocates, so it is switched off while measuring.
        s_recordProfileCalls = false;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; ++index)
        {
            using (Profile.Scope("Pathfinding"))
            {
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        s_recordProfileCalls = true;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void PrefabsWithManyRootsAreSpawnedOnce()
    {
        var prefab = new PrefabAsset("Prefabs/Crowd.plPrefab");

        GameObject[] roots = prefab.Instantiate(Transform.Identity);

        Assert.Equal(1, s_spawnCalls);
        Assert.Equal(1, s_takeRootCalls);
        Assert.Equal(PrefabRootCount, roots.Length);
        Assert.Equal(Enumerable.Range(1, PrefabRootCount).Select(static index => (ulong)index + 500), roots.Select(static root => root.Native.Id));
    }

    [Fact]
    public void CollisionLayersOutsideTheFilterAreRejected()
    {
        var world = new World(default);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            world.Physics.Raycast(new Ray(Vec3.Zero, Vec3.AxisX), 10f, out _, new QueryFilter { CollisionLayer = WorldPhysics.MaxCollisionLayers }));
        Assert.Equal(default, s_lastQuery);
    }

    [Fact]
    public void ObjectDescDefaultsMatchNew()
    {
        ObjectDesc zeroed = default;
        var constructed = new ObjectDesc();

        Assert.Equal(constructed, zeroed);
        Assert.Equal(Quat.Identity, zeroed.LocalRotation);
        Assert.Equal(Vec3.One, zeroed.LocalScale);
        Assert.True(zeroed.Dynamic);
        Assert.True(zeroed.Active);
        Assert.False(new ObjectDesc { Active = false }.Active);
    }

    [Fact]
    public void VariantsConvertToNarrowIntegers()
    {
        Variant small = 120;
        Variant large = 70000;

        Assert.Equal((short)120, small.As<short>());
        Assert.Equal((sbyte)120, small.As<sbyte>());
        Assert.Equal((ushort)120, small.As<ushort>());
        Assert.Equal((byte)120, small.As<byte>());
        Assert.Throws<OverflowException>(() => large.As<short>());
    }

    private const int PrefabRootCount = SceneQueries.StackHandles + 4;
    private static int s_spawnCalls;
    private static int s_takeRootCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeInstantiatePrefab(Utf8Span path, Transform* transform, NativeObject parent, NativeObject* output, uint capacity, uint* total)
    {
        ++s_spawnCalls;
        *total = PrefabRootCount;
        for (uint index = 0; index < Math.Min(capacity, (uint)PrefabRootCount); ++index)
            output[index] = Object(index + 501);
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeTakeInstantiatedRoots(NativeObject* output, uint capacity, uint* total)
    {
        ++s_takeRootCalls;
        *total = PrefabRootCount;
        for (uint index = 0; index < Math.Min(capacity, (uint)PrefabRootCount); ++index)
            output[index] = Object(index + 501);
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeGetChildren(NativeObject parent, NativeObject* output, uint capacity, uint* total)
    {
        *total = (uint)s_childCount;
        for (uint index = 0; index < Math.Min(capacity, (uint)s_childCount); ++index)
            output[index] = Object(index + 1);
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeFindObjectsByName(Utf8Span name, NativeObject* output, uint capacity, uint* total)
    {
        s_lastName = Encoding.UTF8.GetString(name.Data, (int)name.Length);
        *total = s_lastName == "Crâte" ? 1u : 0u;
        if (*total == 1 && capacity > 0)
            output[0] = Object(77);
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakePhysicsCast(ScenePhysicsQuery* query, SceneHit* hits, uint capacity, uint* total)
    {
        s_lastQuery = *query;
        *total = 1;
        if (capacity > 0)
        {
            hits[0] = new SceneHit
            {
                Position = new Vec3(0, 0, -7),
                Normal = Vec3.AxisZ,
                Distance = 7f,
                Object = Object(42),
                ShapeObject = Object(43),
            };
        }
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeRandomInt(int min, int max, int* value)
    {
        s_lastRandomMin = min;
        s_lastRandomMax = max;
        *value = max;
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeInternProfileName(Utf8Span name, ulong* id)
    {
        s_profileCalls.Add("intern " + Encoding.UTF8.GetString(name.Data, (int)name.Length));
        *id = 7;
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeBeginProfileScope(ulong id, uint* depth)
    {
        if (s_recordProfileCalls)
            s_profileCalls.Add("begin " + id);
        *depth = 0;
        return NativeCallStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NativeCallStatus FakeEndProfileScope(uint depth)
    {
        if (s_recordProfileCalls)
            s_profileCalls.Add("end " + depth);
        return NativeCallStatus.Success;
    }
}
