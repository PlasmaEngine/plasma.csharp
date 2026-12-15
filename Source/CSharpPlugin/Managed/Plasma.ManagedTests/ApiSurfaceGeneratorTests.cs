using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Plasma.Engine.Generator;

namespace Plasma.ManagedTests;

/// <summary>Generator output for the 1.7.0 API surface: script functions, typed asset fields, and the
/// binding additions (list properties, Mat3/Mat4/Uuid values, typed messages).</summary>
public sealed class ApiSurfaceGeneratorTests
{
    [Fact]
    public void ScriptFunctionsGenerateCallableDescriptors()
    {
        (string generated, ImmutableArray<Diagnostic> diagnostics) = RunScriptGenerator("""
            using Plasma;
            [PlasmaScript] public sealed partial class Door : ComponentScript
            {
                [ScriptFunction] public void Open() { }
                [ScriptFunction(Name = "Push")] private float Shove(Vec3 direction, int strength, GameObject by) => strength;
            }
            """);

        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("Functions = global::Plasma.ScriptTypeDescriptor.Freeze(", generated);
        Assert.Contains("\"Open\", typeof(void)", generated);
        Assert.Contains("\"Push\", typeof(float)", generated);
        Assert.Contains("new(\"direction\", typeof(global::Plasma.Vec3))", generated);
        Assert.Contains("__PlasmaInvokeFunction_", generated);

        ulong id = StableId.ScriptFunction("Door", "Push");
        Assert.Contains(id.ToString("X16"), generated);
        Assert.True(id >= 1UL << 63);
    }

    [Theory]
    [InlineData("[ScriptFunction] public static void Ping() { }", "PLCS040")]
    [InlineData("[ScriptFunction] public void Ping(ref int value) { }", "PLCS040")]
    [InlineData("[ScriptFunction] public void Ping<T>() { }", "PLCS040")]
    [InlineData("[ScriptFunction] public void Ping(System.Collections.Generic.List<int> values) { }", "PLCS040")]
    [InlineData("[ScriptFunction] public System.Threading.Tasks.Task Ping() => System.Threading.Tasks.Task.CompletedTask;", "PLCS040")]
    [InlineData("[ScriptFunction] public void Ping() { } [ScriptFunction(Name = \"Ping\")] public void Pong() { }", "PLCS041")]
    [InlineData("[ScriptFunction(Name = \"Update\")] public void Tick() { }", "PLCS042")]
    public void InvalidScriptFunctionsAreReported(string member, string expectedId)
    {
        (_, ImmutableArray<Diagnostic> diagnostics) = RunScriptGenerator($$"""
            using Plasma;
            [PlasmaScript] public sealed partial class Bell : ComponentScript
            {
                {{member}}
            }
            """);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == expectedId);
    }

    [Fact]
    public void InheritedScriptFunctionsAreNotCapturedByDerivedOverloads()
    {
        const string source = """
            using Plasma;
            public abstract class Base : ComponentScript
            {
                public int Calls;
                [ScriptFunction] public int Foo(int value) { Calls += 1; return value; }
            }
            [PlasmaScript] public sealed partial class Derived : Base
            {
                public int DerivedCalls;
                public long Foo(long value) { DerivedCalls += 1; return value; }
                [ScriptFunction] public int arguments(int __value) => __value;
            }
            """;

        (string generated, ImmutableArray<Diagnostic> diagnostics) = RunScriptGenerator(source);

        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Contains("base.@Foo(", generated);
        Assert.Contains("this.@arguments(", generated);
    }

    [Fact]
    public void ExplicitInterfaceImplementationsAreRejected()
    {
        (_, ImmutableArray<Diagnostic> diagnostics) = RunScriptGenerator("""
            using Plasma;
            public interface IBell { void Ring(); }
            [PlasmaScript] public sealed partial class Bell : ComponentScript, IBell
            {
                [ScriptFunction] void IBell.Ring() { }
            }
            """);

        Assert.Contains(diagnostics, static diagnostic => diagnostic.Id == "PLCS040");
    }

    [Fact]
    public void TypedAssetFieldsAreExposedAsAssetPaths()
    {
        (string generated, ImmutableArray<Diagnostic> diagnostics) = RunScriptGenerator("""
            using Plasma;
            [PlasmaScript] public sealed partial class Spawner : ComponentScript
            {
                [Expose] public PrefabAsset Projectile;
                [Expose] public MaterialAsset Skin { get; set; }
            }
            """);

        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Severity != DiagnosticSeverity.Hidden);
        Assert.Contains("[\"Asset\"] = \"CompatibleAsset_Prefab\"", generated);
        Assert.Contains("[\"Asset\"] = \"CompatibleAsset_Material\"", generated);
        Assert.Contains("new global::Plasma.PrefabAsset(", generated);
    }

    [Fact]
    public void BindingsCoverListsMatricesAndTypedMessages()
    {
        const string manifest = """
            {
              "manifestVersion": 1, "canonicalIdentityVersion": 1, "schemaHash": "0000000000000001",
              "types": [
                { "id": "0000000000000001", "canonicalIdentity": "type:plComponent", "nativeName": "plComponent", "pluginName": "Core",
                  "parentNativeName": "", "scriptExtensionName": "", "flags": 8, "variantType": 0, "typeVersion": 1, "typeSize": 1,
                  "canAllocate": false, "hidden": false, "excludedFromScript": false, "attributes": [] },
                { "id": "0000000000000002", "canonicalIdentity": "type:plTestPathComponent", "nativeName": "plTestPathComponent", "pluginName": "Test",
                  "parentNativeName": "plComponent", "scriptExtensionName": "", "flags": 8, "variantType": 0, "typeVersion": 1, "typeSize": 1,
                  "canAllocate": true, "hidden": false, "excludedFromScript": false, "attributes": [] },
                { "id": "0000000000000003", "canonicalIdentity": "type:plMsgTestImpulse", "nativeName": "plMsgTestImpulse", "pluginName": "Test",
                  "parentNativeName": "plMessage", "scriptExtensionName": "", "flags": 8, "variantType": 0, "typeVersion": 1, "typeSize": 1,
                  "canAllocate": true, "hidden": false, "excludedFromScript": false, "attributes": [] }
              ],
              "properties": [
                { "id": "0000000000000010", "canonicalIdentity": "property:points",
                  "declaringTypeId": "0000000000000002", "declaringTypeName": "plTestPathComponent",
                  "nativeName": "Points", "category": 3, "flags": 1,
                  "valueTypeId": "0000000000000000", "valueTypeName": "float",
                  "hasDefaultValue": false, "attributes": [] },
                { "id": "0000000000000011", "canonicalIdentity": "property:basis",
                  "declaringTypeId": "0000000000000002", "declaringTypeName": "plTestPathComponent",
                  "nativeName": "Basis", "category": 1, "flags": 1,
                  "valueTypeId": "0000000000000000", "valueTypeName": "plMat3",
                  "hasDefaultValue": false, "attributes": [] },
                { "id": "0000000000000012", "canonicalIdentity": "property:impulse",
                  "declaringTypeId": "0000000000000003", "declaringTypeName": "plMsgTestImpulse",
                  "nativeName": "Impulse", "category": 1, "flags": 1,
                  "valueTypeId": "0000000000000000", "valueTypeName": "plVec3",
                  "hasDefaultValue": false, "attributes": [] }
              ],
              "functions": [],
              "messages": [
                { "id": "0000000000000030", "canonicalIdentity": "message:impulse",
                  "typeId": "0000000000000003", "typeName": "plMsgTestImpulse",
                  "parentTypeId": "0000000000000000", "parentTypeName": "plMessage",
                  "properties": ["0000000000000012"], "writableProperties": ["0000000000000012"] }
              ],
              "diagnostics": []
            }
            """;

        CSharpCompilation compilation = CreateCompilation(string.Empty);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new BindingManifestGenerator().AsSourceGenerator() },
            new AdditionalText[] { new InMemoryAdditionalText("PlasmaBindings.json", manifest) },
            (CSharpParseOptions)compilation.SyntaxTrees.Single().Options);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out Compilation generated, out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.DoesNotContain(generatorDiagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(generated.GetDiagnostics(), static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        string source = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(static tree => tree.GetText().ToString()));
        Assert.Contains("global::Plasma.Mat3", source);
        Assert.Contains("Points", source);
        Assert.Contains("global::Plasma.INativeMessage", source);
        Assert.Contains("WriteNative(ref global::Plasma.MessageWriter writer)", source);
    }

    private static (string Generated, ImmutableArray<Diagnostic> Diagnostics) RunScriptGenerator(string source)
    {
        CSharpCompilation compilation = CreateCompilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ScriptDescriptorGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out Compilation generated, out ImmutableArray<Diagnostic> generatorDiagnostics);

        GeneratorDriverRunResult result = driver.GetRunResult();
        string text = string.Join("\n", result.GeneratedTrees.Select(static tree => tree.GetText().ToString()));
        ImmutableArray<Diagnostic> all = generatorDiagnostics.AddRange(
            result.GeneratedTrees.Length == 0
                ? ImmutableArray<Diagnostic>.Empty
                : generated.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToImmutableArray());
        return (text, all);
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator);
        IEnumerable<MetadataReference> references = trustedAssemblies
            .Select(static path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(ComponentScript).Assembly.Location));

        return CSharpCompilation.Create(
            "ApiSurfaceTest",
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;
        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(content);
    }
}
