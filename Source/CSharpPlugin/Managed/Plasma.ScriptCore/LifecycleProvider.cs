using System.ComponentModel;

namespace Plasma;

/// <summary>Code-reload and Play-mode lifecycle hook phases.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ScriptLifecycleStage : uint
{
    CodeLoaded = 0,
    CodeInitializing = 1,
    CodeDeinitializing = 2,
    CodeUnloading = 3,
    EnteringPlayMode = 4,
    ExitingPlayMode = 5,
}

/// <summary>Play-mode transition commands forwarded across the native/managed host boundary.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum ScriptPlayModeTransition : uint
{
    EnteringPlayMode = 0,
    ExitingPlayMode = 1,
    ResetStaticsEnter = 2,
    ResetStaticsExit = 3,
}

/// <summary>One generated lifecycle callback descriptor.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ScriptLifecycleHookDescriptor(
    ScriptLifecycleStage Stage,
    int Order,
    string TypeName,
    string MethodName,
    Action Invoke);

/// <summary>One generated static-cleanup entry for a type.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ScriptStaticCleanupDescriptor(
    string TypeName,
    AutoStaticsCleanupTiming Timing,
    Action Reset);

/// <summary>Implemented by generated code in the collectible project assembly.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IScriptLifecycleProvider
{
    IReadOnlyList<ScriptLifecycleHookDescriptor> GetHooks();
    IReadOnlyList<ScriptStaticCleanupDescriptor> GetStaticCleanups();
}

/// <summary>
/// Tracks the active script generation on the current thread so unowned ScriptCore clients opened
/// from lifecycle hooks or console tools can be cleaned up when their generation unloads.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ScriptGenerationScope
{
    [ThreadStatic]
    private static ulong s_current;

    public static ulong Current => s_current;

    public static Scope Enter(ulong generationId) => new(generationId);

    public readonly ref struct Scope
    {
        private readonly ulong _previous;

        internal Scope(ulong generationId)
        {
            _previous = s_current;
            s_current = generationId;
        }

        public void Dispose() => s_current = _previous;
    }
}
