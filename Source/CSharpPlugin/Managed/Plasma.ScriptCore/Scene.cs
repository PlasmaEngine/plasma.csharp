using System.Buffers;
using System.Text;

namespace Plasma;

/// <summary>Where <see cref="GameObject"/> component lookups search.</summary>
internal enum ComponentSearch : uint
{
    Self = 0,
    /// <summary>The object and everything below it, depth first.</summary>
    Children = 1,
    /// <summary>The object and every parent up to the root.</summary>
    Parents = 2,
}

[Flags]
internal enum ComponentSearchFlags : uint
{
    None = 0,
    ExactType = 1,
    IncludeInactive = 2,
}

/// <summary>Everything needed to create a game object. Unset members keep the engine defaults.</summary>
/// <remarks><c>default(ObjectDesc)</c> and <c>new ObjectDesc()</c> are the same: an active, dynamic object with no
/// rotation and a scale of one. The fields are stored so that a zeroed value means those defaults.</remarks>
public record struct ObjectDesc
{
    private Quat _rotation;
    private Vec3? _scale;
    private bool _static;
    private bool _inactive;

    public string? Name { get; init; }
    /// <summary>A key unique in the world, for <c>TryGetObjectWithGlobalKey</c>.</summary>
    public string? GlobalKey { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public GameObject Parent { get; init; }
    /// <summary>Relative to <see cref="Parent"/>, or the world when there is none.</summary>
    public Vec3 LocalPosition { get; init; }

    /// <summary>Defaults to no rotation.</summary>
    public Quat LocalRotation
    {
        readonly get => _rotation == default ? Quat.Identity : _rotation;
        init => _rotation = value;
    }

    /// <summary>Defaults to one on every axis.</summary>
    public Vec3 LocalScale
    {
        readonly get => _scale ?? Vec3.One;
        init => _scale = value;
    }

    /// <summary>Objects that move at run time should be dynamic. Defaults to true.</summary>
    public bool Dynamic
    {
        readonly get => !_static;
        init => _static = !value;
    }

    /// <summary>Defaults to true.</summary>
    public bool Active
    {
        readonly get => !_inactive;
        init => _inactive = !value;
    }
}

/// <summary>The children of a game object, for <c>foreach</c>. Enumerating allocates nothing.</summary>
public readonly struct GameObjectChildren
{
    private readonly GameObject _parent;

    internal GameObjectChildren(GameObject parent) => _parent = parent;

    public int Count => _parent.ChildCount;

    public Enumerator GetEnumerator() => new(_parent);

    /// <summary>A snapshot of the children when enumeration starts.</summary>
    /// <remarks>A ref struct, so the pooled array it rents has one owner: it cannot be boxed, stored or
    /// kept across an <c>await</c>, and <c>foreach</c> disposes it.</remarks>
    public ref struct Enumerator
    {
        private NativeObject[]? _items;
        private readonly int _count;
        private int _index;

        internal Enumerator(GameObject parent)
        {
            _items = null;
            _count = 0;
            _index = -1;

            var query = new ChildrenQuery(parent.Native);
            int total = SceneQueries.Count(query, "Listing children");
            if (total == 0)
                return;

            NativeObject[] rented = ArrayPool<NativeObject>.Shared.Rent(total);
            try
            {
                _count = query.Fill(rented);
            }
            catch
            {
                ArrayPool<NativeObject>.Shared.Return(rented);
                throw;
            }

            _items = rented;
        }

        public readonly GameObject Current => new(_items![_index]);

        public bool MoveNext() => ++_index < _count;

        public void Dispose()
        {
            if (_items is not null)
            {
                ArrayPool<NativeObject>.Shared.Return(_items);
                _items = null;
            }
        }
    }
}

internal readonly unsafe struct ChildrenQuery(NativeObject parent) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal) =>
        api.GetChildren(parent, pOut, capacity, pTotal);

    public int Fill(NativeObject[] target)
    {
        ref readonly SceneApi api = ref SceneApi.Require();
        uint total = 0;
        fixed (NativeObject* data = target)
            SceneApi.ThrowIfFailed(Call(api, data, (uint)target.Length, &total), "Listing children");
        return (int)Math.Min(total, (uint)target.Length);
    }
}

internal readonly unsafe struct ComponentQuery(NativeObject owner, ulong typeId, ComponentSearch search, ComponentSearchFlags flags) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal) =>
        api.GetComponents(owner, typeId, (uint)search, (uint)flags, pOut, capacity, pTotal);
}

internal readonly unsafe struct WorldComponentQuery(ulong typeId, ComponentSearchFlags flags) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal) =>
        api.GetWorldComponents(typeId, (uint)flags, pOut, capacity, pTotal);
}

internal readonly unsafe struct NameQuery(Utf8Span name, bool byTag) : IHandleQuery
{
    public NativeCallStatus Call(in SceneApi api, NativeObject* pOut, uint capacity, uint* pTotal) =>
        byTag ? api.FindObjectsWithTag(name, pOut, capacity, pTotal) : api.FindObjectsByName(name, pOut, capacity, pTotal);
}

public readonly unsafe partial record struct GameObject
{
    // The record's own ToString would read every property, and most of them ask the engine.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Native = ").Append(Native.ToString());
        return true;
    }

    /// <summary>The direct children, for <c>foreach</c>.</summary>
    public GameObjectChildren Children => new(this);

    public int ChildCount => SceneQueries.Count(new ChildrenQuery(Native), "Counting children");

    /// <summary>The direct children, as a new array.</summary>
    public GameObject[] GetChildren()
    {
        using HandleBuffer handles = SceneQueries.Collect(new ChildrenQuery(Native), stackalloc NativeObject[SceneQueries.StackHandles], "Listing children");
        return SceneQueries.ToObjects(handles.Items);
    }

    /// <summary>Adds the direct children to <paramref name="results"/> and returns how many were added.</summary>
    public int GetChildren(List<GameObject> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = SceneQueries.Collect(new ChildrenQuery(Native), stackalloc NativeObject[SceneQueries.StackHandles], "Listing children");
        SceneQueries.AddObjects(handles.Items, results);
        return handles.Items.Length;
    }

    /// <summary>The top-most parent, or this object when it has none.</summary>
    public unsafe GameObject Root
    {
        get
        {
            NativeObject root;
            SceneApi.ThrowIfFailed(SceneApi.Require().GetRoot(Native, &root), "Finding the root object");
            return new GameObject(root);
        }
    }

    /// <summary>Whether <paramref name="ancestor"/> is a parent, grandparent and so on of this object.</summary>
    public unsafe bool IsDescendantOf(GameObject ancestor)
    {
        uint result;
        SceneApi.ThrowIfFailed(SceneApi.Require().IsDescendantOf(Native, ancestor.Native, &result), "Checking the hierarchy");
        return result != 0;
    }

    // ---------------------------------------------------------------- components

    /// <summary>The first component of type <typeparamref name="T"/> (or derived from it) on this object;
    /// not valid when there is none.</summary>
    public T GetComponent<T>() where T : struct, INativeComponent<T> =>
        First<T>(ComponentSearch.Self, includeInactive: true);

    /// <summary>Whether this object has a component of type <typeparamref name="T"/> (or derived from it).</summary>
    public bool TryGetComponent<T>(out T component) where T : struct, INativeComponent<T>
    {
        component = First<T>(ComponentSearch.Self, includeInactive: true);
        return component.Native.IsValid;
    }

    /// <summary>The first matching component on this object or below it, depth first.</summary>
    public T GetComponentInChildren<T>(bool includeInactive = true) where T : struct, INativeComponent<T> =>
        First<T>(ComponentSearch.Children, includeInactive);

    /// <summary>The first matching component on this object or above it.</summary>
    public T GetComponentInParent<T>(bool includeInactive = true) where T : struct, INativeComponent<T> =>
        First<T>(ComponentSearch.Parents, includeInactive);

    /// <summary>All matching components on this object, as a new array.</summary>
    public T[] GetComponents<T>() where T : struct, INativeComponent<T>
    {
        using HandleBuffer handles = Components<T>(ComponentSearch.Self, includeInactive: true, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.ToComponents<T>(handles.Items);
    }

    /// <summary>Adds all matching components on this object to <paramref name="results"/>; returns how many.</summary>
    public int GetComponents<T>(List<T> results) where T : struct, INativeComponent<T>
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = Components<T>(ComponentSearch.Self, includeInactive: true, stackalloc NativeObject[SceneQueries.StackHandles]);
        SceneQueries.AddComponents(handles.Items, results);
        return handles.Items.Length;
    }

    /// <summary>Fills <paramref name="results"/> with matching components on this object and returns how many
    /// there are, which can be more than fit.</summary>
    public int GetComponents<T>(Span<T> results) where T : struct, INativeComponent<T>
    {
        using HandleBuffer handles = Components<T>(ComponentSearch.Self, includeInactive: true, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.CopyComponents(handles.Items, results);
    }

    /// <summary>All matching components on this object and below it, depth first, as a new array.</summary>
    public T[] GetComponentsInChildren<T>(bool includeInactive = true) where T : struct, INativeComponent<T>
    {
        using HandleBuffer handles = Components<T>(ComponentSearch.Children, includeInactive, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.ToComponents<T>(handles.Items);
    }

    /// <summary>Adds all matching components on this object and below it to <paramref name="results"/>.</summary>
    public int GetComponentsInChildren<T>(List<T> results, bool includeInactive = true) where T : struct, INativeComponent<T>
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = Components<T>(ComponentSearch.Children, includeInactive, stackalloc NativeObject[SceneQueries.StackHandles]);
        SceneQueries.AddComponents(handles.Items, results);
        return handles.Items.Length;
    }

    /// <summary>All matching components on this object and its parents, nearest first.</summary>
    public T[] GetComponentsInParent<T>(bool includeInactive = true) where T : struct, INativeComponent<T>
    {
        using HandleBuffer handles = Components<T>(ComponentSearch.Parents, includeInactive, stackalloc NativeObject[SceneQueries.StackHandles]);
        return SceneQueries.ToComponents<T>(handles.Items);
    }

    private unsafe T First<T>(ComponentSearch search, bool includeInactive) where T : struct, INativeComponent<T>
    {
        // Room for one: the native side counts the rest but writes only the first match.
        ulong typeId = typeof(T) == typeof(Component) ? 0 : ComponentTypeId<T>.Get();
        var query = new ComponentQuery(Native, typeId, search, includeInactive ? ComponentSearchFlags.IncludeInactive : ComponentSearchFlags.None);
        NativeObject first = default;
        uint total = 0;
        SceneApi.ThrowIfFailed(query.Call(SceneApi.Require(), &first, 1, &total), "Finding a component of type", T.NativeTypeName);
        return total > 0 ? T.FromNative(first) : default;
    }

    private HandleBuffer Components<T>(ComponentSearch search, bool includeInactive, Span<NativeObject> stack) where T : struct, INativeComponent<T>
    {
        // plComponent itself means "any component", which the native side spells as type id 0.
        ulong typeId = typeof(T) == typeof(Component) ? 0 : ComponentTypeId<T>.Get();
        var query = new ComponentQuery(Native, typeId, search, includeInactive ? ComponentSearchFlags.IncludeInactive : ComponentSearchFlags.None);
        return SceneQueries.Collect(query, stack, "Finding components of type", T.NativeTypeName);
    }

    // ---------------------------------------------------------------- lifetime

    /// <summary>Deletes this object and everything below it, at the end of this frame or after
    /// <paramref name="delay"/>. A script may destroy the object it runs on.</summary>
    /// <param name="delay">Zero deletes at the end of the frame.</param>
    /// <param name="deleteEmptyParents">Also deletes parents that are left without children or components.</param>
    public void Destroy(Time delay = default, bool deleteEmptyParents = false) =>
        SceneApi.ThrowIfFailed(
            SceneApi.Require().DeleteObject(Native, deleteEmptyParents ? 1u : 0u, Math.Max(delay.Seconds, 0.0)),
            "Destroying an object");
}

public readonly unsafe partial record struct Component
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Native = ").Append(Native.ToString());
        return true;
    }

    /// <summary>Whether the component itself is switched on. It only runs when its object is active, too.</summary>
    public unsafe bool Enabled
    {
        get
        {
            uint active;
            SceneApi.ThrowIfFailed(SceneApi.Require().GetComponentActiveFlag(Native, &active), "Reading a component's state");
            return active != 0;
        }
        set => SceneApi.ThrowIfFailed(SceneApi.Require().SetComponentActiveFlag(Native, value ? 1u : 0u), "Switching a component");
    }

    /// <summary>Removes this component from its object.</summary>
    public void Destroy() =>
        SceneApi.ThrowIfFailed(SceneApi.Require().DeleteComponent(Native), "Destroying a component");
}

public readonly unsafe partial record struct World
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Native = ").Append(Native.ToString());
        return true;
    }

    // ---------------------------------------------------------------- objects

    /// <summary>Creates a game object in the world the script runs in.</summary>
    public unsafe GameObject CreateObject(in ObjectDesc desc)
    {
        string tags = desc.Tags is { Count: > 0 } list ? string.Join(';', list) : string.Empty;

        Span<byte> nameStack = stackalloc byte[128];
        Span<byte> keyStack = stackalloc byte[128];
        Span<byte> tagStack = stackalloc byte[256];
        var nameScratch = default(Utf8Scratch);
        var keyScratch = default(Utf8Scratch);
        var tagScratch = default(Utf8Scratch);
        try
        {
            Span<byte> name = Utf8Scratch.Encode(desc.Name, nameStack, ref nameScratch);
            Span<byte> key = Utf8Scratch.Encode(desc.GlobalKey, keyStack, ref keyScratch);
            Span<byte> tagBytes = Utf8Scratch.Encode(tags, tagStack, ref tagScratch);
            fixed (byte* nameData = name)
            fixed (byte* keyData = key)
            fixed (byte* tagData = tagBytes)
            {
                var native = new SceneObjectDesc
                {
                    Name = Utf8SpanExtensions.ToUtf8Span(nameData, name.Length),
                    GlobalKey = Utf8SpanExtensions.ToUtf8Span(keyData, key.Length),
                    Tags = Utf8SpanExtensions.ToUtf8Span(tagData, tagBytes.Length),
                    Parent = desc.Parent.Native,
                    LocalPosition = desc.LocalPosition,
                    LocalRotation = desc.LocalRotation,
                    LocalScale = desc.LocalScale,
                    Dynamic = desc.Dynamic ? 1u : 0u,
                    Active = desc.Active ? 1u : 0u,
                };

                NativeObject created;
                SceneApi.ThrowIfFailed(SceneApi.Require().CreateObject(&native, &created), "Creating an object");
                return new GameObject(created);
            }
        }
        finally
        {
            nameScratch.Dispose();
            keyScratch.Dispose();
            tagScratch.Dispose();
        }
    }

    /// <summary>Creates a dynamic game object at <paramref name="position"/>, below <paramref name="parent"/> when given.</summary>
    public GameObject CreateObject(string name, Vec3 position = default, GameObject parent = default) =>
        CreateObject(new ObjectDesc { Name = name, LocalPosition = position, Parent = parent });

    /// <summary>All objects with this exact name. Walks the whole world, so avoid calling it every frame.</summary>
    public GameObject[] FindObjectsByName(string name) => FindByName(name, byTag: false, null);

    /// <summary>Adds all objects with this exact name to <paramref name="results"/>; returns how many.</summary>
    public int FindObjectsByName(string name, List<GameObject> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        int before = results.Count;
        FindByName(name, byTag: false, results);
        return results.Count - before;
    }

    /// <summary>The first object with this exact name; not valid when there is none.</summary>
    public GameObject FindObjectByName(string name)
    {
        GameObject[] found = FindByName(name, byTag: false, null);
        return found.Length > 0 ? found[0] : default;
    }

    /// <summary>All objects that carry <paramref name="tag"/>.</summary>
    public GameObject[] FindObjectsWithTag(string tag) => FindByName(tag, byTag: true, null);

    /// <summary>Adds all objects that carry <paramref name="tag"/> to <paramref name="results"/>; returns how many.</summary>
    public int FindObjectsWithTag(string tag, List<GameObject> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        int before = results.Count;
        FindByName(tag, byTag: true, results);
        return results.Count - before;
    }

    private unsafe GameObject[] FindByName(string text, bool byTag, List<GameObject>? results)
    {
        ArgumentNullException.ThrowIfNull(text);
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(text, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                var query = new NameQuery(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), byTag);
                using HandleBuffer handles = SceneQueries.Collect(query, stackalloc NativeObject[SceneQueries.StackHandles],
                    byTag ? $"Finding objects tagged '{text}'" : $"Finding objects named '{text}'");
                if (results is null)
                    return SceneQueries.ToObjects(handles.Items);

                SceneQueries.AddObjects(handles.Items, results);
                return [];
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }

    // ---------------------------------------------------------------- components

    /// <summary>Every component of type <typeparamref name="T"/> in the world. Walks the whole world.</summary>
    public T[] GetAllComponents<T>(bool includeInactive = false) where T : struct, INativeComponent<T>
    {
        using HandleBuffer handles = AllComponents<T>(includeInactive);
        return SceneQueries.ToComponents<T>(handles.Items);
    }

    /// <summary>Adds every component of type <typeparamref name="T"/> in the world to <paramref name="results"/>.</summary>
    public int GetAllComponents<T>(List<T> results, bool includeInactive = false) where T : struct, INativeComponent<T>
    {
        ArgumentNullException.ThrowIfNull(results);
        using HandleBuffer handles = AllComponents<T>(includeInactive);
        SceneQueries.AddComponents(handles.Items, results);
        return handles.Items.Length;
    }

    private static HandleBuffer AllComponents<T>(bool includeInactive) where T : struct, INativeComponent<T>
    {
        ulong typeId = typeof(T) == typeof(Component) ? 0 : ComponentTypeId<T>.Get();
        var query = new WorldComponentQuery(typeId, includeInactive ? ComponentSearchFlags.IncludeInactive : ComponentSearchFlags.None);
        // Usually more than a handful: go straight to the pooled array.
        return SceneQueries.Collect(query, Span<NativeObject>.Empty, "Finding all components of type", T.NativeTypeName);
    }

    // ---------------------------------------------------------------- services

    /// <summary>Spatial queries: which objects are in a sphere or box, by their bounds.</summary>
    public WorldQuery Query => new(this);

    /// <summary>Physics queries: raycasts, sweeps and overlaps against colliders.</summary>
    public WorldPhysics Physics => new(this);

    /// <summary>The world's random number generator. Seed it for repeatable runs.</summary>
    public WorldRandom Random => new(this);

    /// <summary>The world's clock: game time, delta time, speed and pause.</summary>
    public WorldClock Clock => new(this);
}
