using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Plasma;

/// <summary>Matches <c>plCSharpSceneShape</c>.</summary>
internal enum SceneShape : uint
{
    Ray = 0,
    Sphere = 1,
    Box = 2,
    Capsule = 3,
}

/// <summary>Matches <c>plCSharpSceneQueryFlags</c>.</summary>
[Flags]
internal enum SceneQueryFlags : uint
{
    None = 0,
    AllHits = 1,
    IgnoreInitialOverlap = 2,
}

/// <summary>Matches <c>plCSharpSceneObjectDesc</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct SceneObjectDesc
{
    public Utf8Span Name;
    public Utf8Span GlobalKey;
    public Utf8Span Tags;
    public NativeObject Parent;
    public Vec3 LocalPosition;
    public Quat LocalRotation;
    public Vec3 LocalScale;
    public uint Dynamic;
    public uint Active;
}

/// <summary>Matches <c>plCSharpScenePhysicsQuery</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct ScenePhysicsQuery
{
    public const int MaxIgnored = 4;

    public Vec3 Start;
    public Vec3 Direction;
    public float Distance;
    public SceneShape Shape;
    public Vec4 ShapeParams;
    public Quat Rotation;
    public uint CollisionLayer;
    public uint ShapeTypes;
    public uint IgnoreCount;
    public SceneQueryFlags Flags;
    public NativeObject Ignore0;
    public NativeObject Ignore1;
    public NativeObject Ignore2;
    public NativeObject Ignore3;
}

/// <summary>Matches <c>plCSharpSceneHit</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct SceneHit
{
    public Vec3 Position;
    public Vec3 Normal;
    public float Distance;
    public uint ShapeId;
    public NativeObject Object;
    public NativeObject ShapeObject;
}

/// <summary>Matches <c>plCSharpSceneCameraInfo</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal struct SceneCameraInfo
{
    public Vec3 Position;
    public Vec3 Forward;
    public Vec3 Up;
    public Vec3 Right;
    public float FovY;
    public float NearPlane;
    public float FarPlane;
    public Vec4 Viewport;
    public uint Orthographic;
}

/// <summary>
/// The native "Plasma.Scene" extension table: hierarchy, components, queries, physics, typed messages,
/// assets, camera, random, clock and profiling. Infrastructure for the public scene API, not an authoring API.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct SceneApi
{
    private const uint RequiredVersion = 1;

    public uint Size;
    public uint Version;

    public delegate* unmanaged[Cdecl]<NativeObject, NativeObject*, uint, uint*, NativeCallStatus> GetChildren;
    public delegate* unmanaged[Cdecl]<NativeObject, NativeObject*, NativeCallStatus> GetRoot;
    public delegate* unmanaged[Cdecl]<NativeObject, NativeObject, uint*, NativeCallStatus> IsDescendantOf;

    public delegate* unmanaged[Cdecl]<Utf8Span, ulong*, NativeCallStatus> ResolveType;
    public delegate* unmanaged[Cdecl]<NativeObject, ulong, uint, uint, NativeObject*, uint, uint*, NativeCallStatus> GetComponents;
    public delegate* unmanaged[Cdecl]<ulong, uint, NativeObject*, uint, uint*, NativeCallStatus> GetWorldComponents;
    public delegate* unmanaged[Cdecl]<NativeObject, uint*, NativeCallStatus> GetComponentActiveFlag;
    public delegate* unmanaged[Cdecl]<NativeObject, uint, NativeCallStatus> SetComponentActiveFlag;
    public delegate* unmanaged[Cdecl]<NativeObject, NativeCallStatus> DeleteComponent;

    public delegate* unmanaged[Cdecl]<SceneObjectDesc*, NativeObject*, NativeCallStatus> CreateObject;
    public delegate* unmanaged[Cdecl]<NativeObject, uint, double, NativeCallStatus> DeleteObject;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeObject*, uint, uint*, NativeCallStatus> FindObjectsByName;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeObject*, uint, uint*, NativeCallStatus> FindObjectsWithTag;

    public delegate* unmanaged[Cdecl]<Utf8Span, uint*, NativeCallStatus> ResolveSpatialCategory;
    public delegate* unmanaged[Cdecl]<SceneShape, float*, float*, uint, NativeObject*, uint, uint*, NativeCallStatus> QuerySpatial;

    public delegate* unmanaged[Cdecl]<Utf8Span, uint*, NativeCallStatus> GetCollisionLayer;
    public delegate* unmanaged[Cdecl]<float*, NativeCallStatus> GetGravity;
    public delegate* unmanaged[Cdecl]<ScenePhysicsQuery*, SceneHit*, uint, uint*, NativeCallStatus> PhysicsCast;
    public delegate* unmanaged[Cdecl]<ScenePhysicsQuery*, NativeObject*, uint, uint*, NativeCallStatus> PhysicsOverlap;

    public delegate* unmanaged[Cdecl]<NativeObject, NativeObject, Utf8Span, ulong*, NativeValue*, uint, uint, double, uint, NativeCallStatus> SendTypedMessage;

    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, uint*, NativeCallStatus> PreloadAsset;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, uint*, NativeCallStatus> GetAssetState;
    public delegate* unmanaged[Cdecl]<Utf8Span, Transform*, NativeObject, NativeObject*, uint, uint*, NativeCallStatus> InstantiatePrefab;
    public delegate* unmanaged[Cdecl]<NativeObject*, uint, uint*, NativeCallStatus> TakeInstantiatedRoots;
    public delegate* unmanaged[Cdecl]<NativeObject, uint, Utf8Span, NativeCallStatus> SetMeshMaterial;

    public delegate* unmanaged[Cdecl]<SceneCameraInfo*, NativeCallStatus> GetMainCamera;
    public delegate* unmanaged[Cdecl]<float, float, float*, float*, NativeCallStatus> ScreenToRay;
    public delegate* unmanaged[Cdecl]<float*, float*, NativeCallStatus> WorldToScreen;

    public delegate* unmanaged[Cdecl]<double, double, double*, NativeCallStatus> RandomDouble;
    public delegate* unmanaged[Cdecl]<int, int, int*, NativeCallStatus> RandomInt;
    public delegate* unmanaged[Cdecl]<ulong, NativeCallStatus> RandomSeed;
    public delegate* unmanaged[Cdecl]<double*, uint*, double*, double*, NativeCallStatus> GetClock;
    public delegate* unmanaged[Cdecl]<double, NativeCallStatus> SetClockSpeed;
    public delegate* unmanaged[Cdecl]<uint, NativeCallStatus> SetClockPaused;

    public delegate* unmanaged[Cdecl]<Utf8Span, ulong*, NativeCallStatus> InternProfileName;
    public delegate* unmanaged[Cdecl]<ulong, uint*, NativeCallStatus> BeginProfileScope;
    public delegate* unmanaged[Cdecl]<uint, NativeCallStatus> EndProfileScope;

    private static SceneApi s_api;
    private static volatile bool s_resolved;
    private static readonly object s_lock = new();

    /// <summary>A table a test installs in place of the native one. Never set in the engine.</summary>
    private static SceneApi? s_override;

    /// <summary>Returns the resolved table, or throws when the host does not provide one.</summary>
    internal static ref readonly SceneApi Require()
    {
        if (!s_resolved)
            Resolve();

        if (s_api.GetChildren is null)
        {
            throw new PlasmaException(
                "The scene API is not available in this host. It requires the plCSharpPlugin runtime, " +
                "which the editor and the player both load, and a script call in progress.",
                (int)NativeCallStatus.Unsupported);
        }

        return ref s_api;
    }

    /// <summary>Whether the host provides the table. An older host has only the JSON message path.</summary>
    internal static bool IsAvailable
    {
        get
        {
            if (!s_resolved)
                Resolve();

            return s_api.GetChildren is not null;
        }
    }

    private static void Resolve()
    {
        lock (s_lock)
        {
            if (s_resolved)
                return;

            // Outside the engine (plain unit tests) there is nothing to ask; try again once the host configures the bridge.
            if (s_override is null && !NativeBridge.IsConfigured)
                return;

            if (s_override is { } fake)
            {
                s_api = fake;
            }
            else
            {
                s_api = NativeBridge.QueryExtension<SceneApi>("Plasma.Scene", RequiredVersion) is { } api &&
                        api.Size >= (uint)sizeof(SceneApi) && api.Version >= RequiredVersion
                    ? api
                    : default;
            }

            s_resolved = true;
        }
    }

    /// <summary>Drops the cached table when the host is reconfigured.</summary>
    internal static void Reset()
    {
        lock (s_lock)
        {
            s_resolved = false;
            s_api = default;
        }
    }

    /// <summary>Installs a fake table for tests; null restores the native one.</summary>
    internal static void SetOverrideForTests(SceneApi? api)
    {
        lock (s_lock)
        {
            s_override = api;
            s_resolved = false;
            s_api = default;
        }
    }

    internal static void ThrowIfFailed(NativeCallStatus status, string operation)
    {
        if (status != NativeCallStatus.Success)
            throw new PlasmaException($"{operation} failed with status {status}.", (int)status);
    }

    /// <summary>As <see cref="ThrowIfFailed(NativeCallStatus, string)"/>, naming <paramref name="subject"/>. The message is
    /// only built on failure, so per-frame callers allocate nothing.</summary>
    internal static void ThrowIfFailed(NativeCallStatus status, string operation, string? subject)
    {
        if (status != NativeCallStatus.Success)
            throw new PlasmaException($"{operation} '{subject}' failed with status {status}.", (int)status);
    }
}

/// <summary>UTF-8 encoding of short strings for the scene table, on the stack when they fit.</summary>
internal struct Utf8Scratch
{
    private const int StackLimit = 256;
    private byte[]? _rented;

    /// <summary>Encodes <paramref name="text"/> into <paramref name="stackBuffer"/> or a rented array.</summary>
    public static Span<byte> Encode(string? text, Span<byte> stackBuffer, ref Utf8Scratch scratch)
    {
        if (string.IsNullOrEmpty(text))
            return Span<byte>.Empty;

        int max = Encoding.UTF8.GetMaxByteCount(text.Length);
        Span<byte> target = stackBuffer;
        if (max > stackBuffer.Length)
        {
            scratch._rented = System.Buffers.ArrayPool<byte>.Shared.Rent(max);
            target = scratch._rented;
        }

        int written = Encoding.UTF8.GetBytes(text, target);
        return target[..written];
    }

    public static int StackSize => StackLimit;

    public void Dispose()
    {
        if (_rented is not null)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }
    }
}

internal static unsafe class Utf8SpanExtensions
{
    /// <summary>A span over pinned bytes. The caller keeps them pinned for the native call.</summary>
    public static Utf8Span ToUtf8Span(byte* data, int length) => new()
    {
        Data = length > 0 ? data : null,
        Length = (uint)length,
    };
}
