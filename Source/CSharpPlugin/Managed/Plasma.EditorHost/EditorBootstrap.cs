using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Plasma.EditorApi;

namespace Plasma.EditorHost;

public sealed record PackageScriptSpec(string Id, string Version, string Path, IReadOnlyList<string> Requires);

/// Native C-ABI entry point and generation manager for C# editor scripts inside PlasmaEditor / EditorProcessor.
public static unsafe class EditorBootstrap
{
    private sealed class LoadedGeneration
    {
        public ulong GenerationId;
        public List<EditorScriptLoadContext> LoadContexts = [];
        public Dictionary<ulong, MethodInfo> MenuActions = [];
        public Dictionary<ulong, MethodInfo> AssetContextActions = [];
        public Dictionary<ulong, (Type PanelType, string PanelId)> PanelTypes = [];
        public Dictionary<ulong, EditorPanel> PanelInstances = [];
        public Dictionary<ulong, Dictionary<uint, Action<EditorScriptValue>>> PanelUiCallbacks = [];
        public Dictionary<ulong, Type> InspectorTypes = [];
        public Dictionary<ulong, EditorInspector> InspectorInstances = [];
        public Dictionary<ulong, Dictionary<uint, Action<EditorScriptValue>>> InspectorUiCallbacks = [];
        public Dictionary<ulong, MethodInfo> MetaStateMethods = [];
        public Dictionary<ulong, MethodInfo> ProjectChecks = [];
        public Dictionary<ulong, Action> ProjectCheckFixes = [];
        public Dictionary<ulong, MethodInfo> ImportHooks = [];
        public Dictionary<string, MethodInfo> HeadlessScripts = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly object s_sync = new();
    private static readonly EditorRetirement s_retirement = new();
    private static LoadedGeneration? s_active;
    private static ulong s_nextGenerationId = 1;
    private static ulong s_nextToken = 1;
    private static string s_projectDir = string.Empty;
    private static List<PackageScriptSpec> s_packageSpecs = [];
    private static uint s_lastCompileMs;
    private static bool s_usingBundledCompiler;
    private static byte* s_languageUtf8;
    private static uint s_languageUtf8Len;
    private static byte* s_stateScratch;
    private static uint s_stateScratchCap;

    // Optional override for tests that supply pre-built or explicit compiler path.
    public static string? ExplicitCompilerExeOverride { get; set; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static EditorScriptStatus Initialize(NativeApiV1* pNativeApi, BackendApiV1* out_pBackendApi)
    {
        return InitializeManaged(pNativeApi, out_pBackendApi);
    }

    public static EditorScriptStatus InitializeManaged(NativeApiV1* pNativeApi, BackendApiV1* out_pBackendApi)
    {
        try
        {
            if (pNativeApi == null || out_pBackendApi == null)
                return EditorScriptStatus.InvalidArgument;

            if (pNativeApi->Version != 1 || pNativeApi->PointerSize != (uint)IntPtr.Size || pNativeApi->ValueLayoutVersion != 1)
                return EditorScriptStatus.AbiMismatch;

            EditorNativeBridge.Bind(pNativeApi);

            if (s_languageUtf8 == null)
            {
                byte[] lang = Encoding.UTF8.GetBytes("csharp");
                s_languageUtf8 = (byte*)NativeMemory.Alloc((nuint)lang.Length);
                lang.CopyTo(new Span<byte>(s_languageUtf8, lang.Length));
                s_languageUtf8Len = (uint)lang.Length;
            }

            *out_pBackendApi = new BackendApiV1
            {
                Size = (uint)sizeof(BackendApiV1),
                Version = 1,
                Language = new Utf8Span { Data = s_languageUtf8, Length = s_languageUtf8Len },
                UserData = null,
                OnProjectOpened = &OnProjectOpenedExport,
                OnProjectClosing = &OnProjectClosingExport,
                RequestReload = &RequestReloadExport,
                InvokeMenuAction = &InvokeMenuActionExport,
                InvokeAssetContextAction = &InvokeAssetContextActionExport,
                BuildPanelUi = &BuildPanelUiExport,
                InvokeUiCallback = &InvokeUiCallbackExport,
                CapturePanelState = &CapturePanelStateExport,
                RestorePanelState = &RestorePanelStateExport,
                BuildInspectorUi = &BuildInspectorUiExport,
                QueryPropertyMetaState = &QueryPropertyMetaStateExport,
                RunProjectCheck = &RunProjectCheckExport,
                ApplyProjectCheckFix = &ApplyProjectCheckFixExport,
                RunImportHook = &RunImportHookExport,
                RunHeadlessScript = &RunHeadlessScriptExport,
                GetTelemetry = &GetTelemetryExport,
            };

            EditorLog.Info("C# editor scripting runtime initialized.");
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException("Initialize", ex);
            return EditorScriptStatus.ScriptException;
        }
    }

    public static EditorRetirement Retirement => s_retirement;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus OnProjectOpenedExport(void* userData, EditorHandle hScope, Utf8Span projectDir, Utf8Span packageScriptDirsJson)
    {
        try
        {
            string proj = EditorNativeBridge.ReadSpan(projectDir);
            string pkgJson = EditorNativeBridge.ReadSpan(packageScriptDirsJson);
            return LoadProjectScripts(hScope, proj, ParsePackageSpecs(pkgJson));
        }
        catch (Exception ex)
        {
            ReportException(nameof(OnProjectOpenedExport), ex);
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus OnProjectClosingExport(void* userData, EditorHandle hScope)
    {
        try
        {
            UnloadActiveGeneration();
            lock (s_sync)
            {
                s_projectDir = string.Empty;
                s_packageSpecs = [];
            }
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(OnProjectClosingExport), ex);
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus RequestReloadExport(void* userData, EditorHandle hScope)
    {
        try
        {
            string proj;
            List<PackageScriptSpec> pkgs;
            lock (s_sync)
            {
                proj = s_projectDir;
                pkgs = [.. s_packageSpecs];
            }
            return LoadProjectScripts(hScope, proj, pkgs);
        }
        catch (Exception ex)
        {
            ReportException(nameof(RequestReloadExport), ex);
            return EditorScriptStatus.ScriptException;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EditorScriptStatus LoadProjectScripts(EditorHandle hScope, string projectDir, List<PackageScriptSpec> packageSpecs)
    {
        UnloadActiveGeneration();

        var gen = new LoadedGeneration();
        ulong genId;
        lock (s_sync)
        {
            s_projectDir = projectDir;
            s_packageSpecs = packageSpecs;
            genId = s_nextGenerationId++;
            gen.GenerationId = genId;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "Plasma", "EditorScripts", $"gen-{genId}-{Guid.NewGuid():N}");
        uint totalCompileMs = 0;
        bool anyBundled = false;

        // 1. Compile and load each package's editor-scripts component in topological dependency order (isolated ALC per package).
        var orderedPackages = SortPackagesTopologically(packageSpecs);
        var builtPkgDlls = new List<string>();
        var builtPkgContexts = new List<EditorScriptLoadContext>();

        foreach (var pkg in orderedPackages)
        {
            if (string.IsNullOrEmpty(pkg.Path) || !Directory.Exists(pkg.Path))
                continue;
            if (!Directory.EnumerateFiles(pkg.Path, "*.cs", SearchOption.AllDirectories).Any())
                continue;

            string safeName = SanitizeAssemblyName($"Plasma.PkgEditorScripts.{pkg.Id}");
            string pkgWorkDir = Path.Combine(tempRoot, "pkg-proj", safeName);
            string pkgOutDir = Path.Combine(tempRoot, "pkg-out", safeName);
            string pkgShadowDir = Path.Combine(tempRoot, "pkg-shadow", safeName);

            string csproj = EditorScriptCompiler.EnsureProjectCsproj(
                pkgWorkDir,
                safeName,
                builtPkgDlls,
                useExplicitSourceGlobs: true,
                explicitSourceRoot: pkg.Path);

            CompileResult res = EditorScriptCompiler.CompileProject(csproj, pkgOutDir, safeName, ExplicitCompilerExeOverride);
            totalCompileMs += res.ElapsedMs;
            anyBundled |= res.UsedBundledCompiler;

            if (!res.Success)
            {
                EditorLog.Error($"Failed to compile editor scripts for package '{pkg.Id}':\n{res.RawDiagnostics}");
                continue;
            }

            var alc = new EditorScriptLoadContext(safeName, res.AssemblyPath, pkgShadowDir, builtPkgContexts);
            gen.LoadContexts.Add(alc);
            builtPkgContexts.Add(alc);
            builtPkgDlls.Add(res.AssemblyPath);
            DiscoverAndRegisterAssembly(hScope, gen, alc.MainAssembly);
        }

        // 2. Compile and load <Project>/EditorScripts/ last so it can reference package editor APIs.
        if (!string.IsNullOrEmpty(projectDir))
        {
            string editorScriptsDir = Path.Combine(projectDir, "EditorScripts");
            if (Directory.Exists(editorScriptsDir) &&
                Directory.EnumerateFiles(editorScriptsDir, "*.cs", SearchOption.AllDirectories).Any())
            {
                const string projAsmName = "EditorScripts";
                string csproj = EditorScriptCompiler.EnsureProjectCsproj(editorScriptsDir, projAsmName, builtPkgDlls);
                string outDir = Path.Combine(tempRoot, "proj-out");
                string shadowDir = Path.Combine(tempRoot, "proj-shadow");

                CompileResult res = EditorScriptCompiler.CompileProject(csproj, outDir, projAsmName, ExplicitCompilerExeOverride);
                totalCompileMs += res.ElapsedMs;
                anyBundled |= res.UsedBundledCompiler;

                if (!res.Success)
                {
                    EditorLog.Error($"Failed to compile project EditorScripts:\n{res.RawDiagnostics}");
                    lock (s_sync)
                    {
                        s_lastCompileMs = totalCompileMs;
                        s_usingBundledCompiler = anyBundled;
                        s_active = gen;
                    }
                    return EditorScriptStatus.Failed;
                }

                var alc = new EditorScriptLoadContext(projAsmName, res.AssemblyPath, shadowDir, builtPkgContexts);
                gen.LoadContexts.Add(alc);
                DiscoverAndRegisterAssembly(hScope, gen, alc.MainAssembly);
            }
        }

        lock (s_sync)
        {
            s_lastCompileMs = totalCompileMs;
            s_usingBundledCompiler = anyBundled;
            s_active = gen;
        }

        EditorLog.Info($"Loaded C# editor scripts generation #{genId} ({gen.LoadContexts.Count} assembly(ies), {totalCompileMs} ms).");
        return EditorScriptStatus.Success;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void UnloadActiveGeneration()
    {
        LoadedGeneration? old;
        lock (s_sync)
        {
            old = s_active;
            s_active = null;
        }

        if (old == null)
            return;

        // Clear all managed references to types/instances inside the ALCs before retiring them.
        old.MenuActions.Clear();
        old.AssetContextActions.Clear();
        old.PanelTypes.Clear();
        old.PanelInstances.Clear();
        old.PanelUiCallbacks.Clear();
        old.InspectorTypes.Clear();
        old.InspectorInstances.Clear();
        old.InspectorUiCallbacks.Clear();
        old.MetaStateMethods.Clear();
        old.ProjectChecks.Clear();
        old.ProjectCheckFixes.Clear();
        old.ImportHooks.Clear();
        old.HeadlessScripts.Clear();

        for (int i = old.LoadContexts.Count - 1; i >= 0; --i)
            s_retirement.Retire(old.LoadContexts[i]);
        old.LoadContexts.Clear();
    }

    /// Helper for managed unit tests to load an already-compiled assembly without invoking the compiler CLI.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EditorScriptStatus LoadPrebuiltAssemblyForTests(EditorHandle hScope, string assemblyPath)
    {
        UnloadActiveGeneration();
        var gen = new LoadedGeneration();
        lock (s_sync) { gen.GenerationId = s_nextGenerationId++; }
        string shadow = Path.Combine(Path.GetTempPath(), "Plasma", "EditorScripts", $"test-shadow-{gen.GenerationId}-{Guid.NewGuid():N}");
        var alc = new EditorScriptLoadContext(Path.GetFileNameWithoutExtension(assemblyPath), assemblyPath, shadow);
        gen.LoadContexts.Add(alc);
        DiscoverAndRegisterAssembly(hScope, gen, alc.MainAssembly);
        lock (s_sync) { s_active = gen; }
        return EditorScriptStatus.Success;
    }

    private static ulong NextToken() => Interlocked.Increment(ref s_nextToken);

    private static void DiscoverAndRegisterAssembly(EditorHandle hScope, LoadedGeneration gen, Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            types = rtle.Types.Where(t => t != null).Cast<Type>().ToArray();
        }

        foreach (Type type in types)
        {
            if (type.IsAbstract && !type.IsSealed) // non-static abstract class
                continue;

            // Class-level extensions: [EditorPanel], [CustomInspector], [PropertyEditor], [InspectorHeader], [PropertyRowDecorator]
            if (!type.IsAbstract)
            {
                if (type.GetCustomAttribute<EditorPanelAttribute>() is { } panelAttr && typeof(EditorPanel).IsAssignableFrom(type))
                    RegisterPanel(hScope, gen, type, panelAttr);

                if (type.GetCustomAttribute<CustomInspectorAttribute>() is { } custAttr && typeof(EditorInspector).IsAssignableFrom(type))
                    RegisterInspector(hScope, gen, type, 0, type.FullName ?? type.Name, custAttr.TargetType, string.Empty, string.Empty, custAttr.SuppressDefaultChildren, 24f);

                if (type.GetCustomAttribute<PropertyEditorAttribute>() is { } propAttr && typeof(EditorInspector).IsAssignableFrom(type))
                    RegisterInspector(hScope, gen, type, 1, type.FullName ?? type.Name, propAttr.TargetType, propAttr.PropertyName, string.Empty, false, propAttr.Height);

                if (type.GetCustomAttribute<InspectorHeaderAttribute>() is { } hdrAttr && typeof(EditorInspector).IsAssignableFrom(type))
                    RegisterInspector(hScope, gen, type, 2, type.FullName ?? type.Name, hdrAttr.TargetType, string.Empty, string.Empty, false, 24f);

                if (type.GetCustomAttribute<PropertyRowDecoratorAttribute>() is { } decAttr && typeof(EditorInspector).IsAssignableFrom(type))
                    RegisterInspector(hScope, gen, type, 3, type.FullName ?? type.Name, decAttr.TargetType, decAttr.PropertyName, decAttr.Icon ?? string.Empty, false, 24f);
            }

            // Static method extensions
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                string fullMethodId = $"{type.FullName}.{method.Name}";

                if (method.GetCustomAttribute<MenuActionAttribute>() is { } menuAttr)
                    RegisterMenuAction(hScope, gen, method, fullMethodId, menuAttr);

                if (method.GetCustomAttribute<AssetContextActionAttribute>() is { } assetAttr)
                    RegisterAssetContextAction(hScope, gen, method, fullMethodId, assetAttr);

                if (method.GetCustomAttribute<PropertyMetaStateAttribute>() is { } metaAttr)
                    RegisterMetaState(hScope, gen, method, fullMethodId, metaAttr);

                if (method.GetCustomAttribute<ProjectCheckAttribute>() is { } checkAttr)
                    RegisterProjectCheck(hScope, gen, method, checkAttr);

                if (method.GetCustomAttribute<ImportHookAttribute>() is { } hookAttr)
                    RegisterImportHook(hScope, gen, method, fullMethodId, hookAttr);

                if (method.GetCustomAttribute<HeadlessScriptAttribute>() is { } headlessAttr)
                {
                    string key = !string.IsNullOrWhiteSpace(headlessAttr.Name) ? headlessAttr.Name! : $"{type.Name}.{method.Name}";
                    gen.HeadlessScripts[key] = method;
                    gen.HeadlessScripts[fullMethodId] = method;
                }
                else if (method.IsPublic)
                {
                    // Allow EditorProcessor -runScript Type.Method for any public static method too.
                    gen.HeadlessScripts.TryAdd($"{type.Name}.{method.Name}", method);
                    gen.HeadlessScripts.TryAdd(fullMethodId, method);
                }
            }
        }
    }

    private static void RegisterMenuAction(EditorHandle hScope, LoadedGeneration gen, MethodInfo method, string actionId, MenuActionAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterMenuAction == null)
            return;

        ulong token = NextToken();
        gen.MenuActions[token] = method;
        string displayName = attr.DisplayName ?? attr.MenuPath.Split('/').LastOrDefault() ?? method.Name;

        EditorNativeBridge.WithUtf8(actionId, idSpan =>
            EditorNativeBridge.WithUtf8(displayName, nameSpan =>
                EditorNativeBridge.WithUtf8(attr.Category ?? "EditorScripts", catSpan =>
                    EditorNativeBridge.WithUtf8(attr.MenuPath, pathSpan =>
                        EditorNativeBridge.WithUtf8(attr.Shortcut, scSpan =>
                            EditorNativeBridge.WithUtf8(attr.Icon, iconSpan =>
                            {
                                var desc = new MenuActionDesc
                                {
                                    Size = (uint)sizeof(MenuActionDesc),
                                    ActionId = idSpan,
                                    DisplayName = nameSpan,
                                    Category = catSpan,
                                    MenuPath = pathSpan,
                                    Shortcut = scSpan,
                                    IconPath = iconSpan,
                                    CallbackToken = token,
                                };
                                EditorNativeBridge.Native->RegisterMenuAction(hScope, &desc);
                            }))))));
    }

    private static void RegisterAssetContextAction(EditorHandle hScope, LoadedGeneration gen, MethodInfo method, string actionId, AssetContextActionAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterAssetContextAction == null)
            return;

        ulong token = NextToken();
        gen.AssetContextActions[token] = method;

        EditorNativeBridge.WithUtf8(actionId, idSpan =>
            EditorNativeBridge.WithUtf8(attr.DisplayName, nameSpan =>
                EditorNativeBridge.WithUtf8(attr.AssetTypes, filterSpan =>
                    EditorNativeBridge.WithUtf8(attr.Icon, iconSpan =>
                    {
                        var desc = new AssetContextActionDesc
                        {
                            Size = (uint)sizeof(AssetContextActionDesc),
                            ActionId = idSpan,
                            DisplayName = nameSpan,
                            AssetTypeFilter = filterSpan,
                            IconPath = iconSpan,
                            CallbackToken = token,
                        };
                        EditorNativeBridge.Native->RegisterAssetContextAction(hScope, &desc);
                    }))));
    }

    private static void RegisterPanel(EditorHandle hScope, LoadedGeneration gen, Type panelType, EditorPanelAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterPanel == null)
            return;

        ulong token = NextToken();
        gen.PanelTypes[token] = (panelType, attr.Id);

        EditorNativeBridge.WithUtf8(attr.Id, idSpan =>
            EditorNativeBridge.WithUtf8(attr.Title, titleSpan =>
                EditorNativeBridge.WithUtf8(attr.TabWith, tabSpan =>
                    EditorNativeBridge.WithUtf8(attr.Icon, iconSpan =>
                    {
                        var desc = new PanelDesc
                        {
                            Size = (uint)sizeof(PanelDesc),
                            Role = (uint)attr.Role,
                            PanelId = idSpan,
                            Title = titleSpan,
                            TabWith = tabSpan,
                            IconPath = iconSpan,
                            OpenByDefault = attr.OpenByDefault ? 1u : 0u,
                            CallbackToken = token,
                        };
                        EditorNativeBridge.Native->RegisterPanel(hScope, &desc);
                    }))));
    }

    private static void RegisterInspector(EditorHandle hScope, LoadedGeneration gen, Type inspectorType, uint kind, string extId, string targetType, string targetProp, string icon, bool suppressDefault, float height)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterInspector == null)
            return;

        ulong token = NextToken();
        gen.InspectorTypes[token] = inspectorType;

        EditorNativeBridge.WithUtf8(extId, idSpan =>
            EditorNativeBridge.WithUtf8(targetType, typeSpan =>
                EditorNativeBridge.WithUtf8(targetProp, propSpan =>
                    EditorNativeBridge.WithUtf8(icon, iconSpan =>
                    {
                        var desc = new InspectorDesc
                        {
                            Size = (uint)sizeof(InspectorDesc),
                            Kind = kind,
                            ExtensionId = idSpan,
                            TargetTypeName = typeSpan,
                            TargetPropertyName = propSpan,
                            IconPath = iconSpan,
                            SuppressDefaultChildren = suppressDefault ? 1u : 0u,
                            Height = height,
                            CallbackToken = token,
                        };
                        EditorNativeBridge.Native->RegisterInspector(hScope, &desc);
                    }))));
    }

    private static void RegisterMetaState(EditorHandle hScope, LoadedGeneration gen, MethodInfo method, string extId, PropertyMetaStateAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterPropertyMetaState == null)
            return;

        ulong token = NextToken();
        gen.MetaStateMethods[token] = method;

        EditorNativeBridge.WithUtf8(extId, idSpan =>
            EditorNativeBridge.WithUtf8(attr.TargetType, typeSpan =>
            {
                var desc = new MetaStateDesc
                {
                    Size = (uint)sizeof(MetaStateDesc),
                    ExtensionId = idSpan,
                    TargetTypeName = typeSpan,
                    CallbackToken = token,
                };
                EditorNativeBridge.Native->RegisterPropertyMetaState(hScope, &desc);
            }));
    }

    private static void RegisterProjectCheck(EditorHandle hScope, LoadedGeneration gen, MethodInfo method, ProjectCheckAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterProjectCheck == null)
            return;

        ulong token = NextToken();
        gen.ProjectChecks[token] = method;

        EditorNativeBridge.WithUtf8(attr.CheckId, idSpan =>
            EditorNativeBridge.WithUtf8(attr.DisplayName ?? attr.CheckId, nameSpan =>
                EditorNativeBridge.WithUtf8(attr.Applies, globSpan =>
                {
                    var desc = new ProjectCheckDesc
                    {
                        Size = (uint)sizeof(ProjectCheckDesc),
                        BlockingByDefault = attr.Blocking ? 1u : 0u,
                        CheckId = idSpan,
                        DisplayName = nameSpan,
                        AppliesGlob = globSpan,
                        CallbackToken = token,
                    };
                    EditorNativeBridge.Native->RegisterProjectCheck(hScope, &desc);
                })));
    }

    private static void RegisterImportHook(EditorHandle hScope, LoadedGeneration gen, MethodInfo method, string hookId, ImportHookAttribute attr)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->RegisterImportHook == null)
            return;

        ulong token = NextToken();
        gen.ImportHooks[token] = method;
        string filter = attr.AssetTypes.Length > 0 ? string.Join(';', attr.AssetTypes) : string.Empty;

        EditorNativeBridge.WithUtf8(hookId, idSpan =>
            EditorNativeBridge.WithUtf8(filter, filterSpan =>
            {
                var desc = new ImportHookDesc
                {
                    Size = (uint)sizeof(ImportHookDesc),
                    Priority = attr.Priority,
                    HookId = idSpan,
                    AssetTypeFilter = filterSpan,
                    CallbackToken = token,
                };
                EditorNativeBridge.Native->RegisterImportHook(hScope, &desc);
            }));
    }

    // ---- Callback trampolines (all exception-guarded) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus InvokeMenuActionExport(void* userData, ulong token, EditorHandle hActiveDoc)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.MenuActions.TryGetValue(token, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            ParameterInfo[] ps = method.GetParameters();
            EditorDocument? doc = hActiveDoc.IsValid ? new EditorDocument(hActiveDoc) : null;
            if (ps.Length == 0)
                method.Invoke(null, null);
            else if (ps.Length == 1 && ps[0].ParameterType == typeof(EditorDocument))
                method.Invoke(null, [doc]);
            else
                return EditorScriptStatus.InvalidArgument;

            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(InvokeMenuActionExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus InvokeAssetContextActionExport(void* userData, ulong token, Utf8Span selectedFilesJson)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.AssetContextActions.TryGetValue(token, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            string json = EditorNativeBridge.ReadSpan(selectedFilesJson);
            string[] files = string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<string[]>(json) ?? []);
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 0)
                method.Invoke(null, null);
            else if (ps.Length == 1 && ps[0].ParameterType == typeof(string[]))
                method.Invoke(null, [files]);
            else if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(typeof(IReadOnlyList<string>)))
                method.Invoke(null, [(IReadOnlyList<string>)files]);
            else
                return EditorScriptStatus.InvalidArgument;

            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(InvokeAssetContextActionExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus BuildPanelUiExport(void* userData, ulong token, EditorHandle hUiSession, EditorHandle hActiveDoc)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.PanelTypes.TryGetValue(token, out var entry))
                return EditorScriptStatus.NotFound;

            if (!gen.PanelInstances.TryGetValue(token, out EditorPanel? panel))
            {
                panel = (EditorPanel)Activator.CreateInstance(entry.PanelType)!;
                panel.PanelId = entry.PanelId;
                gen.PanelInstances[token] = panel;
            }

            var callbacks = new Dictionary<uint, Action<EditorScriptValue>>();
            gen.PanelUiCallbacks[token] = callbacks;

            var ui = new UiBuilder(hUiSession, callbacks);
            EditorDocument? doc = hActiveDoc.IsValid ? new EditorDocument(hActiveDoc) : null;
            panel.BuildUi(ui, doc);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(BuildPanelUiExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus InvokeUiCallbackExport(void* userData, ulong token, uint controlCallbackId, EditorScriptValue* pValue)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null)
                return EditorScriptStatus.NotFound;

            Dictionary<uint, Action<EditorScriptValue>>? map = null;
            if (!gen.PanelUiCallbacks.TryGetValue(token, out map))
                gen.InspectorUiCallbacks.TryGetValue(token, out map);

            if (map == null || !map.TryGetValue(controlCallbackId, out Action<EditorScriptValue>? cb))
                return EditorScriptStatus.NotFound;

            EditorScriptValue val = pValue != null ? *pValue : default;
            cb(val);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(InvokeUiCallbackExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus CapturePanelStateExport(void* userData, ulong token, NativeBuffer* out_pStateJson)
    {
        try
        {
            if (out_pStateJson == null)
                return EditorScriptStatus.InvalidArgument;
            *out_pStateJson = default;

            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.PanelInstances.TryGetValue(token, out EditorPanel? panel))
                return EditorScriptStatus.Success;

            if (panel is not IEditorStateful stateful)
                return EditorScriptStatus.Success;

            string? state = stateful.CaptureReloadState();
            if (string.IsNullOrEmpty(state))
                return EditorScriptStatus.Success;

            byte[] utf8 = Encoding.UTF8.GetBytes(state);
            lock (s_sync)
            {
                if (s_stateScratchCap < (uint)utf8.Length + 1)
                {
                    if (s_stateScratch != null)
                        NativeMemory.Free(s_stateScratch);
                    s_stateScratchCap = (uint)utf8.Length + 64;
                    s_stateScratch = (byte*)NativeMemory.Alloc(s_stateScratchCap);
                }
                utf8.CopyTo(new Span<byte>(s_stateScratch, utf8.Length));
                s_stateScratch[utf8.Length] = 0;

                // OwnerToken = 0 indicates managed-owned scratch buffer (copied immediately by native host, never PL_DEFAULT_DELETE'd).
                *out_pStateJson = new NativeBuffer
                {
                    Data = s_stateScratch,
                    Length = (uint)utf8.Length,
                    Capacity = s_stateScratchCap,
                    OwnerToken = 0,
                };
            }
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(CapturePanelStateExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus RestorePanelStateExport(void* userData, ulong token, Utf8Span stateJson)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.PanelTypes.TryGetValue(token, out var entry))
                return EditorScriptStatus.NotFound;

            if (!gen.PanelInstances.TryGetValue(token, out EditorPanel? panel))
            {
                panel = (EditorPanel)Activator.CreateInstance(entry.PanelType)!;
                panel.PanelId = entry.PanelId;
                gen.PanelInstances[token] = panel;
            }

            if (panel is IEditorStateful stateful)
                stateful.RestoreReloadState(EditorNativeBridge.ReadSpan(stateJson));

            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(RestorePanelStateExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus BuildInspectorUiExport(void* userData, ulong token, EditorHandle hUiSession, EditorHandle hDoc, EditorHandle hTargetObj, Utf8Span propName)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.InspectorTypes.TryGetValue(token, out Type? type))
                return EditorScriptStatus.NotFound;

            if (!gen.InspectorInstances.TryGetValue(token, out EditorInspector? inspector))
            {
                inspector = (EditorInspector)Activator.CreateInstance(type)!;
                gen.InspectorInstances[token] = inspector;
            }

            var callbacks = new Dictionary<uint, Action<EditorScriptValue>>();
            gen.InspectorUiCallbacks[token] = callbacks;

            var doc = new EditorDocument(hDoc);
            var target = new EditorObject(hTargetObj, doc);
            var ctx = new InspectorContext(doc, target, EditorNativeBridge.ReadSpan(propName));
            var ui = new UiBuilder(hUiSession, callbacks);
            inspector.BuildUi(ui, ctx);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(BuildInspectorUiExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus QueryPropertyMetaStateExport(void* userData, ulong token, EditorHandle hMetaCtx, EditorHandle hDoc, EditorHandle hTargetObj)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.MetaStateMethods.TryGetValue(token, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            var doc = new EditorDocument(hDoc);
            var target = new EditorObject(hTargetObj, doc);
            var ctx = new PropertyMetaStateContext(hMetaCtx, doc, target);
            method.Invoke(null, [ctx]);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(QueryPropertyMetaStateExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus RunProjectCheckExport(void* userData, ulong token, EditorHandle hCheckCtx, Utf8Span changedFilesJson)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.ProjectChecks.TryGetValue(token, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            string json = EditorNativeBridge.ReadSpan(changedFilesJson);
            string[] changed = string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<string[]>(json) ?? []);

            var ctx = new ProjectCheckContext(hCheckCtx, changed, fixAction =>
            {
                ulong fixToken = NextToken();
                gen.ProjectCheckFixes[fixToken] = fixAction;
                return fixToken;
            });

            method.Invoke(null, [ctx]);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(RunProjectCheckExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus ApplyProjectCheckFixExport(void* userData, ulong fixToken)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.ProjectCheckFixes.TryGetValue(fixToken, out Action? fix))
                return EditorScriptStatus.NotFound;

            fix();
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(ApplyProjectCheckFixExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus RunImportHookExport(void* userData, ulong token, Utf8Span importInfoJson, EditorHandle hDoc, EditorHandle hPropsObj)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null || !gen.ImportHooks.TryGetValue(token, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            string json = EditorNativeBridge.ReadSpan(importInfoJson);
            string sourceFile = string.Empty, assetFile = string.Empty, assetType = string.Empty;
            if (!string.IsNullOrEmpty(json))
            {
                using var jdoc = JsonDocument.Parse(json);
                var r = jdoc.RootElement;
                if (r.TryGetProperty("sourceFile", out var sf)) sourceFile = sf.GetString() ?? string.Empty;
                if (r.TryGetProperty("assetFile", out var af)) assetFile = af.GetString() ?? string.Empty;
                if (r.TryGetProperty("assetType", out var at)) assetType = at.GetString() ?? string.Empty;
            }

            var doc = new EditorDocument(hDoc);
            var props = new EditorObject(hPropsObj, doc);
            var ctx = new ImportContext(sourceFile, assetFile, assetType, doc, props);
            method.Invoke(null, [ctx]);
            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(RunImportHookExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus RunHeadlessScriptExport(void* userData, Utf8Span entryPoint, Utf8Span argsJson)
    {
        try
        {
            LoadedGeneration? gen = s_active;
            if (gen == null)
                return EditorScriptStatus.NotInitialized;

            string target = EditorNativeBridge.ReadSpan(entryPoint);
            if (!gen.HeadlessScripts.TryGetValue(target, out MethodInfo? method))
                return EditorScriptStatus.NotFound;

            string json = EditorNativeBridge.ReadSpan(argsJson);
            string[] args = string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<string[]>(json) ?? []);

            object? ret;
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 0)
                ret = method.Invoke(null, null);
            else if (ps.Length == 1 && ps[0].ParameterType == typeof(string[]))
                ret = method.Invoke(null, [args]);
            else if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(typeof(IReadOnlyList<string>)))
                ret = method.Invoke(null, [(IReadOnlyList<string>)args]);
            else
                return EditorScriptStatus.InvalidArgument;

            if (ret is int code && code != 0)
                return EditorScriptStatus.Failed;
            if (ret is bool ok && !ok)
                return EditorScriptStatus.Failed;

            return EditorScriptStatus.Success;
        }
        catch (Exception ex)
        {
            ReportException(nameof(RunHeadlessScriptExport), Unwrap(ex));
            return EditorScriptStatus.ScriptException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static EditorScriptStatus GetTelemetryExport(void* userData, EditorScriptTelemetry* out_pTelemetry)
    {
        if (out_pTelemetry == null)
            return EditorScriptStatus.InvalidArgument;

        var (pending, overdue) = s_retirement.GetCounts();
        lock (s_sync)
        {
            *out_pTelemetry = new EditorScriptTelemetry
            {
                Size = (uint)sizeof(EditorScriptTelemetry),
                Version = 1,
                ActiveGeneration = s_active?.GenerationId ?? 0,
                PendingUnloads = pending,
                OverdueUnloads = overdue,
                LoadedAssemblies = (uint)(s_active?.LoadContexts.Count ?? 0),
                LastCompileMs = s_lastCompileMs,
                UsingBundledCompiler = s_usingBundledCompiler ? 1u : 0u,
            };
        }
        return EditorScriptStatus.Success;
    }

    // ---- Helpers ----

    private static Exception Unwrap(Exception ex)
        => ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;

    private static void ReportException(string context, Exception ex)
    {
        string file = string.Empty;
        uint line = 0;
        var st = new StackTrace(ex, fNeedFileInfo: true);
        foreach (StackFrame frame in st.GetFrames())
        {
            if (!string.IsNullOrEmpty(frame.GetFileName()))
            {
                file = frame.GetFileName()!;
                line = (uint)frame.GetFileLineNumber();
                break;
            }
        }
        EditorLog.ReportDiagnostic(UiSeverity.Error, $"{context}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}", file, line);
    }

    public static List<PackageScriptSpec> ParsePackageSpecs(string json)
    {
        var result = new List<PackageScriptSpec>();
        if (string.IsNullOrWhiteSpace(json))
            return result;

        using var jdoc = JsonDocument.Parse(json);
        foreach (var el in jdoc.RootElement.EnumerateArray())
        {
            string id = el.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty;
            string ver = el.TryGetProperty("version", out var vProp) ? vProp.GetString() ?? string.Empty : string.Empty;
            string path = el.TryGetProperty("dir", out var dProp) ? dProp.GetString() ?? string.Empty
                : (el.TryGetProperty("path", out var pProp) ? pProp.GetString() ?? string.Empty : string.Empty);
            var reqs = new List<string>();
            if (el.TryGetProperty("requires", out var rProp) && rProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rProp.EnumerateArray())
                {
                    if (r.GetString() is { Length: > 0 } s)
                        reqs.Add(s);
                }
            }
            if (!string.IsNullOrEmpty(path))
                result.Add(new PackageScriptSpec(id, ver, path, reqs));
        }
        return result;
    }

    public static List<PackageScriptSpec> SortPackagesTopologically(IReadOnlyList<PackageScriptSpec> specs)
    {
        var byId = new Dictionary<string, PackageScriptSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in specs)
            byId[s.Id] = s;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<PackageScriptSpec>(specs.Count);

        void Visit(PackageScriptSpec spec)
        {
            if (visited.Contains(spec.Id) || !visiting.Add(spec.Id))
                return;
            foreach (string req in spec.Requires)
            {
                if (byId.TryGetValue(req, out var dep))
                    Visit(dep);
            }
            visiting.Remove(spec.Id);
            visited.Add(spec.Id);
            ordered.Add(spec);
        }

        foreach (var s in specs.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            Visit(s);

        return ordered;
    }

    private static string SanitizeAssemblyName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c == '.' || c == '_' ? c : '_');
        return sb.ToString();
    }
}
