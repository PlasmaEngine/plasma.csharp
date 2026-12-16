using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Plasma.ManagedHost;

public static unsafe partial class Bootstrap
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GenerationApiV1
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ulong, CSharpStatus> Retire;
        public delegate* unmanaged[Cdecl]<uint*, uint*, CSharpStatus> GetStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenerationApiV2
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ulong, CSharpStatus> Retire;
        public delegate* unmanaged[Cdecl]<uint*, uint*, CSharpStatus> GetStatus;
        public delegate* unmanaged[Cdecl]<CSharpBuffer*, CSharpStatus> GetDiagnostics;
        public delegate* unmanaged[Cdecl]<CSharpStatus> SweepNow;
    }

    private static GenerationApiV1* s_generationApiV1;
    private static GenerationApiV2* s_generationApiV2;

    private sealed class RetiredGeneration(UnloadTicket ticket, DateTime retiredAt)
    {
        public UnloadTicket Ticket { get; } = ticket;
        public DateTime RetiredAt { get; } = retiredAt;
        public int SweepsSurvived { get; set; }
    }

    private static readonly List<RetiredGeneration> Retired = [];
    private static Timer? s_retirementTimer;

    private static void* GetGenerationApi(uint minimumVersion = 1)
    {
        lock (Sync)
        {
            if (minimumVersion >= 2)
            {
                if (s_generationApiV2 is null)
                {
                    s_generationApiV2 = (GenerationApiV2*)NativeMemory.AllocZeroed((nuint)sizeof(GenerationApiV2));
                    s_generationApiV2->Size = (uint)sizeof(GenerationApiV2);
                    s_generationApiV2->Version = 2;
                    s_generationApiV2->Retire = &RetireGenerationExport;
                    s_generationApiV2->GetStatus = &GetRetirementStatusExport;
                    s_generationApiV2->GetDiagnostics = &GetRetirementDiagnosticsExport;
                    s_generationApiV2->SweepNow = &SweepRetiredNowExport;
                }
                return s_generationApiV2;
            }

            if (s_generationApiV1 is null)
            {
                s_generationApiV1 = (GenerationApiV1*)NativeMemory.AllocZeroed((nuint)sizeof(GenerationApiV1));
                s_generationApiV1->Size = (uint)sizeof(GenerationApiV1);
                s_generationApiV1->Version = 1;
                s_generationApiV1->Retire = &RetireGenerationExport;
                s_generationApiV1->GetStatus = &GetRetirementStatusExport;
            }
            return s_generationApiV1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus RetireGenerationExport(ulong id)
    {
        try
        {
            UnloadTicket? ticket = BeginUnload(id, out _, out CSharpStatus status);
            if (ticket is null) return status;
            lock (Sync)
            {
                Retired.Add(new RetiredGeneration(ticket, DateTime.UtcNow));
                s_retirementTimer ??= new Timer(SweepRetired, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            }
            return CSharpStatus.Success;
        }
        catch (Exception exception) { return Fail(CSharpStatus.ManagedException, exception); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus GetRetirementStatusExport(uint* pending, uint* overdue)
    {
        if (pending is null || overdue is null) return CSharpStatus.InvalidArgument;
        lock (Sync)
        {
            *pending = (uint)Retired.Count;
            *overdue = (uint)Retired.Count(t => DateTime.UtcNow - t.RetiredAt > TimeSpan.FromMinutes(1));
        }
        return CSharpStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus GetRetirementDiagnosticsExport(CSharpBuffer* diagnosticsJson)
    {
        try
        {
            if (diagnosticsJson is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "The retirement diagnostics output buffer is null.");
            }

            DateTime now = DateTime.UtcNow;
            object snapshot;
            lock (Sync)
            {
                var retiredEntries = new List<object>(Retired.Count);
                uint overdue = 0;
                foreach (RetiredGeneration entry in Retired)
                {
                    double ageSeconds = Math.Max(0.0, (now - entry.RetiredAt).TotalSeconds);
                    if (ageSeconds >= 30.0 && entry.SweepsSurvived >= 2)
                    {
                        ++overdue;
                    }

                    retiredEntries.Add(new
                    {
                        generation = entry.Ticket.GenerationId,
                        assembly = entry.Ticket.AssemblyName,
                        ageSeconds = Math.Round(ageSeconds, 2),
                        sweeps = entry.SweepsSurvived,
                        unownedClients = NativeBridge.CountGenerationClients(entry.Ticket.GenerationId),
                        unloadErrors = entry.Ticket.UnloadErrors,
                    });
                }

                snapshot = new
                {
                    activeGenerations = Generations.Count,
                    pendingCount = Retired.Count,
                    overdueCount = overdue,
                    activeMessages = ManagedMessageRegistry.ActiveCount,
                    retired = retiredEntries,
                };
            }

            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, new JsonSerializerOptions
            {
                WriteIndented = false,
                PropertyNamingPolicy = null,
            });
            return AllocateBuffer(bytes, diagnosticsJson);
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus SweepRetiredNowExport()
    {
        try
        {
            // Forced diagnostic/test sweep: run multiple collection + finalizer passes so
            // trackResurrection WeakReferences and dependent-handle caches (e.g. System.Text.Json
            // per-call options / DynamicMethods) settle deterministically, while counting this
            // call as a single sweep for any genuinely rooted ALC.
            for (int cycle = 0; cycle < 8; ++cycle)
            {
                bool anyAlive;
                lock (Sync)
                {
                    anyAlive = Retired.Any(static entry => entry.Ticket.ContextReference.IsAlive);
                }
                if (!anyAlive)
                {
                    break;
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            SweepRetiredCore(forceIncrement: true);
            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    // Runs on a timer thread: an exception escaping it would terminate the process.
    private static void SweepRetired(object? state)
    {
        try
        {
            SweepRetiredCore(forceIncrement: false);
        }
        catch (Exception exception)
        {
            Log(CSharpLogLevel.Warning, $"Collecting retired C# generations failed: {exception.Message}");
        }
    }

    private static void SweepRetiredCore(bool forceIncrement)
    {
        List<UnloadTicket> collected = [];
        bool requestCollection;
        lock (Sync)
        {
            DateTime now = DateTime.UtcNow;
            for (int i = Retired.Count - 1; i >= 0; --i)
            {
                if (Retired[i].Ticket.ContextReference.IsAlive)
                {
                    Retired[i].SweepsSurvived += 1;
                    continue;
                }
                collected.Add(Retired[i].Ticket);
                Retired.RemoveAt(i);
            }
            requestCollection = !forceIncrement &&
                ((Retired.Count >= 8 && Retired.Any(t => now - t.RetiredAt > TimeSpan.FromSeconds(30))) ||
                 Retired.Any(t => now - t.RetiredAt >= TimeSpan.FromSeconds(25) && t.SweepsSurvived < 3));
            if (Retired.Count == 0) { s_retirementTimer?.Dispose(); s_retirementTimer = null; }
        }
        foreach (var ticket in collected) TryDeleteDirectory(ticket.ShadowDirectory);
        // One nonblocking request under pressure, never finalizer waits in resource loading.
        // Background GC can still pause managed threads; it is not a zero-cost operation.
        if (requestCollection) GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
    }
}
