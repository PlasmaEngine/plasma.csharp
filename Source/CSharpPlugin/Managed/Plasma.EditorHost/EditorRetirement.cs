using System.Runtime.CompilerServices;
using Plasma.EditorApi;

namespace Plasma.EditorHost;

/// Tracks retired collectible ALCs via WeakReference and sweeps shadow directories on a background
/// timer (never blocking the editor UI thread with GC.WaitForPendingFinalizers).
public sealed class EditorRetirement : IDisposable
{
    private sealed record RetiredEntry(WeakReference ContextRef, string ShadowDirectory, DateTime RetiredAtUtc);

    private readonly object _sync = new();
    private readonly List<RetiredEntry> _retired = [];
    private Timer? _timer;
    private bool _disposed;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Retire(EditorScriptLoadContext context)
    {
        string shadowDir = context.ShadowDirectory;
        WeakReference weakRef = new(context, trackResurrection: false);
        context.ReleaseAndUnload();

        lock (_sync)
        {
            if (_disposed)
            {
                TryDeleteDirectory(shadowDir);
                return;
            }

            _retired.Add(new RetiredEntry(weakRef, shadowDir, DateTime.UtcNow));
            _timer ??= new Timer(OnSweepTimer, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }
    }

    public (uint Pending, uint Overdue) GetCounts()
    {
        lock (_sync)
        {
            DateTime now = DateTime.UtcNow;
            uint pending = 0;
            uint overdue = 0;
            for (int i = _retired.Count - 1; i >= 0; --i)
            {
                if (!_retired[i].ContextRef.IsAlive)
                {
                    string dir = _retired[i].ShadowDirectory;
                    _retired.RemoveAt(i);
                    TryDeleteDirectory(dir);
                    continue;
                }

                ++pending;
                if (now - _retired[i].RetiredAtUtc > TimeSpan.FromMinutes(1))
                    ++overdue;
            }

            if (_retired.Count == 0)
            {
                _timer?.Dispose();
                _timer = null;
            }
            return (pending, overdue);
        }
    }

    /// Deterministic GC pass intended solely for automated tests asserting zero ALC leaks.
    public int ForceSweepForTests(int maxIterations = 12)
    {
        for (int i = 0; i < maxIterations; ++i)
        {
            var (pending, _) = GetCounts();
            if (pending == 0)
                return 0;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        return (int)GetCounts().Pending;
    }

    private void OnSweepTimer(object? state)
    {
        try
        {
            List<string> toDelete = [];
            bool requestGc;
            lock (_sync)
            {
                DateTime now = DateTime.UtcNow;
                for (int i = _retired.Count - 1; i >= 0; --i)
                {
                    if (_retired[i].ContextRef.IsAlive)
                        continue;
                    toDelete.Add(_retired[i].ShadowDirectory);
                    _retired.RemoveAt(i);
                }

                requestGc = _retired.Count >= 6 && _retired.Any(e => now - e.RetiredAtUtc > TimeSpan.FromSeconds(20));
                if (_retired.Count == 0)
                {
                    _timer?.Dispose();
                    _timer = null;
                }
            }

            foreach (string dir in toDelete)
                TryDeleteDirectory(dir);

            if (requestGc)
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
        }
        catch (Exception ex)
        {
            EditorLog.Warning($"Editor script retirement sweep failed: {ex.Message}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp shadow folder.
        }
    }

    public void Dispose()
    {
        List<string> dirs;
        lock (_sync)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            dirs = _retired.Select(r => r.ShadowDirectory).ToList();
            _retired.Clear();
        }

        foreach (string dir in dirs)
            TryDeleteDirectory(dir);
    }
}
