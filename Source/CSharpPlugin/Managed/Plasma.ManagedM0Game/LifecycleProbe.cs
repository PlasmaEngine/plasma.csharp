using System.Runtime.InteropServices;
using Plasma;

namespace Plasma.ManagedM0Game;

[AutoStaticsCleanup]
public sealed partial class LifecycleProbe
{
    private sealed class PinAnchor { }

    public static int Counter = 0;
    public static readonly List<string> Items = new();

    [NoAutoStaticsCleanup]
    private static GCHandle s_intentionalLeak;

    private static bool TraceEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("PLASMA_LIFECYCLE_TRACE"), "1", StringComparison.Ordinal);

    [OnCodeLoaded(Order = 0)]
    public static void OnLoaded()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("PLASMA_LIFECYCLE_THROW_LOAD"), "1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Intentional OnCodeLoaded failure.");
        }

        if (string.Equals(Environment.GetEnvironmentVariable("PLASMA_LIFECYCLE_PIN_LEAK"), "1", StringComparison.Ordinal))
        {
            s_intentionalLeak = GCHandle.Alloc(new PinAnchor());
        }

        if (TraceEnabled)
        {
            Log.Info("LIFECYCLE:Loaded");
        }
    }

    [OnCodeInitializing(Order = 0)]
    public static void OnInitializing()
    {
        if (TraceEnabled)
        {
            Log.Info("LIFECYCLE:Initializing");
        }
    }

    [OnEnteringPlayMode(Order = 0)]
    public static void OnEnteringPlayMode()
    {
        if (Counter != 0 || Items.Count != 0)
        {
            throw new InvalidOperationException($"AutoStaticsCleanup failed before Play Enter: Counter={Counter}, Items={Items.Count}.");
        }

        Counter = 42;
        Items.Add("dirty");

        if (TraceEnabled)
        {
            Log.Info($"LIFECYCLE:EnteringPlay:Counter={Counter}");
        }
    }

    [OnExitingPlayMode(Order = 0)]
    public static void OnExitingPlayMode()
    {
        if (TraceEnabled)
        {
            Log.Info($"LIFECYCLE:ExitingPlay:Counter={Counter}");
        }
    }

    [OnCodeDeinitializing(Order = 0)]
    public static void OnDeinitializing()
    {
        if (TraceEnabled)
        {
            Log.Info("LIFECYCLE:Deinitializing");
        }
    }

    [OnCodeUnloading(Order = 0)]
    public static void OnUnloading()
    {
        if (TraceEnabled)
        {
            Log.Info("LIFECYCLE:Unloading");
        }
    }
}
