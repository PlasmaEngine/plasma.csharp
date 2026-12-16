using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Plasma.ManagedHost;

public static unsafe partial class Bootstrap
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LifecycleApiV1
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<ulong, CSharpBuffer*, CSharpStatus> NotifyCodeDeinitializing;
        public delegate* unmanaged[Cdecl]<ulong, CSharpBuffer*, CSharpStatus> NotifyCodeInitializing;
        public delegate* unmanaged[Cdecl]<ulong, uint, CSharpBuffer*, CSharpStatus> NotifyPlayMode;
    }

    private static LifecycleApiV1* s_lifecycleApi;

    private static void* GetLifecycleApi()
    {
        lock (Sync)
        {
            if (s_lifecycleApi is null)
            {
                s_lifecycleApi = (LifecycleApiV1*)NativeMemory.AllocZeroed((nuint)sizeof(LifecycleApiV1));
                s_lifecycleApi->Size = (uint)sizeof(LifecycleApiV1);
                s_lifecycleApi->Version = 1;
                s_lifecycleApi->NotifyCodeDeinitializing = &NotifyCodeDeinitializingExport;
                s_lifecycleApi->NotifyCodeInitializing = &NotifyCodeInitializingExport;
                s_lifecycleApi->NotifyPlayMode = &NotifyPlayModeExport;
            }
            return s_lifecycleApi;
        }
    }

    internal sealed class LifecycleData(
        IReadOnlyList<ScriptLifecycleHookDescriptor> hooks,
        IReadOnlyList<ScriptStaticCleanupDescriptor> staticCleanups)
    {
        public static readonly LifecycleData Empty = new([], []);

        public IReadOnlyList<ScriptLifecycleHookDescriptor> Hooks { get; } = hooks;
        public IReadOnlyList<ScriptStaticCleanupDescriptor> StaticCleanups { get; } = staticCleanups;
    }

    private sealed record LifecycleErrorRecord(
        string Code,
        string Type,
        string Method,
        string Source,
        string Message);

    private sealed class CodeLoadedHookException(string formattedError, Exception inner)
        : Exception(formattedError, inner)
    {
        public string FormattedError { get; } = formattedError;
    }

    private static LifecycleData DiscoverLifecycle(Assembly assembly)
    {
        var hooks = new List<ScriptLifecycleHookDescriptor>();
        var cleanups = new List<ScriptStaticCleanupDescriptor>();

        foreach (Type providerType in assembly.GetTypes()
                     .Where(type => !type.IsAbstract && typeof(IScriptLifecycleProvider).IsAssignableFrom(type))
                     .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (Activator.CreateInstance(providerType) is not IScriptLifecycleProvider provider)
            {
                continue;
            }

            hooks.AddRange(provider.GetHooks());
            cleanups.AddRange(provider.GetStaticCleanups());
        }

        if (hooks.Count == 0 && cleanups.Count == 0)
        {
            return LifecycleData.Empty;
        }

        hooks.Sort(static (a, b) =>
        {
            int c = a.Stage.CompareTo(b.Stage);
            if (c != 0) return c;
            c = a.Order.CompareTo(b.Order);
            if (c != 0) return c;
            c = string.Compare(a.TypeName, b.TypeName, StringComparison.Ordinal);
            if (c != 0) return c;
            return string.Compare(a.MethodName, b.MethodName, StringComparison.Ordinal);
        });

        cleanups.Sort(static (a, b) =>
        {
            int c = string.Compare(a.TypeName, b.TypeName, StringComparison.Ordinal);
            if (c != 0) return c;
            return a.Timing.CompareTo(b.Timing);
        });

        return new LifecycleData(hooks, cleanups);
    }

    /// <summary>
    /// Runs [OnCodeLoaded] callbacks for a newly loaded generation. Per D4, a throwing callback
    /// aborts loading so the previous generation remains active.
    /// </summary>
    private static void InvokeCodeLoadedOrThrow(ulong generationId, LifecycleData lifecycle)
    {
        using ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId);
        foreach (ScriptLifecycleHookDescriptor hook in lifecycle.Hooks)
        {
            if (hook.Stage != ScriptLifecycleStage.CodeLoaded)
            {
                continue;
            }

            try
            {
                hook.Invoke();
            }
            catch (Exception exception)
            {
                string source = FindUserSourceLocation(exception) is { } loc ? $" Source: {loc}." : string.Empty;
                string summary =
                    $"C-HOOK-LOAD|[OnCodeLoaded] {hook.TypeName}.{hook.MethodName} threw {exception.GetType().Name}: {exception.Message}.{source}" +
                    $"{Environment.NewLine}{exception}";
                Log(CSharpLogLevel.Error, summary);
                throw new CodeLoadedHookException(summary, exception);
            }
        }
    }

    /// <summary>
    /// Runs [OnCodeUnloading] callbacks in reverse order with per-hook isolation (D4: always catch
    /// and continue so teardown and ALC unload are never blocked), then disposes any unowned
    /// ScriptCore clients registered during this generation.
    /// </summary>
    private static List<string> InvokeCodeUnloadingIsolated(ulong generationId, LifecycleData lifecycle)
    {
        var errors = new List<string>();
        using ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId);

        for (int i = lifecycle.Hooks.Count - 1; i >= 0; --i)
        {
            ScriptLifecycleHookDescriptor hook = lifecycle.Hooks[i];
            if (hook.Stage != ScriptLifecycleStage.CodeUnloading)
            {
                continue;
            }

            try
            {
                hook.Invoke();
            }
            catch (Exception exception)
            {
                string source = FindUserSourceLocation(exception) is { } loc ? $" Source: {loc}." : string.Empty;
                string summary =
                    $"[OnCodeUnloading] {hook.TypeName}.{hook.MethodName} threw {exception.GetType().Name}: {exception.Message}.{source}";
                errors.Add(summary);
                Log(CSharpLogLevel.Error, $"C-HOOK-UNLOAD|{summary}{Environment.NewLine}{exception}");
            }
        }

        try
        {
            NativeBridge.ResetGenerationClients(generationId);
        }
        catch (Exception exception)
        {
            string summary = $"Releasing unowned ScriptCore clients for generation {generationId} failed: {exception.Message}";
            errors.Add(summary);
            Log(CSharpLogLevel.Warning, summary);
        }

        return errors;
    }

    /// <summary>
    /// Clears runtime BCL metadata caches (notably System.Text.Json's JsonSerializerOptionsUpdateHandler
    /// and any registered MetadataUpdateHandler in System.Text.Json) that live in the default ALC and
    /// otherwise retain strong references to collectible script types across reloads.
    /// </summary>
    private static void ClearRuntimeTypeCaches()
    {
        try
        {
            Assembly[] cachedAssemblies =
            [
                typeof(JsonSerializer).Assembly,
                typeof(System.ComponentModel.TypeDescriptor).Assembly,
            ];
            foreach (Assembly cachedAssembly in cachedAssemblies)
            {
                foreach (MetadataUpdateHandlerAttribute attr in cachedAssembly.GetCustomAttributes<MetadataUpdateHandlerAttribute>())
                {
                    MethodInfo? clearCache = attr.HandlerType.GetMethod(
                        "ClearCache",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        binder: null,
                        types: [typeof(Type[])],
                        modifiers: null);
                    clearCache?.Invoke(null, [null]);
                }
            }
        }
        catch (Exception exception)
        {
            Log(CSharpLogLevel.Warning, $"Clearing runtime BCL type caches after generation unload failed: {exception.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus NotifyCodeDeinitializingExport(ulong generationId, CSharpBuffer* errorsJson)
    {
        using var call = new RuntimeCall();
        try
        {
            if (errorsJson is not null) *errorsJson = default;

            LifecycleData lifecycle;
            lock (Sync)
            {
                if (!Generations.TryGetValue(generationId, out Generation? generation))
                {
                    return Fail(CSharpStatus.GenerationNotFound, $"C# generation {generationId} was not found.");
                }

                if (generation.DeinitializingNotified)
                {
                    return CSharpStatus.Success;
                }

                generation.DeinitializingNotified = true;
                lifecycle = generation.Lifecycle;
            }

            var errors = new List<LifecycleErrorRecord>();
            using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId))
            {
                RunStageHooksReverse(lifecycle, ScriptLifecycleStage.CodeDeinitializing, "C-HOOK-DEINIT", "[OnCodeDeinitializing]", errors);
            }

            return EmitLifecycleResult(errors, errorsJson);
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus NotifyCodeInitializingExport(ulong generationId, CSharpBuffer* errorsJson)
    {
        using var call = new RuntimeCall();
        try
        {
            if (errorsJson is not null) *errorsJson = default;

            LifecycleData lifecycle;
            lock (Sync)
            {
                if (!Generations.TryGetValue(generationId, out Generation? generation))
                {
                    return Fail(CSharpStatus.GenerationNotFound, $"C# generation {generationId} was not found.");
                }

                if (generation.InitializingNotified)
                {
                    return CSharpStatus.Success;
                }

                generation.InitializingNotified = true;
                lifecycle = generation.Lifecycle;
            }

            var errors = new List<LifecycleErrorRecord>();
            using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId))
            {
                RunStageHooksForward(lifecycle, ScriptLifecycleStage.CodeInitializing, "C-HOOK-INIT", "[OnCodeInitializing]", errors);
            }

            return EmitLifecycleResult(errors, errorsJson);
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus NotifyPlayModeExport(ulong generationId, uint transitionRaw, CSharpBuffer* errorsJson)
    {
        using var call = new RuntimeCall();
        try
        {
            if (errorsJson is not null) *errorsJson = default;
            if (transitionRaw > (uint)ScriptPlayModeTransition.ResetStaticsExit)
            {
                return Fail(CSharpStatus.InvalidArgument, $"Unknown Play-mode transition {transitionRaw}.");
            }

            var transition = (ScriptPlayModeTransition)transitionRaw;
            List<(ulong Id, LifecycleData Lifecycle)> targets = [];
            lock (Sync)
            {
                if (generationId == 0)
                {
                    foreach (Generation generation in Generations.Values.OrderBy(static g => g.Id))
                    {
                        targets.Add((generation.Id, generation.Lifecycle));
                    }
                }
                else if (Generations.TryGetValue(generationId, out Generation? generation))
                {
                    targets.Add((generation.Id, generation.Lifecycle));
                }
                else
                {
                    return Fail(CSharpStatus.GenerationNotFound, $"C# generation {generationId} was not found.");
                }
            }

            var errors = new List<LifecycleErrorRecord>();
            foreach ((ulong id, LifecycleData lifecycle) in targets)
            {
                using ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(id);
                switch (transition)
                {
                    case ScriptPlayModeTransition.EnteringPlayMode:
                        RunStaticCleanups(lifecycle, isEnter: true, errors);
                        RunStageHooksForward(lifecycle, ScriptLifecycleStage.EnteringPlayMode, "C-PLAY-ENTER", "[OnEnteringPlayMode]", errors);
                        break;

                    case ScriptPlayModeTransition.ExitingPlayMode:
                        RunStageHooksReverse(lifecycle, ScriptLifecycleStage.ExitingPlayMode, "C-PLAY-EXIT", "[OnExitingPlayMode]", errors);
                        RunStaticCleanups(lifecycle, isEnter: false, errors);
                        try
                        {
                            NativeBridge.ResetGenerationClients(id);
                        }
                        catch (Exception exception)
                        {
                            RecordLifecycleError(errors, "C-PLAY-EXIT", "NativeBridge", "ResetGenerationClients", exception);
                        }
                        break;

                    case ScriptPlayModeTransition.ResetStaticsEnter:
                        RunStaticCleanups(lifecycle, isEnter: true, errors);
                        break;

                    case ScriptPlayModeTransition.ResetStaticsExit:
                        RunStaticCleanups(lifecycle, isEnter: false, errors);
                        break;
                }
            }

            return EmitLifecycleResult(errors, errorsJson);
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    private static void RunStaticCleanups(LifecycleData lifecycle, bool isEnter, List<LifecycleErrorRecord> errors)
    {
        foreach (ScriptStaticCleanupDescriptor cleanup in lifecycle.StaticCleanups)
        {
            bool shouldRun = cleanup.Timing switch
            {
                AutoStaticsCleanupTiming.EnterAndExit => true,
                AutoStaticsCleanupTiming.OnEnterPlayMode => isEnter,
                AutoStaticsCleanupTiming.OnExitPlayMode => !isEnter,
                _ => false,
            };

            if (!shouldRun)
            {
                continue;
            }

            try
            {
                cleanup.Reset();
            }
            catch (Exception exception)
            {
                RecordLifecycleError(errors, "C-STATICS-RESET", cleanup.TypeName, "__PlasmaResetStatics", exception);
            }
        }
    }

    private static void RunStageHooksForward(
        LifecycleData lifecycle,
        ScriptLifecycleStage stage,
        string code,
        string label,
        List<LifecycleErrorRecord> errors)
    {
        foreach (ScriptLifecycleHookDescriptor hook in lifecycle.Hooks)
        {
            if (hook.Stage != stage)
            {
                continue;
            }

            try
            {
                hook.Invoke();
            }
            catch (Exception exception)
            {
                RecordLifecycleError(errors, code, hook.TypeName, hook.MethodName, exception, label);
            }
        }
    }

    private static void RunStageHooksReverse(
        LifecycleData lifecycle,
        ScriptLifecycleStage stage,
        string code,
        string label,
        List<LifecycleErrorRecord> errors)
    {
        for (int i = lifecycle.Hooks.Count - 1; i >= 0; --i)
        {
            ScriptLifecycleHookDescriptor hook = lifecycle.Hooks[i];
            if (hook.Stage != stage)
            {
                continue;
            }

            try
            {
                hook.Invoke();
            }
            catch (Exception exception)
            {
                RecordLifecycleError(errors, code, hook.TypeName, hook.MethodName, exception, label);
            }
        }
    }

    private static void RecordLifecycleError(
        List<LifecycleErrorRecord> errors,
        string code,
        string typeName,
        string methodName,
        Exception exception,
        string? label = null)
    {
        string source = FindUserSourceLocation(exception) ?? string.Empty;
        string sourceClause = source.Length != 0 ? $" Source: {source}." : string.Empty;
        string prefix = label is null ? $"{typeName}.{methodName}" : $"{label} {typeName}.{methodName}";
        string message = $"{prefix} threw {exception.GetType().Name}: {exception.Message}.{sourceClause}{Environment.NewLine}{exception}";
        Log(CSharpLogLevel.Error, $"{code}|{message}");
        errors.Add(new LifecycleErrorRecord(code, typeName, methodName, source, message));
    }

    private static CSharpStatus EmitLifecycleResult(List<LifecycleErrorRecord> errors, CSharpBuffer* errorsJson)
    {
        if (errors.Count == 0)
        {
            return CSharpStatus.Success;
        }

        if (errorsJson is not null)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(errors, new JsonSerializerOptions
            {
                WriteIndented = false,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
            CSharpStatus allocStatus = AllocateBuffer(payload, errorsJson);
            if (allocStatus != CSharpStatus.Success)
            {
                return allocStatus;
            }
        }

        return Fail(CSharpStatus.ManagedException, $"{errors[0].Code}|{errors[0].Message}");
    }
}
