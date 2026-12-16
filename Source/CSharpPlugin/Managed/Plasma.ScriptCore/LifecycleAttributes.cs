namespace Plasma;

/// <summary>
/// Controls when <see cref="AutoStaticsCleanupAttribute"/> resets static members across
/// Play-mode / Simulate transitions (Domain-Reload-Off).
/// </summary>
public enum AutoStaticsCleanupTiming
{
    /// <summary>Resets static members both when entering Play/Simulate and when exiting back to Edit mode.</summary>
    EnterAndExit = 0,

    /// <summary>Resets static members only when entering Play/Simulate mode.</summary>
    OnEnterPlayMode = 1,

    /// <summary>Resets static members only when exiting Play/Simulate mode.</summary>
    OnExitPlayMode = 2,
}

/// <summary>
/// Automatically resets static fields, auto-properties, and static events across Play-mode and
/// Simulate transitions when the script generation stays loaded (Domain-Reload-Off).
/// </summary>
/// <remarks>
/// <para>
/// Apply to a <c>partial</c> class or struct (all enclosing types must also be <c>partial</c>),
/// to individual static members, or at the assembly level (<c>[assembly: AutoStaticsCleanup]</c>).
/// Writable static fields/auto-properties are re-initialized from their field initializers or reset
/// to <c>default</c> (calling parameterless <c>Dispose()</c> first when available). Static events are
/// cleared to <c>null</c>. <c>static readonly</c> collections with a parameterless <c>Clear()</c>
/// method preserve their instance and invoke <c>Clear()</c>.
/// </para>
/// <para>Use <see cref="NoAutoStaticsCleanupAttribute"/> to exempt specific types or members.</para>
/// </remarks>
[AttributeUsage(
    AttributeTargets.Assembly |
    AttributeTargets.Class |
    AttributeTargets.Struct |
    AttributeTargets.Field |
    AttributeTargets.Property |
    AttributeTargets.Event,
    Inherited = false)]
public sealed class AutoStaticsCleanupAttribute(
    AutoStaticsCleanupTiming timing = AutoStaticsCleanupTiming.EnterAndExit) : Attribute
{
    /// <summary>When the generated static cleanup runs relative to Play/Simulate transitions.</summary>
    public AutoStaticsCleanupTiming Timing { get; set; } = timing;
}

/// <summary>
/// Exempts a type or static member from <see cref="AutoStaticsCleanupAttribute"/>, preserving its
/// value across Play-mode transitions while the script generation remains loaded.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class |
    AttributeTargets.Struct |
    AttributeTargets.Field |
    AttributeTargets.Property |
    AttributeTargets.Event,
    Inherited = false)]
public sealed class NoAutoStaticsCleanupAttribute : Attribute;

/// <summary>Base attribute for static parameterless <c>void</c> lifecycle callbacks.</summary>
public abstract class LifecycleCallbackAttribute : Attribute
{
    /// <summary>
    /// Execution priority. Lower values run earlier during forward phases
    /// (<see cref="OnCodeLoadedAttribute"/>, <see cref="OnCodeInitializingAttribute"/>,
    /// <see cref="OnEnteringPlayModeAttribute"/>) and later during reverse teardown phases
    /// (<see cref="OnCodeUnloadingAttribute"/>, <see cref="OnExitingPlayModeAttribute"/>).
    /// </summary>
    public int Order { get; set; }
}

/// <summary>
/// Marks a <c>static void ()</c> method to run immediately after the script assembly loads into a
/// fresh collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/> (at startup or during a
/// full reload), before script instances or restored state are created.
/// </summary>
/// <remarks>
/// If an <see cref="OnCodeLoadedAttribute"/> callback throws during a hot reload, the replacement
/// generation is aborted and unloaded so the last-known-good generation stays active.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnCodeLoadedAttribute : LifecycleCallbackAttribute;

/// <summary>
/// Marks a <c>static void ()</c> method to run once after a full code reload has restored script
/// instances and before the next script <c>Update</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnCodeInitializingAttribute : LifecycleCallbackAttribute;

/// <summary>
/// Marks a <c>static void ()</c> method to run once on the outgoing script generation before
/// component reload state is captured during a full code reload.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnCodeDeinitializingAttribute : LifecycleCallbackAttribute;

/// <summary>
/// Marks a <c>static void ()</c> method to run in reverse order right before the collectible
/// <see cref="System.Runtime.Loader.AssemblyLoadContext"/> unloads.
/// </summary>
/// <remarks>
/// Use this hook to free <see cref="System.Runtime.InteropServices.GCHandle"/> instances, release
/// native plugin handles, stop background threads/timers, and unsubscribe from static events outside
/// the script assembly so the load context can be garbage-collected. Exceptions are logged and
/// isolated so subsequent unloading hooks still run.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnCodeUnloadingAttribute : LifecycleCallbackAttribute;

/// <summary>
/// Marks a <c>static void ()</c> method to run when entering Play-the-Game or Simulate mode,
/// immediately after <see cref="AutoStaticsCleanupAttribute"/> resets statics and before script
/// <c>OnSimulationStarted</c> runs.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnEnteringPlayModeAttribute : LifecycleCallbackAttribute;

/// <summary>
/// Marks a <c>static void ()</c> method to run in reverse order when exiting Play-the-Game or
/// Simulate mode back to Edit mode (or when a standalone player shuts down).
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OnExitingPlayModeAttribute : LifecycleCallbackAttribute;
