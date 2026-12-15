namespace Plasma;

/// <summary>How far an asset has loaded. Matches the engine's <c>plResourceState</c>.</summary>
public enum AssetState : uint
{
    Invalid = 0,
    /// <summary>Known but not loaded yet.</summary>
    Unloaded = 1,
    /// <summary>Loading failed; the engine uses its fallback for missing assets.</summary>
    Missing = 2,
    Loaded = 3,
}

/// <summary>
/// Marks an asset reference type. The source generator makes an exposed field of that type an asset picker
/// filtered to <see cref="CompatibleAssetType"/>; the value is stored as the same text as an
/// <c>[Asset]</c> string, so a string field can be changed to the typed one without losing its value.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class AssetReferenceAttribute(string compatibleAssetType, string resourceType) : Attribute
{
    /// <summary>The editor's asset filter, e.g. <c>CompatibleAsset_Prefab</c>.</summary>
    public string CompatibleAssetType { get; } = compatibleAssetType;

    /// <summary>The engine resource type, e.g. <c>plPrefabResource</c>.</summary>
    public string ResourceType { get; } = resourceType;
}

/// <summary>Implemented by the typed asset references below.</summary>
public interface IAssetReference
{
    /// <summary>The asset's GUID or path, as the editor stores it. Empty means none.</summary>
    string Path { get; }

    /// <summary>The engine resource type that loads it.</summary>
    static abstract string ResourceType { get; }
}

/// <summary>A prefab: a saved group of objects to spawn.</summary>
[AssetReference("CompatibleAsset_Prefab", "plPrefabResource")]
public readonly record struct PrefabAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plPrefabResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator PrefabAsset(string path) => new(path);

    /// <summary>Spawns the prefab in the world the script runs in, at a world transform. Returns its root objects.</summary>
    public GameObject[] Instantiate(Transform transform) => Assets.Instantiate(this, transform, default);

    /// <summary>Spawns the prefab at a position and rotation.</summary>
    public GameObject[] Instantiate(Vec3 position, Quat rotation) =>
        Assets.Instantiate(this, Transform.FromPositionRotation(position, rotation), default);

    /// <summary>Spawns the prefab below <paramref name="parent"/>, with a transform relative to it.</summary>
    public GameObject[] Instantiate(GameObject parent, Transform localTransform) => Assets.Instantiate(this, localTransform, parent);
}

/// <summary>A material.</summary>
[AssetReference("CompatibleAsset_Material", "plMaterialResource")]
public readonly record struct MaterialAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plMaterialResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator MaterialAsset(string path) => new(path);
}

/// <summary>A static mesh.</summary>
[AssetReference("CompatibleAsset_Mesh_Static", "plMeshResource")]
public readonly record struct MeshAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plMeshResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator MeshAsset(string path) => new(path);
}

/// <summary>A 2D texture.</summary>
[AssetReference("CompatibleAsset_Texture_2D", "plTexture2DResource")]
public readonly record struct TextureAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plTexture2DResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator TextureAsset(string path) => new(path);
}

/// <summary>A keyframe animation clip.</summary>
[AssetReference("CompatibleAsset_Keyframe_Animation", "plAnimationClipResource")]
public readonly record struct AnimationClipAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plAnimationClipResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator AnimationClipAsset(string path) => new(path);
}

/// <summary>An audio event (Plasma Audio). Needs the audio package in the project.</summary>
[AssetReference("CompatibleAsset_Audio_Event", "plAudioEventResource")]
public readonly record struct AudioEventAsset(string Path) : IAssetReference
{
    public static string ResourceType => "plAudioEventResource";
    public bool IsValid => !string.IsNullOrEmpty(Path);
    public override string ToString() => Path ?? string.Empty;
    public static implicit operator AudioEventAsset(string path) => new(path);
}

/// <summary>Loading assets ahead of use and spawning prefabs.</summary>
public static class Assets
{
    /// <summary>
    /// Starts loading <paramref name="asset"/> in the background and keeps it loaded until the C# runtime shuts down,
    /// so a later spawn or material swap does not stall. Returns the state right now.
    /// </summary>
    public static AssetState Preload<T>(T asset) where T : struct, IAssetReference =>
        Call(asset.Path, T.ResourceType, preload: true);

    /// <summary>How far <paramref name="asset"/> has loaded.</summary>
    public static AssetState GetState<T>(T asset) where T : struct, IAssetReference =>
        Call(asset.Path, T.ResourceType, preload: false);

    /// <summary>
    /// Preloads <paramref name="asset"/> and completes once it has loaded (or failed to). Polls once per frame of
    /// <paramref name="script"/>, so the script must override Update.
    /// </summary>
    public static async Task<AssetState> PreloadAsync<T>(ComponentScript script, T asset, CancellationToken cancellation = default)
        where T : struct, IAssetReference
    {
        ArgumentNullException.ThrowIfNull(script);
        AssetState state = Preload(asset);
        while (state is AssetState.Unloaded or AssetState.Invalid)
        {
            await script.NextFrame();
            cancellation.ThrowIfCancellationRequested();
            script.LifetimeCancellation.ThrowIfCancellationRequested();
            state = GetState(asset);
        }

        return state;
    }

    internal static unsafe GameObject[] Instantiate(PrefabAsset prefab, Transform transform, GameObject parent)
    {
        if (!prefab.IsValid)
            throw new ArgumentException("The prefab asset is empty.", nameof(prefab));

        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(prefab.Path, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                ref readonly SceneApi api = ref SceneApi.Require();

                // Spawning is not repeatable, so roots that do not fit are taken afterwards rather than spawned again.
                Span<NativeObject> first = stackalloc NativeObject[SceneQueries.StackHandles];
                uint total;
                NativeCallStatus status;
                fixed (NativeObject* output = first)
                    status = api.InstantiatePrefab(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), &transform, parent.Native, output, (uint)first.Length, &total);
                if (status != NativeCallStatus.Success)
                    SceneApi.ThrowIfFailed(status, $"Spawning prefab '{prefab.Path}'");

                if (total <= (uint)first.Length)
                    return SceneQueries.ToObjects(first[..(int)total]);

                var all = new NativeObject[total];
                fixed (NativeObject* output = all)
                    status = api.TakeInstantiatedRoots(output, (uint)all.Length, &total);
                if (status != NativeCallStatus.Success)
                    SceneApi.ThrowIfFailed(status, $"Reading the roots of prefab '{prefab.Path}'");

                return SceneQueries.ToObjects(all.AsSpan(0, (int)Math.Min(total, (uint)all.Length)));
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static unsafe AssetState Call(string? path, string resourceType, bool preload)
    {
        if (string.IsNullOrEmpty(path))
            return AssetState.Invalid;

        Span<byte> pathStack = stackalloc byte[128];
        Span<byte> typeStack = stackalloc byte[64];
        var pathScratch = default(Utf8Scratch);
        var typeScratch = default(Utf8Scratch);
        try
        {
            Span<byte> pathBytes = Utf8Scratch.Encode(path, pathStack, ref pathScratch);
            Span<byte> typeBytes = Utf8Scratch.Encode(resourceType, typeStack, ref typeScratch);
            fixed (byte* pathData = pathBytes)
            fixed (byte* typeData = typeBytes)
            {
                ref readonly SceneApi api = ref SceneApi.Require();
                Utf8Span type = Utf8SpanExtensions.ToUtf8Span(typeData, typeBytes.Length);
                Utf8Span asset = Utf8SpanExtensions.ToUtf8Span(pathData, pathBytes.Length);
                uint state;
                NativeCallStatus status = preload ? api.PreloadAsset(type, asset, &state) : api.GetAssetState(type, asset, &state);
                if (status == NativeCallStatus.TypeNotFound)
                {
                    throw new PlasmaException(
                        $"The engine has no resource type '{resourceType}'. Is the plugin that loads it part of the project?", (int)status);
                }

                SceneApi.ThrowIfFailed(status, preload ? "Preloading" : "Reading the state of", path);
                return (AssetState)state;
            }
        }
        finally
        {
            pathScratch.Dispose();
            typeScratch.Dispose();
        }
    }

}

public static class MaterialExtensions
{
    /// <summary>Sets the material of slot <paramref name="slot"/> on every mesh component of the object.</summary>
    public static void SetMaterial(this GameObject target, MaterialAsset material, int slot = 0) =>
        SetMaterial(target.Native, material, slot);

    /// <summary>Sets the material of slot <paramref name="slot"/> on one mesh component.</summary>
    public static void SetMaterial(this Component target, MaterialAsset material, int slot = 0) =>
        SetMaterial(target.Native, material, slot);

    private static unsafe void SetMaterial(NativeObject target, MaterialAsset material, int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(material.Path, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                SceneApi.ThrowIfFailed(
                    SceneApi.Require().SetMeshMaterial(target, (uint)slot, Utf8SpanExtensions.ToUtf8Span(data, bytes.Length)),
                    "Setting a material");
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }
}
