using System.Collections.Concurrent;

namespace Plasma;

/// <summary>
/// Named sections in the Plasma Profiler. <c>using (Profile.Scope("Pathfinding")) { ... }</c> shows up as a
/// block on this thread's track. Costs a native call at either end; nothing is recorded while no profiling
/// session runs.
/// </summary>
public static class Profile
{
    // Names are interned once per process on the native side; the cache saves the lookup.
    private static readonly ConcurrentDictionary<string, ulong> s_names = new(StringComparer.Ordinal);

    /// <summary>Opens a scope that ends when the returned value is disposed.</summary>
    /// <remarks>Use a constant or a small set of names: each distinct name is kept for the life of the process.</remarks>
    public static unsafe ProfileScope Scope(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!SceneApi.IsAvailable)
            return default;

        ulong id = s_names.TryGetValue(name, out ulong cached) ? cached : Intern(name);
        uint depth;
        NativeCallStatus status = SceneApi.Require().BeginProfileScope(id, &depth);

        // Too deeply nested: the section is simply not recorded.
        if (status == NativeCallStatus.BufferTooSmall)
            return default;

        SceneApi.ThrowIfFailed(status, $"Opening profiling scope '{name}'");
        return new ProfileScope(depth + 1);
    }

    private static unsafe ulong Intern(string name)
    {
        Span<byte> stack = stackalloc byte[128];
        var scratch = default(Utf8Scratch);
        try
        {
            Span<byte> bytes = Utf8Scratch.Encode(name, stack, ref scratch);
            fixed (byte* data = bytes)
            {
                ulong id;
                SceneApi.ThrowIfFailed(
                    SceneApi.Require().InternProfileName(Utf8SpanExtensions.ToUtf8Span(data, bytes.Length), &id),
                    $"Registering profiling scope '{name}'");
                s_names[name] = id;
                return id;
            }
        }
        finally
        {
            scratch.Dispose();
        }
    }

    /// <summary>Native ids stay valid for the process, but a new host process starts over.</summary>
    internal static void Reset() => s_names.Clear();
}

/// <summary>An open profiling section; dispose it to close the section. A default value does nothing.</summary>
public readonly unsafe struct ProfileScope : IDisposable
{
    // Depth + 1, so default means "nothing to close".
    private readonly uint _depthPlusOne;

    internal ProfileScope(uint depthPlusOne) => _depthPlusOne = depthPlusOne;

    /// <summary>Closes this section and any section opened inside it that was left open.</summary>
    public void Dispose()
    {
        if (_depthPlusOne != 0)
            _ = SceneApi.Require().EndProfileScope(_depthPlusOne - 1);
    }
}
