using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Plasma.EditorApi;
using Plasma.EditorHost;
using Xunit;

namespace Plasma.EditorApi.Tests;

public unsafe class EditorScriptingTests : IDisposable
{
    private static readonly List<string> s_logs = [];
    private static readonly List<string> s_diagnostics = [];
    private static readonly List<(string ActionId, ulong Token)> s_menuActions = [];
    private static readonly List<(string PanelId, ulong Token)> s_panels = [];
    private static readonly List<(string ExtId, uint Kind, ulong Token)> s_inspectors = [];
    private static readonly List<(string ExtId, ulong Token)> s_metaStates = [];
    private static readonly List<(string CheckId, ulong Token)> s_checks = [];
    private static readonly List<(string HookId, ulong Token)> s_importHooks = [];
    private static readonly List<(string Label, ulong FixToken)> s_checkFixes = [];
    private static readonly List<string> s_uiCalls = [];
    private static readonly List<string> s_txLog = [];
    private static bool s_drawDefaultCalled;
    private static uint s_pressedButton;
    private static string s_excludedProp = string.Empty;
    private static (string Prop, PropertyVisibility Vis, string Label) s_lastMetaState;

    private static NativeApiV1 s_nativeApi;
    private static DocumentApiV1 s_docApi;
    private static AssetApiV1 s_assetApi;
    private static UiApiV1 s_uiApi;
    private static InspectorApiV1 s_inspectorApi;

    private readonly string _tempDir;

    public EditorScriptingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PlasmaEditorApiTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        ResetStaticState();
    }

    public void Dispose()
    {
        EditorBootstrap.UnloadActiveGeneration();
        EditorNativeBridge.Bind(null);
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private static void ResetStaticState()
    {
        s_logs.Clear();
        s_diagnostics.Clear();
        s_menuActions.Clear();
        s_panels.Clear();
        s_inspectors.Clear();
        s_metaStates.Clear();
        s_checks.Clear();
        s_importHooks.Clear();
        s_checkFixes.Clear();
        s_uiCalls.Clear();
        s_txLog.Clear();
        s_drawDefaultCalled = false;
        s_pressedButton = 0;
        s_excludedProp = string.Empty;
        s_lastMetaState = default;

        s_docApi = new DocumentApiV1
        {
            Size = (uint)sizeof(DocumentApiV1),
            Version = 1,
            StartTransaction = &StubStartTransaction,
            FinishTransaction = &StubFinishTransaction,
            CancelTransaction = &StubCancelTransaction,
        };
        s_assetApi = new AssetApiV1
        {
            Size = (uint)sizeof(AssetApiV1),
            Version = 1,
            CheckAddProblem = &StubCheckAddProblem,
            CheckAddFix = &StubCheckAddFix,
        };
        s_uiApi = new UiApiV1
        {
            Size = (uint)sizeof(UiApiV1),
            Version = 1,
            ShowMessageBox = &StubUiShowMessageBox,
            Section = &StubUiSection,
            Button = &StubUiButton,
            Label = &StubUiLabel,
            Dropdown = &StubUiDropdown,
        };
        s_inspectorApi = new InspectorApiV1
        {
            Size = (uint)sizeof(InspectorApiV1),
            Version = 1,
            DrawDefaultInspector = &StubDrawDefaultInspector,
            ExcludeDefaultProperty = &StubExcludeDefaultProperty,
            SetPropertyMetaState = &StubSetPropertyMetaState,
        };
        s_nativeApi = new NativeApiV1
        {
            Size = (uint)sizeof(NativeApiV1),
            Version = 1,
            PointerSize = (uint)IntPtr.Size,
            ValueLayoutVersion = 1,
            Log = &StubLog,
            ReportDiagnostic = &StubReportDiagnostic,
            QueryExtension = &StubQueryExtension,
            RegisterMenuAction = &StubRegisterMenuAction,
            RegisterPanel = &StubRegisterPanel,
            RegisterInspector = &StubRegisterInspector,
            RegisterPropertyMetaState = &StubRegisterMetaState,
            RegisterProjectCheck = &StubRegisterProjectCheck,
            RegisterImportHook = &StubRegisterImportHook,
        };
    }

    [Fact]
    public void AbiStructSizes_MatchNativeStaticAsserts()
    {
        Assert.Equal(16, sizeof(Utf8Span));
        Assert.Equal(24, sizeof(NativeBuffer));
        Assert.Equal(16, sizeof(EditorHandle));
        Assert.Equal(24, sizeof(EditorScriptValue));
    }

    [Fact]
    public void UndoTransaction_CancelsOnExceptionAndCommitsExplicitly()
    {
        fixed (NativeApiV1* pNative = &s_nativeApi)
        {
            EditorNativeBridge.Bind(pNative);
            var doc = new EditorDocument(new EditorHandle { Id = 1, Generation = 1, Kind = (uint)EditorScriptHandleKind.Document });

            // Explicit commit
            using (var tx = doc.BeginTransaction("CommittedEdit"))
            {
                tx.Commit();
            }
            Assert.Equal(["Start:CommittedEdit", "Finish"], s_txLog);

            // Exception before commit -> automatic Cancel on Dispose
            s_txLog.Clear();
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var tx = doc.BeginTransaction("AbortedEdit");
                throw new InvalidOperationException("Boom");
            }));
            Assert.Equal(["Start:AbortedEdit", "Cancel"], s_txLog);
        }
    }

    [Fact]
    public void Dropdown_ReportsIndexOfChosenText()
    {
        fixed (NativeApiV1* pNative = &s_nativeApi)
        {
            EditorNativeBridge.Bind(pNative);
            var callbacks = new Dictionary<uint, Action<EditorScriptValue>>();
            var chosen = new List<int>();

            new UiBuilder(default, callbacks).Dropdown("Colour", "Red", ["Red", "Green", "Blue"], chosen.Add);
            Assert.Equal(["Dropdown:Colour:Red:[\"Red\",\"Green\",\"Blue\"]"], s_uiCalls);

            var onChosen = Assert.Single(callbacks).Value;
            SendText(onChosen, "Blue");
            SendText(onChosen, "Red");
            SendText(onChosen, "Yellow");
            Assert.Equal<int>([2, 0], chosen);
        }
    }

    [Fact]
    public void TopologicalPackageSort_OrdersDependenciesBeforeConsumers()
    {
        var specs = new List<PackageScriptSpec>
        {
            new("pkg.ui", "1.0.0", "C:/pkg/ui", ["pkg.core"]),
            new("pkg.app", "1.0.0", "C:/pkg/app", ["pkg.ui", "pkg.core"]),
            new("pkg.core", "1.0.0", "C:/pkg/core", []),
        };

        var ordered = EditorBootstrap.SortPackagesTopologically(specs);
        Assert.Equal<string>(["pkg.core", "pkg.ui", "pkg.app"], ordered.Select(p => p.Id));
    }

    [Fact]
    public void MessageBox_UsesTheButtonBitsOfTheEditor()
    {
        fixed (NativeApiV1* pNative = &s_nativeApi)
        {
            EditorNativeBridge.Bind(pNative);

            // plEditorUiMessageButton
            const uint yes = 1u << 4;
            const uint no = 1u << 7;
            const uint cancel = 1u << 14;

            s_pressedButton = no;
            Assert.Equal(MessageBoxButtons.No, EditorContext.ShowMessageBox("Pack", "Replace the texture?", MessageBoxButtons.YesNoCancel));
            Assert.Equal([$"MessageBox:Pack:Replace the texture?:{yes | no | cancel}"], s_uiCalls);

            s_pressedButton = cancel;
            Assert.Equal(MessageBoxButtons.Cancel, EditorContext.ShowMessageBox("Pack", "Go on?", MessageBoxButtons.OkCancel));
        }
    }

    [Fact]
    public void FullExtensionDiscovery_Dispatch_StatePreservation_AndCollectibleUnload()
    {
        string code = """
            using Plasma.EditorApi;

            public static class SampleTools
            {
                public static int MenuCalls;
                public static bool FixApplied;
                public static bool HookRan;
                public static string? LastHeadlessArg;

                [MenuAction("Tools/Sample/Ping", DisplayName = "Ping Sample")]
                public static void Ping()
                {
                    MenuCalls++;
                    EditorLog.Info("Pinged:" + MenuCalls);
                }

                [MenuAction("Tools/Sample/Throw")]
                public static void ThrowBoom() => throw new System.InvalidOperationException("Expected test fault");

                [ProjectCheck("sample.naming", DisplayName = "Sample Naming")]
                public static void CheckNaming(ProjectCheckContext ctx)
                {
                    ctx.AddWarning("Bad name", "test.plAsset").AddFix("Auto-fix", () =>
                    {
                        FixApplied = true;
                        EditorLog.Info("FixRan");
                    });
                }

                [ImportHook(AssetTypes = new[] { "Texture 2D" }, Priority = 10)]
                public static void OnImport(ImportContext ctx)
                {
                    HookRan = true;
                    EditorLog.Info("Imported:" + ctx.SourceFile);
                }

                [PropertyMetaState("plMeshComponent")]
                public static void OnMetaState(PropertyMetaStateContext ctx)
                {
                    ctx.Hide("HiddenProp");
                }

                [HeadlessScript("Sample.Run")]
                public static int RunHeadless(string[] args)
                {
                    LastHeadlessArg = args.Length > 0 ? args[0] : "";
                    EditorLog.Info("Headless:" + LastHeadlessArg);
                    return 0;
                }
            }

            [EditorPanel("SamplePanel", "Sample Panel", Role = DockRole.Right)]
            public sealed class SamplePanel : EditorPanel, IEditorStateful
            {
                private string _filter = "default";

                public override void BuildUi(UiBuilder ui, EditorDocument? activeDocument)
                {
                    ui.Section("Filter:" + _filter);
                    ui.Button("Bump", () =>
                    {
                        _filter = "bumped";
                        EditorLog.Info("PanelClicked");
                    });
                }

                public string? CaptureReloadState() => _filter;
                public void RestoreReloadState(string stateJson) => _filter = stateJson;
            }

            [CustomInspector("plMeshComponent")]
            public sealed class SampleInspector : EditorInspector
            {
                public override void BuildUi(UiBuilder ui, InspectorContext context)
                {
                    ui.Label("Custom Mesh Header");
                    ui.ExcludeDefaultProperty("Materials");
                    ui.DrawDefaultInspector();
                }
            }
            """;

        string dllPath = CompileTestAssembly("TestEditorScripts", code);

        fixed (NativeApiV1* pNative = &s_nativeApi)
        {
            BackendApiV1 backend = default;
            Assert.Equal(EditorScriptStatus.Success, EditorBootstrap.InitializeManaged(pNative, &backend));

            var scope = new EditorHandle { Id = 1, Generation = 1, Kind = (uint)EditorScriptHandleKind.Scope };
            Assert.Equal(EditorScriptStatus.Success, EditorBootstrap.LoadPrebuiltAssemblyForTests(scope, dllPath));

            Assert.Equal(2, s_menuActions.Count);
            Assert.Single(s_panels);
            Assert.Single(s_inspectors);
            Assert.Single(s_metaStates);
            Assert.Single(s_checks);
            Assert.Single(s_importHooks);

            // 1. MenuAction success + exception containment
            var pingAction = s_menuActions.First(a => a.ActionId.EndsWith(".Ping"));
            Assert.Equal(EditorScriptStatus.Success, backend.InvokeMenuAction(null, pingAction.Token, default));
            Assert.Contains("Pinged:1", s_logs);

            var throwAction = s_menuActions.First(a => a.ActionId.EndsWith(".ThrowBoom"));
            Assert.Equal(EditorScriptStatus.ScriptException, backend.InvokeMenuAction(null, throwAction.Token, default));
            Assert.Contains(s_diagnostics, d => d.Contains("Expected test fault"));

            // 2. Panel BuildUi + UI button callback + IEditorStateful capture/restore
            ulong panelToken = s_panels[0].Token;
            var uiSession = new EditorHandle { Id = 10, Generation = 1, Kind = (uint)EditorScriptHandleKind.UiSession };
            Assert.Equal(EditorScriptStatus.Success, backend.BuildPanelUi(null, panelToken, uiSession, default));
            Assert.Contains("Section:Filter:default", s_uiCalls);
            Assert.Contains("Button:Bump:1", s_uiCalls);

            EditorScriptValue clickVal = default;
            Assert.Equal(EditorScriptStatus.Success, backend.InvokeUiCallback(null, panelToken, 1, &clickVal));
            Assert.Contains("PanelClicked", s_logs);

            NativeBuffer stateBuf = default;
            Assert.Equal(EditorScriptStatus.Success, backend.CapturePanelState(null, panelToken, &stateBuf));
            string captured = Encoding.UTF8.GetString(stateBuf.Data, (int)stateBuf.Length);
            Assert.Equal("bumped", captured);
            Assert.Equal(0ul, stateBuf.OwnerToken);

            // 3. Inspector composition (DrawDefaultInspector + ExcludeDefaultProperty) + PropertyMetaState
            var docHandle = new EditorHandle { Id = 2, Generation = 1, Kind = (uint)EditorScriptHandleKind.Document };
            var objHandle = new EditorHandle { Id = 3, Generation = 1, Kind = (uint)EditorScriptHandleKind.Object };
            Assert.Equal(EditorScriptStatus.Success, backend.BuildInspectorUi(null, s_inspectors[0].Token, uiSession, docHandle, objHandle, default));
            Assert.True(s_drawDefaultCalled);
            Assert.Equal("Materials", s_excludedProp);

            var metaHandle = new EditorHandle { Id = 4, Generation = 1, Kind = (uint)EditorScriptHandleKind.PropertyGridContext };
            Assert.Equal(EditorScriptStatus.Success, backend.QueryPropertyMetaState(null, s_metaStates[0].Token, metaHandle, docHandle, objHandle));
            Assert.Equal("HiddenProp", s_lastMetaState.Prop);
            Assert.Equal(PropertyVisibility.Invisible, s_lastMetaState.Vis);

            // 4. ProjectCheck + .AddFix()
            var checkHandle = new EditorHandle { Id = 5, Generation = 1, Kind = (uint)EditorScriptHandleKind.CheckContext };
            Assert.Equal(EditorScriptStatus.Success, backend.RunProjectCheck(null, s_checks[0].Token, checkHandle, default));
            Assert.Single(s_checkFixes);
            Assert.Equal("Auto-fix", s_checkFixes[0].Label);
            Assert.Equal(EditorScriptStatus.Success, backend.ApplyProjectCheckFix(null, s_checkFixes[0].FixToken));
            Assert.Contains("FixRan", s_logs);

            // 5. ImportHook
            byte[] importJson = Encoding.UTF8.GetBytes("""{"sourceFile":"foo.png","assetFile":"foo.plTextureAsset","assetType":"Texture 2D"}""");
            fixed (byte* pImp = importJson)
            {
                var impSpan = new Utf8Span { Data = pImp, Length = (uint)importJson.Length };
                Assert.Equal(EditorScriptStatus.Success, backend.RunImportHook(null, s_importHooks[0].Token, impSpan, docHandle, objHandle));
            }
            Assert.Contains("Imported:foo.png", s_logs);

            // 6. HeadlessScript
            byte[] ep = Encoding.UTF8.GetBytes("Sample.Run");
            byte[] args = Encoding.UTF8.GetBytes("""["--audit"]""");
            fixed (byte* pEp = ep)
            fixed (byte* pArgs = args)
            {
                Assert.Equal(EditorScriptStatus.Success, backend.RunHeadlessScript(null,
                    new Utf8Span { Data = pEp, Length = (uint)ep.Length },
                    new Utf8Span { Data = pArgs, Length = (uint)args.Length }));
            }
            Assert.Contains("Headless:--audit", s_logs);

            // 7. Hot reload cycles + collectible ALC GC unload verification
            RunHotReloadCycles(scope, dllPath);
            int remaining = EditorBootstrap.Retirement.ForceSweepForTests();
            Assert.Equal(0, remaining);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunHotReloadCycles(EditorHandle scope, string dllPath)
    {
        for (int cycle = 0; cycle < 3; ++cycle)
        {
            Assert.Equal(EditorScriptStatus.Success, EditorBootstrap.LoadPrebuiltAssemblyForTests(scope, dllPath));
        }
        EditorBootstrap.UnloadActiveGeneration();
    }

    private string CompileTestAssembly(string assemblyName, string sourceCode)
    {
        var tree = CSharpSyntaxTree.ParseText(sourceCode);
        string coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        MetadataReference[] refs =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Linq.dll")),
            MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Text.Json.dll")),
            MetadataReference.CreateFromFile(typeof(EditorContext).Assembly.Location),
        ];

        var comp = CSharpCompilation.Create(
            assemblyName,
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        string dllPath = Path.Combine(_tempDir, assemblyName + ".dll");
        var res = comp.Emit(dllPath);
        Assert.True(res.Success, string.Join('\n', res.Diagnostics.Select(d => d.ToString())));
        return dllPath;
    }

    // ---- Unmanaged C-ABI stubs ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubLog(EditorScriptLogLevel level, Utf8Span msg)
    {
        s_logs.Add(EditorNativeBridge.ReadSpan(msg));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubReportDiagnostic(DiagnosticDesc* pDesc)
    {
        if (pDesc != null)
            s_diagnostics.Add(EditorNativeBridge.ReadSpan(pDesc->Message));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubQueryExtension(Utf8Span name, uint minVer, void** outPtr)
    {
        string n = EditorNativeBridge.ReadSpan(name);
        if (n == "plasma.editor.document") { *outPtr = Unsafe.AsPointer(ref s_docApi); return EditorScriptStatus.Success; }
        if (n == "plasma.editor.asset") { *outPtr = Unsafe.AsPointer(ref s_assetApi); return EditorScriptStatus.Success; }
        if (n == "plasma.editor.ui") { *outPtr = Unsafe.AsPointer(ref s_uiApi); return EditorScriptStatus.Success; }
        if (n == "plasma.editor.inspector") { *outPtr = Unsafe.AsPointer(ref s_inspectorApi); return EditorScriptStatus.Success; }
        *outPtr = null;
        return EditorScriptStatus.NotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterMenuAction(EditorHandle hScope, MenuActionDesc* pDesc)
    {
        s_menuActions.Add((EditorNativeBridge.ReadSpan(pDesc->ActionId), pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterPanel(EditorHandle hScope, PanelDesc* pDesc)
    {
        s_panels.Add((EditorNativeBridge.ReadSpan(pDesc->PanelId), pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterInspector(EditorHandle hScope, InspectorDesc* pDesc)
    {
        s_inspectors.Add((EditorNativeBridge.ReadSpan(pDesc->ExtensionId), pDesc->Kind, pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterMetaState(EditorHandle hScope, MetaStateDesc* pDesc)
    {
        s_metaStates.Add((EditorNativeBridge.ReadSpan(pDesc->ExtensionId), pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterProjectCheck(EditorHandle hScope, ProjectCheckDesc* pDesc)
    {
        s_checks.Add((EditorNativeBridge.ReadSpan(pDesc->CheckId), pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubRegisterImportHook(EditorHandle hScope, ImportHookDesc* pDesc)
    {
        s_importHooks.Add((EditorNativeBridge.ReadSpan(pDesc->HookId), pDesc->CallbackToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubStartTransaction(EditorHandle hDoc, Utf8Span name)
    {
        s_txLog.Add("Start:" + EditorNativeBridge.ReadSpan(name));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubFinishTransaction(EditorHandle hDoc)
    {
        s_txLog.Add("Finish");
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubCancelTransaction(EditorHandle hDoc)
    {
        s_txLog.Add("Cancel");
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubCheckAddProblem(EditorHandle hCtx, uint sev, Utf8Span msg, Utf8Span asset, Utf8Span file, uint line, uint* outIdx)
    {
        if (outIdx != null) *outIdx = 0;
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubCheckAddFix(EditorHandle hCtx, uint idx, Utf8Span label, ulong fixToken)
    {
        s_checkFixes.Add((EditorNativeBridge.ReadSpan(label), fixToken));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubUiSection(EditorHandle hSession, Utf8Span title, uint color)
    {
        s_uiCalls.Add("Section:" + EditorNativeBridge.ReadSpan(title));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubUiButton(EditorHandle hSession, Utf8Span label, uint cbId, uint style, uint enabled, Utf8Span icon)
    {
        s_uiCalls.Add($"Button:{EditorNativeBridge.ReadSpan(label)}:{cbId}");
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubUiLabel(EditorHandle hSession, Utf8Span text, uint wrapped)
    {
        s_uiCalls.Add("Label:" + EditorNativeBridge.ReadSpan(text));
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubUiDropdown(EditorHandle hSession, Utf8Span label, Utf8Span current, Utf8Span options, uint cbId)
    {
        s_uiCalls.Add($"Dropdown:{EditorNativeBridge.ReadSpan(label)}:{EditorNativeBridge.ReadSpan(current)}:{EditorNativeBridge.ReadSpan(options)}");
        return EditorScriptStatus.Success;
    }

    private static void SendText(Action<EditorScriptValue> callback, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        fixed (byte* pText = utf8)
            callback(new EditorScriptValue { Kind = EditorScriptValueKind.Utf8String, StringData = pText, StringLength = (uint)utf8.Length });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubDrawDefaultInspector(EditorHandle hSession)
    {
        s_drawDefaultCalled = true;
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubUiShowMessageBox(Utf8Span title, Utf8Span message, uint buttons, uint* pResult)
    {
        s_uiCalls.Add($"MessageBox:{EditorNativeBridge.ReadSpan(title)}:{EditorNativeBridge.ReadSpan(message)}:{buttons}");
        *pResult = s_pressedButton;
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubExcludeDefaultProperty(EditorHandle hSession, Utf8Span propName)
    {
        s_excludedProp = EditorNativeBridge.ReadSpan(propName);
        return EditorScriptStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus StubSetPropertyMetaState(EditorHandle hMetaCtx, Utf8Span propName, PropertyVisibility vis, Utf8Span newLabel)
    {
        s_lastMetaState = (EditorNativeBridge.ReadSpan(propName), vis, EditorNativeBridge.ReadSpan(newLabel));
        return EditorScriptStatus.Success;
    }
}
