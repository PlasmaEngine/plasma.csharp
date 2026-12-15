using System.Buffers;

namespace Plasma;

/// <summary>One native call that fills a caller-owned handle buffer and reports the total.</summary>
internal unsafe interface IHandleQuery
{
    NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal);
}

/// <summary>Handles returned by a native query: stack memory when they fit, a pooled array otherwise.</summary>
internal ref struct HandleBuffer
{
    private NativeObject[]? _rented;

    public HandleBuffer(Span<NativeObject> items, NativeObject[]? rented)
    {
        Items = items;
        _rented = rented;
    }

    public Span<NativeObject> Items { get; }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<NativeObject>.Shared.Return(_rented);
            _rented = null;
        }
    }
}

internal static unsafe class SceneQueries
{
    /// <summary>Handles that fit without a pooled array. Most queries return fewer.</summary>
    public const int StackHandles = 16;

    /// <summary>Runs <paramref name="query"/> into <paramref name="stack"/>, and once more into a pooled array
    /// when the answer does not fit.</summary>
    public static HandleBuffer Collect<TQuery>(scoped in TQuery query, Span<NativeObject> stack, string operation, string? subject = null)
        where TQuery : struct, IHandleQuery
    {
        ref readonly SceneApi api = ref SceneApi.Require();

        uint total = 0;
        NativeCallStatus status;
        fixed (NativeObject* data = stack)
            status = query.Call(api, data, (uint)stack.Length, &total);
        SceneApi.ThrowIfFailed(status, operation, subject);

        if (total <= (uint)stack.Length)
            return new HandleBuffer(stack[..(int)total], null);

        NativeObject[] rented = ArrayPool<NativeObject>.Shared.Rent((int)total);
        fixed (NativeObject* data = rented)
            status = query.Call(api, data, (uint)rented.Length, &total);
        if (status != NativeCallStatus.Success)
        {
            ArrayPool<NativeObject>.Shared.Return(rented);
            SceneApi.ThrowIfFailed(status, operation, subject);
        }

        return new HandleBuffer(rented.AsSpan(0, (int)Math.Min(total, (uint)rented.Length)), rented);
    }

    /// <summary>Only the count: the query runs with an empty buffer.</summary>
    public static int Count<TQuery>(in TQuery query, string operation)
        where TQuery : struct, IHandleQuery
    {
        ref readonly SceneApi api = ref SceneApi.Require();
        uint total = 0;
        SceneApi.ThrowIfFailed(query.Call(api, null, 0, &total), operation);
        return (int)total;
    }

    public static GameObject[] ToObjects(ReadOnlySpan<NativeObject> handles)
    {
        if (handles.IsEmpty)
            return [];

        var result = new GameObject[handles.Length];
        for (int i = 0; i < handles.Length; ++i)
            result[i] = new GameObject(handles[i]);
        return result;
    }

    public static void AddObjects(ReadOnlySpan<NativeObject> handles, List<GameObject> results)
    {
        foreach (NativeObject handle in handles)
            results.Add(new GameObject(handle));
    }

    public static T[] ToComponents<T>(ReadOnlySpan<NativeObject> handles) where T : struct, INativeComponent<T>
    {
        if (handles.IsEmpty)
            return [];

        var result = new T[handles.Length];
        for (int i = 0; i < handles.Length; ++i)
            result[i] = T.FromNative(handles[i]);
        return result;
    }

    public static void AddComponents<T>(ReadOnlySpan<NativeObject> handles, List<T> results) where T : struct, INativeComponent<T>
    {
        foreach (NativeObject handle in handles)
            results.Add(T.FromNative(handle));
    }

    public static int CopyComponents<T>(ReadOnlySpan<NativeObject> handles, Span<T> results) where T : struct, INativeComponent<T>
    {
        int count = Math.Min(handles.Length, results.Length);
        for (int i = 0; i < count; ++i)
            results[i] = T.FromNative(handles[i]);
        return handles.Length;
    }
}

/// <summary>The engine type id of a component wrapper, resolved once per type.</summary>
internal static unsafe class ComponentTypeId<T> where T : struct, INativeComponent<T>
{
    private static ulong s_id;

    public static ulong Get()
    {
        ulong id = s_id;
        if (id != 0)
            return id;

        ref readonly SceneApi api = ref SceneApi.Require();
        string name = T.NativeTypeName;
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(name, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                NativeCallStatus status = api.ResolveType(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), &id);
                if (status == NativeCallStatus.TypeNotFound)
                {
                    throw new PlasmaException(
                        $"The engine has no component type '{name}'. Is the plugin that defines it loaded?", (int)status);
                }

                SceneApi.ThrowIfFailed(status, $"Resolving component type '{name}'");
            }
        }
        finally
        {
            scratch.Dispose();
        }

        // The id is the engine's type-name hash, which does not change while the process runs.
        s_id = id;
        return id;
    }
}
