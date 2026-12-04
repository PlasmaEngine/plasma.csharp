using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Plasma.Engine.Generator;

namespace Plasma.ManagedTests;

public sealed class LifecycleGeneratorTests
{
    [Fact]
    public void AutoStaticsCleanupResetsFieldsPropertiesEventsCollectionsAndDisposables()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Plasma;

            public sealed class TrackedDisposable : IDisposable
            {
                public static int DisposeCalls;
                public void Dispose() => DisposeCalls++;
            }

            [AutoStaticsCleanup]
            public sealed partial class GameCounters
            {
                public static int Score = 100;
                public static string Label = "initial";
                public static int AutoProp { get; set; } = 7;
                public static int PrivateSetProp { get; private set; } = 42;
                public static event Action? OnChanged;
                public static readonly List<int> Items = new() { 1, 2 };
                public static readonly Dictionary<string, int> Map = new() { ["a"] = 1 };
                public static TrackedDisposable? Handle = new TrackedDisposable();
                [NoAutoStaticsCleanup] public static int Preserved = 999;
                public const int Constant = 5;

                public static void Mutate()
                {
                    Score = 500;
                    Label = "dirty";
                    AutoProp = 123;
                    PrivateSetProp = 456;
                    OnChanged += () => { };
                    Items.Add(3);
                    Map["b"] = 2;
                    Preserved = 1234;
                }

                public static bool HasSubscribers() => OnChanged is not null;
            }
            """;

        (Assembly assembly, AssemblyLoadContext alc, ImmutableArray<Diagnostic> genDiags) = CompileAndLoad(source);
        try
        {
            Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);

            Type counters = assembly.GetType("GameCounters", throwOnError: true)!;
            Type disposable = assembly.GetType("TrackedDisposable", throwOnError: true)!;

            counters.GetMethod("Mutate")!.Invoke(null, null);
            Assert.Equal(500, counters.GetField("Score")!.GetValue(null));
            Assert.Equal("dirty", counters.GetField("Label")!.GetValue(null));
            Assert.Equal(123, counters.GetProperty("AutoProp")!.GetValue(null));
            Assert.Equal(456, counters.GetProperty("PrivateSetProp")!.GetValue(null));
            Assert.True((bool)counters.GetMethod("HasSubscribers")!.Invoke(null, null)!);
            Assert.Equal(1234, counters.GetField("Preserved")!.GetValue(null));

            IScriptLifecycleProvider provider = CreateProvider(assembly);
            ScriptStaticCleanupDescriptor descriptor = Assert.Single(provider.GetStaticCleanups());
            Assert.Equal(AutoStaticsCleanupTiming.EnterAndExit, descriptor.Timing);

            descriptor.Reset();

            Assert.Equal(100, counters.GetField("Score")!.GetValue(null));
            Assert.Equal("initial", counters.GetField("Label")!.GetValue(null));
            Assert.Equal(7, counters.GetProperty("AutoProp")!.GetValue(null));
            Assert.Equal(42, counters.GetProperty("PrivateSetProp")!.GetValue(null));
            Assert.False((bool)counters.GetMethod("HasSubscribers")!.Invoke(null, null)!);
            Assert.Empty((System.Collections.ICollection)counters.GetField("Items")!.GetValue(null)!);
            Assert.Empty((System.Collections.ICollection)counters.GetField("Map")!.GetValue(null)!);
            Assert.Equal(1, disposable.GetField("DisposeCalls")!.GetValue(null));
            Assert.Equal(1234, counters.GetField("Preserved")!.GetValue(null));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void MemberLevelAutoStaticsCleanupResetsOnlyAnnotatedMembersAndHonorsTiming()
    {
        const string source = """
            using Plasma;

            public sealed partial class MixedStatics
            {
                [AutoStaticsCleanup(Timing = AutoStaticsCleanupTiming.OnEnterPlayMode)]
                public static int ResetOnEnter = 10;

                [AutoStaticsCleanup(Timing = AutoStaticsCleanupTiming.OnExitPlayMode)]
                public static int ResetOnExit = 20;

                public static int Untouched = 30;
            }
            """;

        (Assembly assembly, AssemblyLoadContext alc, ImmutableArray<Diagnostic> genDiags) = CompileAndLoad(source);
        try
        {
            Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);
            Type mixed = assembly.GetType("MixedStatics", throwOnError: true)!;
            mixed.GetField("ResetOnEnter")!.SetValue(null, 99);
            mixed.GetField("ResetOnExit")!.SetValue(null, 88);
            mixed.GetField("Untouched")!.SetValue(null, 77);

            IScriptLifecycleProvider provider = CreateProvider(assembly);
            IReadOnlyList<ScriptStaticCleanupDescriptor> cleanups = provider.GetStaticCleanups();
            Assert.Equal(2, cleanups.Count);

            cleanups.Single(c => c.Timing == AutoStaticsCleanupTiming.OnEnterPlayMode).Reset();
            Assert.Equal(10, mixed.GetField("ResetOnEnter")!.GetValue(null));
            Assert.Equal(88, mixed.GetField("ResetOnExit")!.GetValue(null));
            Assert.Equal(77, mixed.GetField("Untouched")!.GetValue(null));

            cleanups.Single(c => c.Timing == AutoStaticsCleanupTiming.OnExitPlayMode).Reset();
            Assert.Equal(20, mixed.GetField("ResetOnExit")!.GetValue(null));
            Assert.Equal(77, mixed.GetField("Untouched")!.GetValue(null));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void AssemblyLevelAutoStaticsCleanupAppliesToPartialTypesAndHonorsOptOut()
    {
        const string source = """
            using Plasma;

            [assembly: AutoStaticsCleanup]

            public sealed partial class IncludedType
            {
                public static int Counter = 5;
            }

            [NoAutoStaticsCleanup]
            public sealed partial class ExcludedType
            {
                public static int Counter = 5;
            }

            public sealed class NonPartialIgnored
            {
                public static int Counter = 5;
            }
            """;

        (Assembly assembly, AssemblyLoadContext alc, ImmutableArray<Diagnostic> genDiags) = CompileAndLoad(source);
        try
        {
            Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);

            Type included = assembly.GetType("IncludedType", throwOnError: true)!;
            Type excluded = assembly.GetType("ExcludedType", throwOnError: true)!;
            Type nonPartial = assembly.GetType("NonPartialIgnored", throwOnError: true)!;

            included.GetField("Counter")!.SetValue(null, 99);
            excluded.GetField("Counter")!.SetValue(null, 99);
            nonPartial.GetField("Counter")!.SetValue(null, 99);

            IScriptLifecycleProvider provider = CreateProvider(assembly);
            ScriptStaticCleanupDescriptor cleanup = Assert.Single(provider.GetStaticCleanups());
            Assert.Equal("IncludedType", cleanup.TypeName);
            cleanup.Reset();

            Assert.Equal(5, included.GetField("Counter")!.GetValue(null));
            Assert.Equal(99, excluded.GetField("Counter")!.GetValue(null));
            Assert.Equal(99, nonPartial.GetField("Counter")!.GetValue(null));
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void SupportsNestedPartialTypesAndPrivateAndPublicLifecycleHooks()
    {
        const string source = """
            using System.Collections.Generic;
            using Plasma;

            public static partial class Outer
            {
                [AutoStaticsCleanup]
                public sealed partial class Inner
                {
                    public static int Value = 3;
                    public static readonly List<string> Events = new();

                    [OnCodeLoaded(Order = -10)]
                    private static void PrivateLoaded() => Events.Add("Loaded:-10");

                    [OnCodeInitializing(Order = 5)]
                    internal static void Init() => Events.Add("Init:5");

                    [OnEnteringPlayMode]
                    public static void EnterPlay() => Events.Add("EnterPlay");

                    [OnExitingPlayMode]
                    private static void ExitPlay() => Events.Add("ExitPlay");

                    [OnCodeDeinitializing]
                    public static void Deinit() => Events.Add("Deinit");

                    [OnCodeUnloading]
                    private static void Unload() => Events.Add("Unload");
                }
            }

            public static class NonPartialPublicHooks
            {
                [OnCodeLoaded(Order = 10)]
                public static void Loaded() => Outer.Inner.Events.Add("Loaded:10");
            }
            """;

        (Assembly assembly, AssemblyLoadContext alc, ImmutableArray<Diagnostic> genDiags) = CompileAndLoad(source);
        try
        {
            Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);

            IScriptLifecycleProvider provider = CreateProvider(assembly);
            IReadOnlyList<ScriptLifecycleHookDescriptor> hooks = provider.GetHooks();
            Assert.Equal(7, hooks.Count);

            foreach (ScriptLifecycleHookDescriptor hook in hooks.Where(h => h.Stage == ScriptLifecycleStage.CodeLoaded).OrderBy(h => h.Order))
            {
                hook.Invoke();
            }

            Type inner = assembly.GetType("Outer+Inner", throwOnError: true)!;
            var events = (List<string>)inner.GetField("Events")!.GetValue(null)!;
            Assert.Equal(["Loaded:-10", "Loaded:10"], events);

            inner.GetField("Value")!.SetValue(null, 42);
            Assert.Single(provider.GetStaticCleanups()).Reset();
            Assert.Equal(3, inner.GetField("Value")!.GetValue(null));
            Assert.Empty(events);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void ReportsAllLifecycleDiagnosticsPLCS030ThroughPLCS037()
    {
        const string source = """
            using Plasma;

            [assembly: AutoStaticsCleanup]

            public sealed class OpaqueBox { public int X; }

            [AutoStaticsCleanup]
            public sealed class NonPartialCleanup
            {
                public static int A = 1;
            }

            [AutoStaticsCleanup]
            public sealed partial class GenericCleanup<T>
            {
                public static int A = 1;
            }

            public sealed partial class MemberErrors
            {
                [AutoStaticsCleanup]
                public int InstanceField = 1;

                [AutoStaticsCleanup]
                public static readonly OpaqueBox Opaque = new();

                [AutoStaticsCleanup, NoAutoStaticsCleanup]
                public static int Conflicted = 5;
            }

            public sealed class SkippedNonPartialUnderAssembly
            {
                public static int Counter = 1;
            }

            public sealed class HookErrors
            {
                [OnCodeLoaded]
                public void InstanceHook() { }

                [OnCodeLoaded]
                public static int NonVoidHook() => 1;

                [OnCodeLoaded]
                public static void ParamHook(int x) { }

                [OnCodeLoaded]
                public static void GenericHook<T>() { }

                [OnCodeLoaded]
                public static async void AsyncVoidHook() { await System.Threading.Tasks.Task.Yield(); }

                [OnCodeLoaded]
                private static void PrivateOnNonPartial() { }
            }

            public sealed class GenericHookHost<T>
            {
                [OnCodeLoaded]
                public static void HookOnGenericType() { }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new LifecycleManagementGenerator());
        driver = driver.RunGenerators(compilation);
        Diagnostic[] diagnostics = driver.GetRunResult().Diagnostics.ToArray();

        Assert.Contains(diagnostics, d => d.Id == "PLCS030" && d.GetMessage().Contains("NonPartialCleanup"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS031" && d.GetMessage().Contains("GenericCleanup"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS032" && d.GetMessage().Contains("InstanceField"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS033" && d.Severity == DiagnosticSeverity.Warning && d.GetMessage().Contains("Opaque"));
        Assert.Equal(5, diagnostics.Count(d => d.Id == "PLCS034"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS035" && d.GetMessage().Contains("PrivateOnNonPartial"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS035" && d.GetMessage().Contains("HookOnGenericType"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS036" && d.Severity == DiagnosticSeverity.Warning && d.GetMessage().Contains("Conflicted"));
        Assert.Contains(diagnostics, d => d.Id == "PLCS037" && d.Severity == DiagnosticSeverity.Warning && d.GetMessage().Contains("SkippedNonPartialUnderAssembly"));
    }

    private static IScriptLifecycleProvider CreateProvider(Assembly assembly)
    {
        Type providerType = Assert.Single(
            assembly.GetTypes(),
            t => !t.IsAbstract && typeof(IScriptLifecycleProvider).IsAssignableFrom(t));
        return (IScriptLifecycleProvider)Activator.CreateInstance(providerType)!;
    }

    private static (Assembly Assembly, AssemblyLoadContext Alc, ImmutableArray<Diagnostic> GeneratorDiagnostics) CompileAndLoad(string source)
    {
        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new LifecycleManagementGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> genDiags);

        Diagnostic[] compileErrors = updated.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        Assert.Empty(compileErrors);

        using var peStream = new MemoryStream();
        Microsoft.CodeAnalysis.Emit.EmitResult emitResult = updated.Emit(peStream);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
        peStream.Position = 0;

        var alc = new AssemblyLoadContext("LifecycleGeneratorTestAlc", isCollectible: true);
        Assembly assembly = alc.LoadFromStream(peStream);
        return (assembly, alc, genDiags);
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        string[] trustedAssemblies =
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator);

        IEnumerable<MetadataReference> references = trustedAssemblies
            .Select(static path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ComponentScript).Assembly.Location));

        return CSharpCompilation.Create(
            "LifecycleGenTest_" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
