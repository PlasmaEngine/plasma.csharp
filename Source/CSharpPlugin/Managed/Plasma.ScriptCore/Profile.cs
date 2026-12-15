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

        if (status != NativeCallStatus.Success)
            SceneApi.ThrowIfFailed(status, $"Opening profiling scope '{name}'");

        return ProfileScope.Opened(depth);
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

/// <summary>
/// An open profiling section; dispose it to close the section. A default value does nothing.
/// </summary>
/// <remarks>
/// A ref struct, so it cannot be kept across an <c>await</c>: the native section stack belongs to the thread that
/// opened it. Disposing a copy whose section was already closed does nothing.
/// </remarks>
public readonly ref struct ProfileScope
{
    private const int MaxDepth = 32;

    /// <summary>The serial of the section open at each depth on this thread; 0 when none is.</summary>
    [ThreadStatic] private static ulong[]? t_open;
    [ThreadStatic] private static ulong t_nextSerial;

    private readonly uint _depth;
    private readonly ulong _serial;

    private ProfileScope(uint depth, ulong serial)
    {
        _depth = depth;
        _serial = serial;
    }

    internal static ProfileScope Opened(uint depth)
    {
        ulong[] open = t_open ??= new ulong[MaxDepth];
        if (depth >= MaxDepth)
            return default;

        ulong serial = ++t_nextSerial;
        open[depth] = serial;
        return new ProfileScope(depth, serial);
    }

    /// <summary>Closes this section and any section opened inside it that was left open.</summary>
    public unsafe void Dispose()
    {
        // Default, or this section was already closed (by an earlier Dispose or by closing an outer section).
        ulong[]? open = t_open;
        if (_serial == 0 || open is null || open[_depth] != _serial)
            return;

        for (uint depth = _depth; depth < MaxDepth && open[depth] != 0; ++depth)
            open[depth] = 0;

        _ = SceneApi.Require().EndProfileScope(_depth);
    }
}
