using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Plasma.Engine.Generator;
using Plasma.ManagedHost;

namespace Plasma.ManagedTests;

public sealed unsafe class LifecycleHostTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LifecycleApiV1
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ulong, CSharpBuffer*, CSharpStatus> NotifyCodeDeinitializing;
        public delegate* unmanaged[Cdecl]<ulong, CSharpBuffer*, CSharpStatus> NotifyCodeInitializing;
        public delegate* unmanaged[Cdecl]<ulong, uint, CSharpBuffer*, CSharpStatus> NotifyPlayMode;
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

    private static readonly List<string> s_traces = [];
    private static readonly List<string> s_errors = [];
    private static GCHandle s_leakedHandle;

    [Fact]
    public void LifecycleHooksExecuteInExactOrderAcrossReloadAndPlayMode()
    {
        const string source = """
            using Plasma;

            [AutoStaticsCleanup]
            public sealed partial class GameState
            {
                public static int Score = 10;

                [AutoStaticsCleanup(Timing = AutoStaticsCleanupTiming.OnEnterPlayMode)]
                public static int EnterOnly = 1;

                [AutoStaticsCleanup(Timing = AutoStaticsCleanupTiming.OnExitPlayMode)]
                public static int ExitOnly = 2;

                [OnCodeLoaded(Order = -5)]
                public static void LoadEarly() => Log.Info("TRACE:Load:-5");

                [OnCodeLoaded(Order = 5)]
                private static void LoadLate() => Log.Info("TRACE:Load:5");

                [OnCodeInitializing(Order = 0)]
                public static void Init() => Log.Info("TRACE:Init:0");

                [OnEnteringPlayMode(Order = -1)]
                public static void EnterEarly()
                {
                    Log.Info($"TRACE:Enter:-1:Score={Score}:EnterOnly={EnterOnly}:ExitOnly={ExitOnly}");
                    Score = 999;
                    EnterOnly = 777;
                    ExitOnly = 888;
                }

                [OnEnteringPlayMode(Order = 1)]
                public static void EnterLate() => Log.Info($"TRACE:Enter:1:Score={Score}");

                [OnExitingPlayMode(Order = -1)]
                public static void ExitEarly() => Log.Info($"TRACE:Exit:-1:Score={Score}");

                [OnExitingPlayMode(Order = 1)]
                public static void ExitLate() => Log.Info($"TRACE:Exit:1:Score={Score}");

                [OnCodeDeinitializing(Order = -1)]
                public static void DeinitEarly() => Log.Info("TRACE:Deinit:-1");

                [OnCodeDeinitializing(Order = 1)]
                public static void DeinitLate() => Log.Info("TRACE:Deinit:1");

                [OnCodeUnloading(Order = -1)]
                public static void UnloadEarly() => Log.Info("TRACE:Unload:-1");

                [OnCodeUnloading(Order = 1)]
                public static void UnloadLate() => Log.Info("TRACE:Unload:1");
            }
            """;

        string tempDir = CreateTempDir();
        try
        {
            string dllPath = CompileToDisk(source, tempDir, "LifecycleOrderTest");
            WithHost((api, lifecycle, genV2) =>
            {
                s_traces.Clear();
                ulong gen = LoadGeneration(api, dllPath);
                Assert.Equal(["Load:-5", "Load:5"], s_traces);

                s_traces.Clear();
                CSharpBuffer errorsBuf = default;
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyCodeInitializing(gen, &errorsBuf));
                Assert.Equal(["Init:0"], s_traces);

                // First Play Enter: statics clean BEFORE [OnEnteringPlayMode] hooks run; EnterEarly mutates them.
                s_traces.Clear();
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.EnteringPlayMode, &errorsBuf));
                Assert.Equal(
                    ["Enter:-1:Score=10:EnterOnly=1:ExitOnly=2", "Enter:1:Score=999"],
                    s_traces);

                // Play Exit: [OnExitingPlayMode] runs in reverse order (1 then -1) BEFORE statics reset.
                s_traces.Clear();
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.ExitingPlayMode, &errorsBuf));
                Assert.Equal(["Exit:1:Score=999", "Exit:-1:Score=999"], s_traces);

                // Second Play Enter: Score was reset (EnterAndExit), EnterOnly was reset on Enter, ExitOnly was reset on Exit.
                s_traces.Clear();
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.EnteringPlayMode, &errorsBuf));
                Assert.Equal(
                    ["Enter:-1:Score=10:EnterOnly=1:ExitOnly=2", "Enter:1:Score=999"],
                    s_traces);

                // Deinitializing runs in reverse order (1 then -1).
                s_traces.Clear();
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyCodeDeinitializing(gen, &errorsBuf));
                Assert.Equal(["Deinit:1", "Deinit:-1"], s_traces);

                // Retire runs [OnCodeUnloading] in reverse order (1 then -1) and collects cleanly.
                s_traces.Clear();
                Assert.Equal(CSharpStatus.Success, genV2->Retire(gen));
                Assert.Equal(["Unload:1", "Unload:-1"], s_traces);
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());

                using JsonDocument diag = ReadDiagnostics(api, genV2);
                Assert.Equal(0, diag.RootElement.GetProperty("pendingCount").GetInt32());
            });
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void ThrowingOnCodeLoadedAbortsGenerationAndKeepsExistingGenerationRunning()
    {
        const string goodSource = """
            using Plasma;

            public static class GoodHooks
            {
                [OnCodeLoaded]
                public static void Loaded() => Log.Info("TRACE:GoodLoaded");
            }
            """;

        const string badSource = """
            using System;
            using Plasma;

            public static class BadHooks
            {
                [OnCodeLoaded]
                public static void BrokenLoad() => throw new InvalidOperationException("boom in OnCodeLoaded");
            }
            """;

        string tempDir = CreateTempDir();
        try
        {
            string goodDll = CompileToDisk(goodSource, Path.Combine(tempDir, "good"), "GoodGen");
            string badDll = CompileToDisk(badSource, Path.Combine(tempDir, "bad"), "BadGen");

            WithHost((api, _, genV2) =>
            {
                s_traces.Clear();
                ulong goodGen = LoadGeneration(api, goodDll);
                Assert.Equal(["GoodLoaded"], s_traces);

                CSharpStatus badStatus = TryLoadGeneration(api, badDll, out ulong badGen);
                Assert.Equal(CSharpStatus.ManagedException, badStatus);
                Assert.Equal(0UL, badGen);

                string lastError = ReadLastError(api);
                Assert.StartsWith("C-HOOK-LOAD|", lastError, StringComparison.Ordinal);
                Assert.Contains("boom in OnCodeLoaded", lastError, StringComparison.Ordinal);

                // Previous generation must still be alive and readable.
                CSharpBuffer desc = default;
                Assert.Equal(CSharpStatus.Success, api.GetGenerationDescriptor(goodGen, &desc));
                api.FreeBuffer(&desc);

                // Aborted generation must not leak.
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                using JsonDocument diag = ReadDiagnostics(api, genV2);
                Assert.Equal(1, diag.RootElement.GetProperty("activeGenerations").GetInt32());
                Assert.Equal(0, diag.RootElement.GetProperty("pendingCount").GetInt32());

                Assert.Equal(CSharpStatus.Success, genV2->Retire(goodGen));
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
            });
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void ThrowingOnCodeUnloadingIsIsolatedAndStillRunsRemainingHooksAndCollects()
    {
        const string source = """
            using System;
            using Plasma;

            public static class UnloadIsolation
            {
                [OnCodeUnloading(Order = 10)]
                public static void ThrowsFirst()
                {
                    Log.Info("TRACE:Unload10");
                    throw new InvalidOperationException("unload boom");
                }

                [OnCodeUnloading(Order = 0)]
                public static void StillRunsSecond() => Log.Info("TRACE:Unload0");
            }
            """;

        string tempDir = CreateTempDir();
        try
        {
            string dll = CompileToDisk(source, tempDir, "UnloadIsolation");
            WithHost((api, _, genV2) =>
            {
                s_traces.Clear();
                ulong gen = LoadGeneration(api, dll);
                Assert.Equal(CSharpStatus.Success, genV2->Retire(gen));
                Assert.Equal(["Unload10", "Unload0"], s_traces);

                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                using JsonDocument diag = ReadDiagnostics(api, genV2);
                Assert.Equal(0, diag.RootElement.GetProperty("pendingCount").GetInt32());
            });
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void Phase0JsonSerializationOfCollectibleMessageDoesNotPinAssemblyLoadContext()
    {
        const string source = """
            using System.Text.Json;
            using Plasma;

            public sealed class CollectiblePayload
            {
                public int Value { get; set; } = 42;
            }

            public static class MessagePinProbe
            {
                [OnCodeLoaded]
                public static void SerializeOnLoad()
                {
                    // Exercises per-call options + resolver (matching WorldMessages.cs / SaveGame.cs) instead of JsonSerializerOptions.Default.
                    string json = JsonSerializer.Serialize(
                        new CollectiblePayload(),
                        new JsonSerializerOptions
                        {
                            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
                        });
                    Log.Info("TRACE:Json=" + json);
                }
            }
            """;

        string tempDir = CreateTempDir();
        try
        {
            string dll = CompileToDisk(source, tempDir, "Phase0JsonTest");
            WithHost((api, _, genV2) =>
            {
                s_traces.Clear();
                ulong gen = LoadGeneration(api, dll);
                Assert.Contains("Json={\"Value\":42}", s_traces);

                Assert.Equal(CSharpStatus.Success, genV2->Retire(gen));
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());

                using JsonDocument diag = ReadDiagnostics(api, genV2);
                Assert.Equal(0, diag.RootElement.GetProperty("pendingCount").GetInt32());
            });
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void LeakedGcHandleIsDetectedInDiagnosticsAndFreedHookUnloadsCleanly()
    {
        string leakySource = """
            using System;
            using System.Runtime.InteropServices;
            using Plasma;

            public sealed class PinTarget { }

            public static class LeakyModule
            {
                public static GCHandle Handle;

                [OnCodeLoaded]
                public static void PinIt()
                {
                    Handle = GCHandle.Alloc(new PinTarget());
                    Log.Info("TRACE:HANDLE=" + GCHandle.ToIntPtr(Handle).ToInt64());
                }
            }
            """;

        const string cleanSource = """
            using System.Runtime.InteropServices;
            using Plasma;

            public sealed class CleanPinTarget { }

            public static class CleanModule
            {
                private static GCHandle s_handle;

                [OnCodeLoaded]
                public static void PinIt() => s_handle = GCHandle.Alloc(new CleanPinTarget());

                [OnCodeUnloading]
                public static void UnpinIt()
                {
                    if (s_handle.IsAllocated) s_handle.Free();
                }
            }
            """;

        string tempDir = CreateTempDir();
        s_leakedHandle = default;
        try
        {
            string leakyDll = CompileToDisk(leakySource, Path.Combine(tempDir, "leaky"), "LeakyMod");
            string cleanDll = CompileToDisk(cleanSource, Path.Combine(tempDir, "clean"), "CleanMod");

            WithHost((api, _, genV2) =>
            {
                // 1. Clean module unpins in [OnCodeUnloading] -> collects on first sweep.
                ulong cleanGen = LoadGeneration(api, cleanDll);
                Assert.Equal(CSharpStatus.Success, genV2->Retire(cleanGen));
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                using (JsonDocument cleanDiag = ReadDiagnostics(api, genV2))
                {
                    Assert.Equal(0, cleanDiag.RootElement.GetProperty("pendingCount").GetInt32());
                }

                // 2. Leaky module pins an instance of its own collectible type without freeing -> survives sweeps.
                s_traces.Clear();
                ulong leakyGen = LoadGeneration(api, leakyDll);
                string handleTrace = Assert.Single(s_traces, t => t.StartsWith("HANDLE=", StringComparison.Ordinal));
                long rawHandle = long.Parse(handleTrace["HANDLE=".Length..]);
                s_leakedHandle = GCHandle.FromIntPtr((nint)rawHandle);

                Assert.Equal(CSharpStatus.Success, genV2->Retire(leakyGen));
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());

                using (JsonDocument leakDiag = ReadDiagnostics(api, genV2))
                {
                    Assert.Equal(1, leakDiag.RootElement.GetProperty("pendingCount").GetInt32());
                    JsonElement entry = leakDiag.RootElement.GetProperty("retired")[0];
                    Assert.Equal(leakyGen, entry.GetProperty("generation").GetUInt64());
                    Assert.Equal("LeakyMod", entry.GetProperty("assembly").GetString());
                    Assert.True(entry.GetProperty("sweeps").GetInt32() >= 2);
                }

                // 3. Free the leaked handle -> next sweep collects the retired ALC cleanly.
                s_leakedHandle.Free();
                s_leakedHandle = default;
                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());

                using (JsonDocument afterFreeDiag = ReadDiagnostics(api, genV2))
                {
                    Assert.Equal(0, afterFreeDiag.RootElement.GetProperty("pendingCount").GetInt32());
                }
            });
        }
        finally
        {
            if (s_leakedHandle.IsAllocated)
            {
                s_leakedHandle.Free();
            }
            TryDelete(tempDir);
        }
    }

    [Fact]
    public void Stress100PlayModeCyclesAnd30FullReloadCyclesLeaveZeroLeakedContexts()
    {
        const string source = """
            using System.Collections.Generic;
            using Plasma;

            [AutoStaticsCleanup]
            public sealed partial class StressStatics
            {
                public static int Counter = 0;
                public static readonly List<int> LogList = new();

                [OnEnteringPlayMode]
                public static void OnEnter()
                {
                    if (Counter != 0 || LogList.Count != 0)
                        throw new System.InvalidOperationException($"Dirty statics on enter: Counter={Counter}, Count={LogList.Count}");
                    Counter = 42;
                    LogList.Add(1);
                }
            }
            """;

        string tempDir = CreateTempDir();
        try
        {
            string dll = CompileToDisk(source, tempDir, "StressMod");
            WithHost((api, lifecycle, genV2) =>
            {
                ulong gen = LoadGeneration(api, dll);
                CSharpBuffer errorsBuf = default;
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyCodeInitializing(gen, &errorsBuf));

                // Warm up JIT once.
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.EnteringPlayMode, &errorsBuf));
                Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.ExitingPlayMode, &errorsBuf));

                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 100; ++i)
                {
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.EnteringPlayMode, &errorsBuf));
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(gen, (uint)ScriptPlayModeTransition.ExitingPlayMode, &errorsBuf));
                }
                sw.Stop();
                double avgMsPerTransition = sw.Elapsed.TotalMilliseconds / 200.0;
                Assert.True(avgMsPerTransition < 5.0, $"Expected fast Play-mode static reset, got {avgMsPerTransition:F3} ms/transition");

                Assert.Equal(CSharpStatus.Success, genV2->Retire(gen));

                // 30 full load/init/play/deinit/retire cycles.
                for (int cycle = 0; cycle < 30; ++cycle)
                {
                    ulong cycleGen = LoadGeneration(api, dll);
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyCodeInitializing(cycleGen, &errorsBuf));
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(cycleGen, (uint)ScriptPlayModeTransition.EnteringPlayMode, &errorsBuf));
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyPlayMode(cycleGen, (uint)ScriptPlayModeTransition.ExitingPlayMode, &errorsBuf));
                    Assert.Equal(CSharpStatus.Success, lifecycle->NotifyCodeDeinitializing(cycleGen, &errorsBuf));
                    Assert.Equal(CSharpStatus.Success, genV2->Retire(cycleGen));
                    if ((cycle & 7) == 7)
                    {
                        Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                    }
                }

                Assert.Equal(CSharpStatus.Success, genV2->SweepNow());
                using JsonDocument diag = ReadDiagnostics(api, genV2);
                Assert.Equal(0, diag.RootElement.GetProperty("pendingCount").GetInt32());
                Assert.Equal(0, diag.RootElement.GetProperty("activeGenerations").GetInt32());
            });
        }
        finally
        {
            TryDelete(tempDir);
        }
    }

    private delegate void HostBody(ManagedApiV1 api, LifecycleApiV1* lifecycle, GenerationApiV2* genV2);

    private static void WithHost(HostBody body)
    {
        var nativeApi = new NativeApiV1
        {
            Size = (uint)sizeof(NativeApiV1),
            Version = 1,
            PointerSize = (uint)sizeof(void*),
            ValueLayoutVersion = 2,
            Log = &CapturingLog,
            ValidateObject = &ValidateObjectOk,
            InvokeReflected = &InvokeReflectedUnsupported,
            ReleaseNativeValue = &ReleaseNativeValueOk,
            QueryExtension = &QueryExtensionUnsupported,
        };

        var managedApi = new ManagedApiV1 { Size = (uint)sizeof(ManagedApiV1) };
        delegate* unmanaged[Cdecl]<NativeApiV1*, ManagedApiV1*, CSharpStatus> initialize = &Bootstrap.Initialize;
        Assert.Equal(CSharpStatus.Success, initialize(&nativeApi, &managedApi));
        try
        {
            void* lifecyclePtr = null;
            Assert.Equal(CSharpStatus.Success, QueryManagedExtension(managedApi, "Plasma.Lifecycle", 1, &lifecyclePtr));
            Assert.True(lifecyclePtr != null);

            void* genV2Ptr = null;
            Assert.Equal(CSharpStatus.Success, QueryManagedExtension(managedApi, "Plasma.Generation", 2, &genV2Ptr));
            Assert.True(genV2Ptr != null);

            body(managedApi, (LifecycleApiV1*)lifecyclePtr, (GenerationApiV2*)genV2Ptr);
        }
        finally
        {
            Assert.Equal(CSharpStatus.Success, managedApi.Shutdown());
        }
    }

    private static CSharpStatus QueryManagedExtension(ManagedApiV1 api, string name, uint minVersion, void** outApi)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* ptr = bytes)
        {
            var span = new CSharpUtf8Span { Data = ptr, Length = (uint)bytes.Length };
            return api.QueryExtension(span, minVersion, outApi);
        }
    }

    private static ulong LoadGeneration(ManagedApiV1 api, string dllPath)
    {
        CSharpStatus status = TryLoadGeneration(api, dllPath, out ulong gen);
        Assert.True(status == CSharpStatus.Success, $"LoadGeneration failed with {status}: {ReadLastError(api)}");
        Assert.NotEqual(0UL, gen);
        return gen;
    }

    private static CSharpStatus TryLoadGeneration(ManagedApiV1 api, string dllPath, out ulong gen)
    {
        gen = 0;
        byte[] bytes = Encoding.UTF8.GetBytes(dllPath);
        fixed (byte* ptr = bytes)
        fixed (ulong* outGen = &gen)
        {
            var desc = new CSharpGenerationLoadDesc
            {
                Size = (uint)sizeof(CSharpGenerationLoadDesc),
                Version = 1,
                Flags = 0,
                AssemblyPath = new CSharpUtf8Span { Data = ptr, Length = (uint)bytes.Length },
            };
            return api.LoadGeneration(&desc, outGen);
        }
    }

    private static string ReadLastError(ManagedApiV1 api)
    {
        CSharpBuffer buf = default;
        if (api.GetLastError(&buf) != CSharpStatus.Success || buf.Data is null)
        {
            return string.Empty;
        }
        try
        {
            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(buf.Data, checked((int)buf.Size)));
        }
        finally
        {
            api.FreeBuffer(&buf);
        }
    }

    private static JsonDocument ReadDiagnostics(ManagedApiV1 api, GenerationApiV2* genV2)
    {
        CSharpBuffer buf = default;
        Assert.Equal(CSharpStatus.Success, genV2->GetDiagnostics(&buf));
        Assert.True(buf.Data != null);
        try
        {
            string json = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(buf.Data, checked((int)buf.Size)));
            return JsonDocument.Parse(json);
        }
        finally
        {
            api.FreeBuffer(&buf);
        }
    }

    private static string CompileToDisk(string source, string outputDir, string assemblyName)
    {
        Directory.CreateDirectory(outputDir);
        string[] trustedAssemblies =
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator);

        IEnumerable<MetadataReference> references = trustedAssemblies
            .Select(static path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ComponentScript).Assembly.Location));

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            new[]
            {
                CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)),
                CSharpSyntaxTree.ParseText(
                    "namespace Plasma.LifecycleFixture { [Plasma.PlasmaScript] public sealed partial class FixtureScript : Plasma.ComponentScript { } }",
                    new CSharpParseOptions(LanguageVersion.Latest)),
            },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new ScriptDescriptorGenerator(),
            new LifecycleManagementGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> genDiags);
        Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);

        string dllPath = Path.Combine(outputDir, assemblyName + ".dll");
        Microsoft.CodeAnalysis.Emit.EmitResult emit = updated.Emit(dllPath);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return dllPath;
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), "PlasmaLifecycleHostTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus CapturingLog(CSharpLogLevel level, CSharpUtf8Span message)
    {
        string text = message.Data is null || message.Length == 0
            ? string.Empty
            : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(message.Data, checked((int)message.Length)));
        if (text.StartsWith("TRACE:", StringComparison.Ordinal))
        {
            s_traces.Add(text["TRACE:".Length..]);
        }
        else if (level == CSharpLogLevel.Error)
        {
            s_errors.Add(text);
        }
        return CSharpStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus ValidateObjectOk(CSharpObjectHandle obj, uint expectedKind) => CSharpStatus.Success;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus InvokeReflectedUnsupported(ulong id, CSharpObjectHandle target, CSharpValue* args, uint count, CSharpValue* result) => CSharpStatus.Unsupported;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus ReleaseNativeValueOk(CSharpValue* value) => CSharpStatus.Success;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus QueryExtensionUnsupported(CSharpUtf8Span name, uint minVersion, void** outApi) => CSharpStatus.Unsupported;
}
