using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Plasma.ManagedHost;

public static unsafe partial class Bootstrap
{
    private const uint AbiVersion = 1;
    private const uint ValueLayoutVersion = 2;
    private const ulong BufferOwnerToken = 0x504C435342554646UL;
    private const int MaxUnloadGcCycles = 12;
    private static readonly uint NativeApiV1BaseSize =
        checked((uint)Marshal.OffsetOf<NativeApiV1>(nameof(NativeApiV1.M0Probe)));
    private static readonly uint ManagedApiV1BaseSize =
        checked((uint)Marshal.OffsetOf<ManagedApiV1>(nameof(ManagedApiV1.RunM0Probe)));

    private static readonly object Sync = new();
    private static readonly Dictionary<ulong, Generation> Generations = [];
    private static readonly Dictionary<ulong, Instance> Instances = [];

    private static NativeApiV1 s_nativeApi;
    private static delegate* unmanaged[Cdecl]<long, long*, CSharpStatus> s_nativeM0Probe;
    private static ManagedConsoleApiV1* s_consoleApi;
    private static bool s_initialized;
    private static long s_nextGeneration;
    private static long s_nextInstance;

    [ThreadStatic]
    private static string? s_lastError;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static CSharpStatus Initialize(NativeApiV1* nativeApi, ManagedApiV1* managedApi)
    {
        try
        {
            if (nativeApi is null || managedApi is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "Native and managed API pointers must both be non-null.");
            }

            uint nativeApiSize = nativeApi->Size;
            uint managedApiCapacity = managedApi->Size;
            if (nativeApiSize < NativeApiV1BaseSize ||
                managedApiCapacity < ManagedApiV1BaseSize)
            {
                return Fail(CSharpStatus.AbiMismatch,
                    $"C# ABI table is too small. Native/managed capacities were " +
                    $"{nativeApiSize}/{managedApiCapacity}; required base sizes are " +
                    $"{NativeApiV1BaseSize}/{ManagedApiV1BaseSize}.");
            }

            if (nativeApi->Version != AbiVersion ||
                nativeApi->PointerSize != (uint)sizeof(void*) ||
                nativeApi->ValueLayoutVersion != ValueLayoutVersion)
            {
                return Fail(CSharpStatus.AbiMismatch,
                    $"C# ABI mismatch. Native size/version/pointer/value-layout were " +
                    $"{nativeApiSize}/{nativeApi->Version}/{nativeApi->PointerSize}/{nativeApi->ValueLayoutVersion}; " +
                    $"managed requires native/managed base sizes {NativeApiV1BaseSize}/{ManagedApiV1BaseSize}, " +
                    $"version {AbiVersion}, pointer size {sizeof(void*)}, and value-layout {ValueLayoutVersion}.");
            }

            string? layoutError = ValidateValueLayouts();
            if (layoutError is not null)
            {
                return Fail(CSharpStatus.AbiMismatch, layoutError);
            }

            lock (Sync)
            {
                s_nativeApi = new NativeApiV1
                {
                    Size = nativeApiSize,
                    Version = nativeApi->Version,
                    PointerSize = nativeApi->PointerSize,
                    ValueLayoutVersion = nativeApi->ValueLayoutVersion,
                    Log = nativeApi->Log,
                    ValidateObject = nativeApi->ValidateObject,
                    InvokeReflected = nativeApi->InvokeReflected,
                    ReleaseNativeValue = nativeApi->ReleaseNativeValue,
                    QueryExtension = nativeApi->QueryExtension,
                };
                s_nativeM0Probe = nativeApiSize >= (uint)sizeof(NativeApiV1)
                    ? nativeApi->M0Probe
                    : null;
                NativeBridge.Configure((nint)nativeApi);
                s_initialized = true;
            }

            managedApi->Size = managedApiCapacity >= (uint)sizeof(ManagedApiV1)
                ? (uint)sizeof(ManagedApiV1)
                : ManagedApiV1BaseSize;
            managedApi->Version = AbiVersion;
            managedApi->PointerSize = (uint)sizeof(void*);
            managedApi->ValueLayoutVersion = ValueLayoutVersion;
            managedApi->Shutdown = &ShutdownExport;
            managedApi->LoadGeneration = &LoadGenerationExport;
            managedApi->GetGenerationDescriptor = &GetGenerationDescriptorExport;
            managedApi->CreateInstance = &CreateInstanceExport;
            managedApi->DestroyInstance = &DestroyInstanceExport;
            managedApi->InvokeMethod = &InvokeMethodExport;
            managedApi->GetField = &GetFieldExport;
            managedApi->SetField = &SetFieldExport;
            managedApi->DispatchMessage = &DispatchMessageExport;
            managedApi->UnloadGeneration = &UnloadGenerationExport;
            managedApi->GetLastError = &GetLastErrorExport;
            managedApi->FreeBuffer = &FreeBufferExport;
            managedApi->ReleaseValue = &ReleaseValueExport;
            managedApi->QueryExtension = &QueryExtensionExport;
            if (managedApiCapacity >= (uint)sizeof(ManagedApiV1))
            {
                managedApi->RunM0Probe = &RunM0ProbeExport;
            }

            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    private static string? ValidateValueLayouts()
    {
        (string Name, int Actual, int Expected)[] layouts =
        [
            (nameof(CSharpObjectHandle), sizeof(CSharpObjectHandle), 24),
            (nameof(CSharpValue), sizeof(CSharpValue), 24),
            (nameof(Time), Unsafe.SizeOf<Time>(), 8),
            (nameof(Angle), Unsafe.SizeOf<Angle>(), 4),
            (nameof(Vec2), Unsafe.SizeOf<Vec2>(), 8),
            (nameof(Vec2U32), Unsafe.SizeOf<Vec2U32>(), 8),
            (nameof(Vec3), Unsafe.SizeOf<Vec3>(), 12),
            (nameof(Vec4), Unsafe.SizeOf<Vec4>(), 16),
            (nameof(Quat), Unsafe.SizeOf<Quat>(), 16),
            (nameof(Color), Unsafe.SizeOf<Color>(), 16),
            (nameof(Transform), Unsafe.SizeOf<Transform>(), 40),
        ];

        foreach ((string name, int actual, int expected) in layouts)
        {
            if (actual != expected)
            {
                return $"C# value layout mismatch for {name}: managed size is {actual}, native contract requires {expected}.";
            }
        }

        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus ShutdownExport()
    {
        CSharpStatus result = CSharpStatus.Success;
        try
        {
            ulong[] generationIds = DetachAllInstancesForShutdown();

            // Every generation gets its unload attempt; one failure does not skip the rest.
            foreach (ulong generationId in generationIds)
            {
                CSharpStatus unloadStatus;
                try
                {
                    unloadStatus = UnloadGenerationCore(generationId, out _);
                }
                catch (Exception exception)
                {
                    unloadStatus = Fail(CSharpStatus.ManagedException, exception);
                }

                if (unloadStatus != CSharpStatus.Success)
                {
                    result = unloadStatus;
                }
            }
        }
        catch (Exception exception)
        {
            result = Fail(CSharpStatus.ManagedException, exception);
        }
        finally
        {
            // The native side tears down its tables after this call, so the bridge must be reset regardless.
            lock (Sync)
            {
                s_retirementTimer?.Dispose();
                s_retirementTimer = null;
                Retired.Clear();
                s_initialized = false;
                NativeBridge.Reset();
                s_nativeApi = default;
                s_nativeM0Probe = null;
            }
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong[] DetachAllInstancesForShutdown()
    {
        List<Instance> instances;
        ulong[] generationIds;
        lock (Sync)
        {
            instances = [.. Instances.Values];
            Instances.Clear();
            generationIds = [.. Generations.Keys];
        }

        foreach (Instance instance in instances)
        {
            try
            {
                instance.Script.__Detach();
            }
            catch (Exception exception)
            {
                Log(CSharpLogLevel.Warning, $"Detaching C# script '{instance.Script.GetType().FullName}' at shutdown failed: {exception.Message}");
            }
        }

        return generationIds;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus LoadGenerationExport(CSharpGenerationLoadDesc* desc, ulong* generation)
    {
        try
        {
            if (!s_initialized)
            {
                return Fail(CSharpStatus.NotInitialized, "The managed bootstrap has not been initialized.");
            }

            if (desc is null || generation is null ||
                desc->Size < (uint)sizeof(CSharpGenerationLoadDesc) || desc->Version != 1)
            {
                return Fail(CSharpStatus.InvalidArgument, "Invalid generation load descriptor.");
            }
            if ((desc->Flags & ~1U) != 0) return Fail(CSharpStatus.InvalidArgument, "Unknown generation load flags.");
            bool immutable = (desc->Flags & 1U) != 0;

            string assemblyPath = Decode(desc->AssemblyPath);
            if (!Path.IsPathFullyQualified(assemblyPath) || !File.Exists(assemblyPath))
            {
                return Fail(CSharpStatus.InvalidArgument,
                    $"Managed generation assembly '{assemblyPath}' does not exist or is not an absolute path.");
            }

            ulong id = checked((ulong)Interlocked.Increment(ref s_nextGeneration));
            string requestedShadowRoot = Decode(desc->ShadowCopyRoot);
            string shadowRoot = string.IsNullOrWhiteSpace(requestedShadowRoot)
                ? Path.Combine(Path.GetTempPath(), "Plasma", "CSharp", "Generations")
                : Path.GetFullPath(requestedShadowRoot);
            // Generation ids restart in every process; the process id keeps two hosts (an editor's engine process and a
            // test, or a restarted editor) from sharing, and corrupting, one shadow directory.
            string shadowDirectory = immutable ? string.Empty : Path.Combine(shadowRoot,
                Environment.ProcessId.ToString("X8", CultureInfo.InvariantCulture) + "-" + id.ToString("X16", CultureInfo.InvariantCulture));
            if (!immutable) ValidateShadowCopyLocation(assemblyPath, shadowDirectory);

            GenerationLoadContext? loadContext = null;
            try
            {
                string shadowAssemblyPath = immutable ? assemblyPath : ShadowCopyAssemblyDirectory(assemblyPath, shadowDirectory);
                loadContext = new GenerationLoadContext(shadowAssemblyPath);
                Assembly assembly = loadContext.LoadFromAssemblyPath(shadowAssemblyPath);
                string assemblyName = assembly.GetName().Name ?? Path.GetFileNameWithoutExtension(shadowAssemblyPath);
                IReadOnlyList<ScriptTypeDescriptor> descriptors = DiscoverDescriptors(assembly);
                IReadOnlyList<ScriptCommandDescriptor> commands = DiscoverCommands(assembly);
                Dictionary<ulong, ConsoleTool> tools;
                List<(ulong Id, string Name, string Category, bool Pinned)> toolDescriptors;
                LifecycleData lifecycle = DiscoverLifecycle(assembly);
                using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(id))
                {
                    tools = DiscoverTools(assembly, out toolDescriptors);
                }
                InvokeCodeLoadedOrThrow(id, lifecycle);
                byte[] manifest = BuildManifest(id, assembly, descriptors, commands, toolDescriptors);
                var loadedGeneration =
                    new Generation(id, assemblyName, loadContext, shadowDirectory, descriptors, commands, tools, lifecycle, manifest);
                loadedGeneration.Assembly = assembly;
                loadedGeneration.BaseMvid = assembly.ManifestModule.ModuleVersionId;
                loadedGeneration.CurrentMvid = loadedGeneration.BaseMvid;
                loadedGeneration.DependencyFingerprint = DependencyFingerprint(shadowAssemblyPath);

                lock (Sync)
                {
                    Generations.Add(id, loadedGeneration);
                }

                *generation = id;
                return CSharpStatus.Success;
            }
            catch (CodeLoadedHookException hookException)
            {
                try { NativeBridge.ResetGenerationClients(id); } catch { }
                loadContext?.Unload();
                ClearRuntimeTypeCaches();
                TryDeleteDirectory(shadowDirectory);
                return Fail(CSharpStatus.ManagedException, hookException.FormattedError);
            }
            catch
            {
                try { NativeBridge.ResetGenerationClients(id); } catch { }
                loadContext?.Unload();
                ClearRuntimeTypeCaches();
                TryDeleteDirectory(shadowDirectory);
                throw;
            }
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.AssemblyLoadFailed, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus GetGenerationDescriptorExport(ulong generationId, CSharpBuffer* descriptor)
    {
        try
        {
            if (descriptor is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "The descriptor output buffer is null.");
            }

            Generation generation;
            lock (Sync)
            {
                if (!Generations.TryGetValue(generationId, out generation!))
                {
                    return Fail(CSharpStatus.GenerationNotFound, $"C# generation {generationId} was not found.");
                }
            }

            return AllocateBuffer(generation.Manifest, descriptor);
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus CreateInstanceExport(CSharpInstanceCreateDesc* desc, ulong* instanceId)
    {
        using var call = new RuntimeCall();
        try
        {
            if (desc is null || instanceId is null ||
                desc->Size < (uint)sizeof(CSharpInstanceCreateDesc) || desc->Version != 1)
            {
                return Fail(CSharpStatus.InvalidArgument, "Invalid C# instance creation descriptor.");
            }

            Generation generation;
            ScriptTypeDescriptor type;
            lock (Sync)
            {
                if (!Generations.TryGetValue(desc->Generation, out generation!))
                {
                    return Fail(CSharpStatus.GenerationNotFound, $"C# generation {desc->Generation} was not found.");
                }

                if (!generation.Types.TryGetValue(desc->TypeId, out type!))
                {
                    return Fail(CSharpStatus.TypeNotFound,
                        $"C# type 0x{desc->TypeId:X16} was not found in generation {desc->Generation}.");
                }
            }

            ComponentScript script;
            using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(desc->Generation))
            {
                script = type.Create();
            }
            var ownerContext = new ScriptOwnerContext(
                desc->Owner.ToNativeObject(),
                desc->World.ToNativeObject(),
                desc->OwnerComponent.ToNativeObject());
            script.__Attach(in ownerContext);
            script.__EnableUpdateDispatch(type.Lifecycle.ContainsKey(ScriptLifecycleMethod.Update));

            ulong id = checked((ulong)Interlocked.Increment(ref s_nextInstance));
            lock (Sync)
            {
                if (!Generations.ContainsKey(desc->Generation))
                {
                    script.__Detach();
                    return Fail(CSharpStatus.GenerationNotFound,
                        $"C# generation {desc->Generation} was unloaded while creating an instance.");
                }

                Instances.Add(id, new Instance(id, desc->Generation, type, script));
            }

            *instanceId = id;
            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus DestroyInstanceExport(ulong instanceId)
    {
        using var call = new RuntimeCall();
        try
        {
            Instance instance;
            lock (Sync)
            {
                if (!Instances.Remove(instanceId, out instance!))
                {
                    return Fail(CSharpStatus.InstanceNotFound, $"C# instance {instanceId} was not found.");
                }
            }

            instance.Script.__Detach();
            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus InvokeMethodExport(
        ulong instanceId,
        ulong methodId,
        CSharpValue* arguments,
        uint argumentCount,
        CSharpValue* result)
    {
        // Lifecycle methods use their enum value as id; [ScriptFunction] ids always have the top bit set.
        if ((methodId & ScriptFunctionIdBit) != 0)
            return InvokeScriptFunction(instanceId, methodId, arguments, argumentCount, result);

        using var call = new RuntimeCall();
        Instance? diagnosticInstance = null;
        bool invokingUpdate = false;

        // Only failures need the name; building it on every Update would allocate each frame.
        string LifecycleName() => methodId <= (ulong)ScriptLifecycleMethod.Update
            ? ((ScriptLifecycleMethod)methodId).ToString()
            : $"unknown lifecycle method {methodId}";

        try
        {
            if (result is null || (argumentCount > 0 && arguments is null))
            {
                return Fail(CSharpStatus.InvalidArgument, "Invalid C# method invocation arguments.");
            }

            if (!TryGetInstance(instanceId, out Instance instance, out CSharpStatus status))
            {
                return status;
            }
            diagnosticInstance = instance;

            if (methodId > (ulong)ScriptLifecycleMethod.Update ||
                !instance.Type.Lifecycle.TryGetValue((ScriptLifecycleMethod)methodId, out ScriptLifecycleInvoker? invoke))
            {
                return Fail(CSharpStatus.MemberNotFound,
                    $"C# script '{instance.Type.ManagedName}' does not implement '{LifecycleName()}'. " +
                    "Rebuild the C# scripts if this method should be present.");
            }

            Time deltaTime = Time.Zero;
            if ((ScriptLifecycleMethod)methodId == ScriptLifecycleMethod.Update)
            {
                if (argumentCount != 1)
                {
                    return Fail(CSharpStatus.InvalidArgument, "C# Update requires one time argument.");
                }

                deltaTime = arguments->Kind == CSharpValueKind.Double
                    ? Time.FromSeconds(BitConverter.Int64BitsToDouble(unchecked((long)arguments->Payload0)))
                    : Time.FromSeconds((double)ConvertFromValue(*arguments, typeof(double))!);
            }
            else if (argumentCount != 0)
            {
                return Fail(CSharpStatus.InvalidArgument, "This C# lifecycle method takes no arguments.");
            }

            using ScriptGenerationScope.Scope genScope =
                ScriptGenerationScope.Enter(instance.GenerationId);
            using ScriptExecutionContext.Scope scope =
                ScriptExecutionContext.Enter(instance.Script.World);
            if ((ScriptLifecycleMethod)methodId == ScriptLifecycleMethod.OnActivated)
                instance.FailedUpdateMvid = null;
            if ((ScriptLifecycleMethod)methodId == ScriptLifecycleMethod.Update)
            {
                // Paused instances are rare; reading HasValue first keeps the lock off the per-frame path.
                if (instance.FailedUpdateMvid.HasValue)
                {
                    lock (Sync)
                    {
                        Guid revision = Generations[instance.GenerationId].CurrentMvid;
                        if (instance.FailedUpdateMvid == revision)
                        {
                            *result = default;
                            return CSharpStatus.Success;
                        }
                    }
                }
                invokingUpdate = true;
                instance.Script.__BeginUpdate(deltaTime);
            }

            // Async code started from a lifecycle method resumes in this script's Update.
            using (ScriptContextScope context = instance.Script.__EnterContext())
            {
                invoke(instance.Script, deltaTime);
            }

            *result = default;
            return CSharpStatus.Success;
        }
        catch (InvalidValueException exception)
        {
            return Fail(
                CSharpStatus.InvalidValue,
                FormatScriptException(
                    $"C# script '{diagnosticInstance?.Type.ManagedName ?? "<unknown>"}': {LifecycleName()}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
        catch (Exception exception)
        {
            if (invokingUpdate && diagnosticInstance is not null)
            {
                lock (Sync)
                    diagnosticInstance.FailedUpdateMvid = Generations[diagnosticInstance.GenerationId].CurrentMvid;
                exception.Data["Plasma.UpdatePaused"] = "Update paused for this instance until successful code reload, reactivation, or an exposed parameter change.";
            }
            return Fail(
                CSharpStatus.ManagedException,
                FormatScriptException(
                    $"C# script '{diagnosticInstance?.Type.ManagedName ?? "<unknown>"}': {LifecycleName()}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
    }

    private const ulong ScriptFunctionIdBit = 1UL << 63;

    private static CSharpStatus InvokeScriptFunction(
        ulong instanceId,
        ulong functionId,
        CSharpValue* arguments,
        uint argumentCount,
        CSharpValue* result)
    {
        using var call = new RuntimeCall();
        Instance? diagnosticInstance = null;
        string functionName = HexId(functionId);
        try
        {
            if (result is null || (argumentCount > 0 && arguments is null))
                return Fail(CSharpStatus.InvalidArgument, "Invalid C# script function arguments.");

            *result = default;
            if (!TryGetInstance(instanceId, out Instance instance, out CSharpStatus status))
                return status;
            diagnosticInstance = instance;

            if (!instance.Type.Functions.TryGetValue(functionId, out ScriptFunctionDescriptor? function))
            {
                return Fail(CSharpStatus.MemberNotFound,
                    $"C# script '{instance.Type.ManagedName}' has no script function '{functionName}'. " +
                    "Rebuild the C# scripts if it should be present.");
            }
            functionName = function.Name;

            if (argumentCount != function.Parameters.Count)
            {
                return Fail(CSharpStatus.InvalidArgument,
                    $"C# script function '{function.Name}' takes {function.Parameters.Count} argument(s), not {argumentCount}.");
            }

            using ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(instance.GenerationId);
            using ScriptExecutionContext.Scope scope = ScriptExecutionContext.Enter(instance.Script.World);

            object?[] converted = argumentCount == 0 ? [] : new object?[argumentCount];
            for (int index = 0; index < converted.Length; ++index)
                converted[index] = ConvertFromValue(arguments[index], function.Parameters[index].Type);

            object? returned;
            using (ScriptContextScope context = instance.Script.__EnterContext())
                returned = function.Invoke(instance.Script, converted);

            return function.ReturnType == typeof(void)
                ? CSharpStatus.Success
                : ConvertToValue(returned, result);
        }
        catch (InvalidValueException exception)
        {
            return Fail(
                CSharpStatus.InvalidValue,
                FormatScriptException(
                    $"C# script '{diagnosticInstance?.Type.ManagedName ?? "<unknown>"}': {functionName}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
        catch (Exception exception)
        {
            return Fail(
                CSharpStatus.ManagedException,
                FormatScriptException(
                    $"C# script '{diagnosticInstance?.Type.ManagedName ?? "<unknown>"}': {functionName}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus GetFieldExport(ulong instanceId, ulong fieldId, CSharpValue* value)
    {
        using var call = new RuntimeCall();
        Instance? diagnosticInstance = null;
        try
        {
            if (value is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "The C# field output value is null.");
            }

            if (!TryGetInstance(instanceId, out Instance instance, out CSharpStatus status))
            {
                return status;
            }
            diagnosticInstance = instance;

            if (!instance.Type.Fields.TryGetValue(fieldId, out ScriptFieldDescriptor? field))
            {
                return Fail(CSharpStatus.MemberNotFound,
                    $"Field 0x{fieldId:X16} was not found on C# type '{instance.Type.ManagedName}'.");
            }

            return ConvertToValue(field.Get(instance.Script), value);
        }
        catch (InvalidValueException exception)
        {
            return Fail(
                CSharpStatus.InvalidValue,
                FormatScriptException(
                    $"Get field 0x{fieldId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
        catch (Exception exception)
        {
            return Fail(
                CSharpStatus.ManagedException,
                FormatScriptException(
                    $"Get field 0x{fieldId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus SetFieldExport(ulong instanceId, ulong fieldId, CSharpValue* value)
    {
        using var call = new RuntimeCall();
        Instance? diagnosticInstance = null;
        try
        {
            if (value is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "The C# field input value is null.");
            }

            if (!TryGetInstance(instanceId, out Instance instance, out CSharpStatus status))
            {
                return status;
            }
            diagnosticInstance = instance;

            if (!instance.Type.Fields.TryGetValue(fieldId, out ScriptFieldDescriptor? field))
            {
                return Fail(CSharpStatus.MemberNotFound,
                    $"Field 0x{fieldId:X16} was not found on C# type '{instance.Type.ManagedName}'.");
            }

            field.Set(instance.Script, ConvertFromValue(*value, field.ValueType));
            instance.FailedUpdateMvid = null;
            return CSharpStatus.Success;
        }
        catch (InvalidValueException exception)
        {
            return Fail(
                CSharpStatus.InvalidValue,
                FormatScriptException(
                    $"Set field 0x{fieldId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
        catch (Exception exception)
        {
            return Fail(
                CSharpStatus.ManagedException,
                FormatScriptException(
                    $"Set field 0x{fieldId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus DispatchMessageExport(ulong instanceId, ulong messageId, CSharpValue* payload)
    {
        using var call = new RuntimeCall();
        Instance? diagnosticInstance = null;
        try
        {
            if (payload is null)
            {
                return Fail(CSharpStatus.InvalidArgument, "The C# message payload is null.");
            }

            if (!TryGetInstance(instanceId, out Instance instance, out CSharpStatus status))
            {
                return status;
            }
            diagnosticInstance = instance;

            if (!instance.Type.Messages.TryGetValue(messageId, out ScriptMessageDescriptor? message))
            {
                return Fail(CSharpStatus.MemberNotFound,
                    $"Message handler 0x{messageId:X16} was not found on C# type '{instance.Type.ManagedName}'.");
            }

            object? managedPayload = ConvertFromValue(*payload, message.ValueType);
            object?[] values = [managedPayload];
            using ScriptGenerationScope.Scope genScope =
                ScriptGenerationScope.Enter(instance.GenerationId);
            using ScriptExecutionContext.Scope scope =
                ScriptExecutionContext.Enter(instance.Script.World);
            using (ScriptContextScope context = instance.Script.__EnterContext())
            {
                message.Invoke(instance.Script, values);
            }

            return CSharpStatus.Success;
        }
        catch (InvalidValueException exception)
        {
            return Fail(
                CSharpStatus.InvalidValue,
                FormatScriptException(
                    $"Dispatch message 0x{messageId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
        catch (Exception exception)
        {
            return Fail(
                CSharpStatus.ManagedException,
                FormatScriptException(
                    $"Dispatch message 0x{messageId:X16}",
                    instanceId,
                    diagnosticInstance,
                    exception));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus UnloadGenerationExport(ulong generationId, CSharpUnloadReport* report)
    {
        try
        {
            CSharpStatus status = UnloadGenerationCore(generationId, out CSharpUnloadReport unloadReport);
            if (report is not null)
            {
                *report = unloadReport;
            }

            return status;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus GetLastErrorExport(CSharpBuffer* error)
    {
        try
        {
            if (error is null)
            {
                return CSharpStatus.InvalidArgument;
            }

            return AllocateBuffer(Encoding.UTF8.GetBytes(s_lastError ?? string.Empty), error);
        }
        catch
        {
            return CSharpStatus.ManagedException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus FreeBufferExport(CSharpBuffer* buffer)
    {
        if (buffer is null)
        {
            return CSharpStatus.InvalidArgument;
        }

        if (buffer->Data is not null && buffer->OwnerToken != BufferOwnerToken)
        {
            return Fail(CSharpStatus.InvalidArgument, "Attempted to free a buffer not owned by the managed bootstrap.");
        }

        NativeMemory.Free(buffer->Data);
        *buffer = default;
        return CSharpStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus ReleaseValueExport(CSharpValue* value)
    {
        if (value is null)
        {
            return CSharpStatus.InvalidArgument;
        }

        if ((value->Flags & CSharpValueFlags.ManagedOwned) != 0)
        {
            NativeMemory.Free((void*)value->Payload0);
        }

        *value = default;
        return CSharpStatus.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus QueryExtensionExport(CSharpUtf8Span name, uint minimumVersion, void** api)
    {
        if (api is null)
        {
            return Fail(CSharpStatus.InvalidArgument, "The extension output pointer is null.");
        }

        *api = null;
        string extension = Decode(name);
        if (extension == "Plasma.ImmutableGenerations" && minimumVersion <= 1)
        {
            *api = GetGenerationApi(1);
            return CSharpStatus.Success;
        }
        if (extension == "Plasma.Generation" && minimumVersion <= 2)
        {
            *api = GetGenerationApi(minimumVersion);
            return CSharpStatus.Success;
        }
        if (extension == "Plasma.Lifecycle" && minimumVersion <= 1)
        {
            *api = GetLifecycleApi();
            return CSharpStatus.Success;
        }
        if (extension == "Plasma.ReloadState" && minimumVersion <= 1)
        {
            *api = GetReloadStateApi();
            return CSharpStatus.Success;
        }
        if (extension == "Plasma.HotReload" && minimumVersion <= 1)
        {
            *api = GetHotReloadApi();
            return CSharpStatus.Success;
        }

        if (extension == "Plasma.Console" && minimumVersion <= 1)
        {
            *api = GetConsoleApi();
            return CSharpStatus.Success;
        }

        return Fail(CSharpStatus.Unsupported,
            $"Managed C# extension '{Decode(name)}' version {minimumVersion} is not available.");
    }

    /// <summary>
    /// The console table lives in unmanaged memory so its address is stable for the process. A static
    /// managed field would move, and native code holds this pointer for as long as the host lives.
    /// </summary>
    private static void* GetConsoleApi()
    {
        lock (Sync)
        {
            if (s_consoleApi is null)
            {
                var api = (ManagedConsoleApiV1*)NativeMemory.AllocZeroed((nuint)sizeof(ManagedConsoleApiV1));
                api->Size = (uint)sizeof(ManagedConsoleApiV1);
                api->Version = 1;
                api->InvokeCommand = &InvokeConsoleCommandExport;
                api->DrawTool = &DrawConsoleToolExport;
                s_consoleApi = api;
            }

            return s_consoleApi;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus InvokeConsoleCommandExport(
        ulong generationId, ulong commandId, CSharpValue* arguments, uint argumentCount)
    {
        using var call = new RuntimeCall();
        try
        {
            if (arguments is null && argumentCount != 0)
            {
                return Fail(CSharpStatus.InvalidArgument, "Console command arguments are null.");
            }

            ScriptCommandDescriptor command;
            lock (Sync)
            {
                if (!Generations.TryGetValue(generationId, out Generation? generation))
                {
                    return Fail(CSharpStatus.GenerationNotFound,
                        $"C# generation {generationId} was not found.");
                }

                if (!generation.Commands.TryGetValue(commandId, out command!))
                {
                    return Fail(CSharpStatus.MemberNotFound,
                        $"C# console command 0x{commandId:X16} was not found in generation {generationId}.");
                }
            }

            if (argumentCount != command.Parameters.Count)
            {
                return Fail(CSharpStatus.InvalidArgument,
                    $"Console command '{command.Name}' expects {command.Parameters.Count} argument(s), got {argumentCount}.");
            }

            object?[] values = argumentCount == 0 ? [] : new object?[argumentCount];
            for (int index = 0; index < values.Length; ++index)
            {
                if (!TryConvertCommandArgument(
                        arguments[index], command.Parameters[index], out object? value))
                {
                    return Fail(CSharpStatus.InvalidValue,
                        $"Console command '{command.Name}' argument {index} could not be converted to {command.Parameters[index]}.");
                }

                values[index] = value;
            }

            using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId))
            {
                command.Invoke(values);
            }
            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus DrawConsoleToolExport(ulong generationId, ulong toolId)
    {
        using var call = new RuntimeCall();
        try
        {
            ConsoleTool tool;
            lock (Sync)
            {
                if (!Generations.TryGetValue(generationId, out Generation? generation))
                {
                    return Fail(CSharpStatus.GenerationNotFound,
                        $"C# generation {generationId} was not found.");
                }

                if (!generation.Tools.TryGetValue(toolId, out tool!))
                {
                    return Fail(CSharpStatus.MemberNotFound,
                        $"C# console tool 0x{toolId:X16} was not found in generation {generationId}.");
                }
            }

            // Draws inside the console's ImGui frame. An exception must come back as a status: the
            // native side is mid-frame and unwinding through it would take the console with it.
            using (ScriptGenerationScope.Scope genScope = ScriptGenerationScope.Enter(generationId))
            {
                tool.OnDraw();
            }
            return CSharpStatus.Success;
        }
        catch (Exception exception)
        {
            return Fail(CSharpStatus.ManagedException, exception);
        }
    }

    private static bool TryConvertCommandArgument(
        CSharpValue value, ScriptCommandParameterKind kind, out object? converted)
    {
        converted = null;

        switch (kind)
        {
            case ScriptCommandParameterKind.Bool:
                converted = value.Kind switch
                {
                    CSharpValueKind.Boolean => value.Payload0 != 0,
                    CSharpValueKind.Int64 => (long)value.Payload0 != 0,
                    CSharpValueKind.UInt64 => value.Payload0 != 0,
                    _ => null,
                };
                break;

            case ScriptCommandParameterKind.Int:
                converted = value.Kind switch
                {
                    CSharpValueKind.Int64 => (int)(long)value.Payload0,
                    CSharpValueKind.UInt64 => (int)value.Payload0,
                    CSharpValueKind.Double => (int)BitConverter.UInt64BitsToDouble(value.Payload0),
                    CSharpValueKind.Boolean => value.Payload0 != 0 ? 1 : 0,
                    _ => null,
                };
                break;

            case ScriptCommandParameterKind.UInt:
                converted = value.Kind switch
                {
                    CSharpValueKind.Int64 => (uint)(long)value.Payload0,
                    CSharpValueKind.UInt64 => (uint)value.Payload0,
                    CSharpValueKind.Double => (uint)BitConverter.UInt64BitsToDouble(value.Payload0),
                    CSharpValueKind.Boolean => value.Payload0 != 0 ? 1u : 0u,
                    _ => null,
                };
                break;

            case ScriptCommandParameterKind.Float:
                converted = value.Kind switch
                {
                    CSharpValueKind.Double => (float)BitConverter.UInt64BitsToDouble(value.Payload0),
                    CSharpValueKind.Int64 => (float)(long)value.Payload0,
                    CSharpValueKind.UInt64 => (float)value.Payload0,
                    _ => null,
                };
                break;

            case ScriptCommandParameterKind.Double:
                converted = value.Kind switch
                {
                    CSharpValueKind.Double => BitConverter.UInt64BitsToDouble(value.Payload0),
                    CSharpValueKind.Int64 => (double)(long)value.Payload0,
                    CSharpValueKind.UInt64 => (double)value.Payload0,
                    _ => null,
                };
                break;

            case ScriptCommandParameterKind.String:
                converted = value.Kind == CSharpValueKind.Utf8String
                    ? Decode(new CSharpUtf8Span
                    {
                        Data = (byte*)value.Payload0,
                        Length = checked((uint)value.Payload1),
                    })
                    : null;
                break;
        }

        return converted is not null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CSharpStatus RunM0ProbeExport(long input, long* output)
    {
        if (output is null)
        {
            return Fail(CSharpStatus.InvalidArgument, "The M0 probe output pointer is null.");
        }

        if (!s_initialized || s_nativeM0Probe == null)
        {
            return Fail(CSharpStatus.NotInitialized, "The native M0 probe callback is unavailable.");
        }

        return s_nativeM0Probe(input, output);
    }

    private static CSharpStatus UnloadGenerationCore(ulong generationId, out CSharpUnloadReport report)
    {
        report = new CSharpUnloadReport
        {
            Size = (uint)sizeof(CSharpUnloadReport),
            Version = 1,
        };

        UnloadTicket? ticket = BeginUnload(generationId, out uint liveInstances, out CSharpStatus status);
        report.LiveInstances = liveInstances;
        if (ticket is null)
        {
            return status;
        }

        uint gcCycles = 0;
        while (ticket.ContextReference.IsAlive && gcCycles < MaxUnloadGcCycles)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            ++gcCycles;
        }

        report.GcCycles = gcCycles;
        report.LoadContextAlive = ticket.ContextReference.IsAlive ? 1U : 0U;
        if (report.LoadContextAlive != 0)
        {
            return Fail(CSharpStatus.UnloadIncomplete,
                $"C# generation {generationId} remained alive after {gcCycles} GC cycles.");
        }

        TryDeleteDirectory(ticket.ShadowDirectory);
        return CSharpStatus.Success;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UnloadTicket? BeginUnload(
        ulong generationId,
        out uint liveInstances,
        out CSharpStatus status)
    {
        Generation generation;
        lock (Sync)
        {
            if (!Generations.TryGetValue(generationId, out generation!))
            {
                liveInstances = 0;
                status = Fail(CSharpStatus.GenerationNotFound, $"C# generation {generationId} was not found.");
                return null;
            }

            liveInstances = checked((uint)Instances.Values.Count(instance => instance.GenerationId == generationId));
            if (liveInstances != 0)
            {
                status = Fail(CSharpStatus.GenerationInUse,
                    $"C# generation {generationId} still owns {liveInstances} live instance(s).");
                return null;
            }

            Generations.Remove(generationId);
        }

        // trackResurrection: true so IsAlive stays true until AssemblyLoadContext's finalizer completes
        // and native loader state + shadow-copy file locks are actually released.
        WeakReference contextReference = new(generation.LoadContext, trackResurrection: true);
        string shadowDirectory = generation.ShadowDirectory;
        string assemblyName = generation.AssemblyName;
        IReadOnlyList<string> unloadErrors = generation.ReleaseAndUnload();
        status = CSharpStatus.Success;
        return new UnloadTicket(generationId, assemblyName, contextReference, shadowDirectory, unloadErrors);
    }

    private static string FormatScriptException(
        string operation,
        ulong requestedInstanceId,
        Instance? instance,
        Exception exception)
    {
        string sourceLocation = FindUserSourceLocation(exception) is { } location
            ? $" Source: {location}."
            : string.Empty;

        if (instance is null)
        {
            return $"{operation} failed for instance 0x{requestedInstanceId:X16}; " +
                   $"the instance context was unavailable.{sourceLocation}" +
                   $"{Environment.NewLine}{exception}";
        }

        ComponentScript script = instance.Script;
        string recovery = exception.Data["Plasma.UpdatePaused"] is string paused ? $" {paused}" : string.Empty;
        return $"{operation} failed.{sourceLocation}{recovery} " +
               $"Generation=0x{instance.GenerationId:X16}; " +
               $"ManagedType='{instance.Type.ManagedName}'; " +
               $"Instance=0x{instance.Id:X16}; " +
               $"Owner={FormatObjectHandle(script.Owner.Native)}; " +
               $"World={FormatObjectHandle(script.World.Native)}; " +
               $"OwnerComponent={FormatObjectHandle(script.OwnerComponent.Native)}." +
               $"{Environment.NewLine}{exception}";
    }

    private static string? FindUserSourceLocation(Exception exception)
    {
        string? fallbackLocation = null;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (fallbackLocation is null &&
                current.Data["Plasma.ScriptSourceFile"] is string sourceFile &&
                current.Data["Plasma.ScriptSourceLine"] is int sourceLine &&
                sourceLine > 0)
            {
                fallbackLocation = current.Data["Plasma.ScriptSourceColumn"] is int sourceColumn &&
                                   sourceColumn > 0
                    ? $"{sourceFile}({sourceLine},{sourceColumn})"
                    : $"{sourceFile}({sourceLine})";
            }

            var stackTrace = new StackTrace(current, fNeedFileInfo: true);
            foreach (StackFrame frame in stackTrace.GetFrames())
            {
                string? file = frame.GetFileName();
                int line = frame.GetFileLineNumber();
                if (string.IsNullOrWhiteSpace(file) || line <= 0)
                {
                    continue;
                }

                string portablePath = file.Replace('\\', '/');
                if (portablePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                    portablePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                    portablePath.Contains("/Plasma.ScriptCore/", StringComparison.OrdinalIgnoreCase) ||
                    portablePath.Contains("/Plasma.ManagedHost/", StringComparison.OrdinalIgnoreCase) ||
                    portablePath.Contains("/Plasma.Engine.Generator/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int column = frame.GetFileColumnNumber();
                return column > 0
                    ? $"{file}({line},{column})"
                    : $"{file}({line})";
            }
        }

        return fallbackLocation;
    }

    private static string FormatObjectHandle(NativeObject value) =>
        $"{value.Kind}:0x{value.Id:X16}@0x{value.Generation:X16}";

    private static bool TryGetInstance(
        ulong instanceId,
        out Instance instance,
        out CSharpStatus status)
    {
        lock (Sync)
        {
            if (Instances.TryGetValue(instanceId, out Instance? found))
            {
                instance = found;
                status = CSharpStatus.Success;
                return true;
            }
        }

        instance = null!;
        status = Fail(CSharpStatus.InstanceNotFound, $"C# instance {instanceId} was not found.");
        return false;
    }

    private static IReadOnlyList<ScriptTypeDescriptor> DiscoverDescriptors(Assembly assembly)
    {
        var descriptors = new SortedDictionary<ulong, ScriptTypeDescriptor>();
        foreach (Type providerType in assembly.GetTypes()
                     .Where(type => !type.IsAbstract && typeof(IScriptDescriptorProvider).IsAssignableFrom(type))
                     .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (Activator.CreateInstance(providerType) is not IScriptDescriptorProvider provider)
            {
                continue;
            }

            foreach (ScriptTypeDescriptor descriptor in provider.GetDescriptors()
                         .OrderBy(descriptor => descriptor.Id))
            {
                if (!descriptors.TryAdd(descriptor.Id, descriptor))
                {
                    throw new InvalidDataException(
                        $"Duplicate C# script type ID 0x{descriptor.Id:X16} in '{assembly.FullName}'.");
                }
            }
        }

        if (descriptors.Count == 0)
        {
            throw new InvalidDataException(
                $"Assembly '{assembly.FullName}' did not expose an {nameof(IScriptDescriptorProvider)}.");
        }

        return [.. descriptors.Values];
    }

    /// <summary>
    /// Collects the console commands the generator emitted. Unlike script descriptors, none is a
    /// perfectly normal answer: most projects declare no console commands at all.
    /// </summary>
    private static IReadOnlyList<ScriptCommandDescriptor> DiscoverCommands(Assembly assembly)
    {
        var commands = new SortedDictionary<ulong, ScriptCommandDescriptor>();
        foreach (Type providerType in assembly.GetTypes()
                     .Where(type => !type.IsAbstract && typeof(IScriptCommandProvider).IsAssignableFrom(type))
                     .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (Activator.CreateInstance(providerType) is not IScriptCommandProvider provider)
            {
                continue;
            }

            foreach (ScriptCommandDescriptor command in provider.GetCommands().OrderBy(command => command.Id))
            {
                if (!commands.TryAdd(command.Id, command))
                {
                    throw new InvalidDataException(
                        $"Duplicate C# console command '{command.Name}' in '{assembly.FullName}'.");
                }
            }
        }

        return [.. commands.Values];
    }

    /// <summary>
    /// Instantiates the console tools the generator emitted. One instance per generation, created
    /// here so a tool can hold state across frames and be torn down with its load context.
    /// </summary>
    private static Dictionary<ulong, ConsoleTool> DiscoverTools(Assembly assembly,
        out List<(ulong Id, string Name, string Category, bool Pinned)> descriptors)
    {
        var tools = new Dictionary<ulong, ConsoleTool>();
        descriptors = [];

        foreach (Type providerType in assembly.GetTypes()
                     .Where(type => !type.IsAbstract && typeof(IScriptToolProvider).IsAssignableFrom(type))
                     .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (Activator.CreateInstance(providerType) is not IScriptToolProvider provider)
            {
                continue;
            }

            foreach (ScriptToolDescriptor descriptor in provider.GetTools().OrderBy(tool => tool.Id))
            {
                if (tools.ContainsKey(descriptor.Id))
                {
                    throw new InvalidDataException(
                        $"Duplicate C# console tool '{descriptor.Name}' in '{assembly.FullName}'.");
                }

                ConsoleTool tool = descriptor.Create();
                tools.Add(descriptor.Id, tool);
                descriptors.Add((descriptor.Id, descriptor.Name, descriptor.Category, descriptor.Pinned));
                tool.OnRegistered();
            }
        }

        return tools;
    }

    private static byte[] BuildManifest(
        ulong generationId,
        Assembly assembly,
        IReadOnlyList<ScriptTypeDescriptor> descriptors,
        IReadOnlyList<ScriptCommandDescriptor> commands,
        IReadOnlyList<(ulong Id, string Name, string Category, bool Pinned)> tools)
    {
        var manifest = new
        {
            abiVersion = AbiVersion,
            valueLayoutVersion = ValueLayoutVersion,
            generation = HexId(generationId),
            assembly = assembly.GetName().Name,
            commands = commands.Select(command => new
            {
                id = HexId(command.Id),
                name = command.Name,
                help = command.Help,
                parameters = command.Parameters.Select(static parameter => (uint)parameter),
            }),
            tools = tools.Select(tool => new
            {
                id = HexId(tool.Id),
                name = tool.Name,
                category = tool.Category,
                pinned = tool.Pinned,
            }),
            types = descriptors.Select(type => new
            {
                id = HexId(type.Id),
                persistentId = type.PersistentId,
                managedName = type.ManagedName,
                lifecycle = type.Lifecycle.Keys
                    .OrderBy(method => method)
                    .Select(method => new { id = HexId((ulong)method), name = method.ToString() }),
                fields = type.Fields.Values
                    .OrderBy(field => field.Id)
                    .Select(field => new
                    {
                        id = HexId(field.Id),
                        field.Name,
                        managedType = field.ValueType.FullName,
                        defaultValue = field.DefaultValue?.ToString(),
                        editorMetadata = field.EditorMetadata
                            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                            .ToDictionary(pair => pair.Key, pair => pair.Value),
                    }),
                messages = type.Messages.Values
                    .OrderBy(message => message.Id)
                    .Select(message => new
                    {
                        id = HexId(message.Id),
                        nativeTypeName = message.NativeTypeName,
                    }),
                functions = type.Functions.Values
                    .OrderBy(function => function.Id)
                    .Select(function => new
                    {
                        id = HexId(function.Id),
                        name = function.Name,
                        returnType = function.ReturnType.FullName,
                        parameters = function.Parameters.Select(parameter => new
                        {
                            name = parameter.Name,
                            managedType = parameter.Type.FullName,
                        }),
                    }),
            }),
        };

        return JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = null,
        });
    }

    private static string HexId(ulong value) =>
        value.ToString("X16", CultureInfo.InvariantCulture);

    private static string ShadowCopyAssemblyDirectory(string assemblyPath, string shadowDirectory)
    {
        ValidateShadowCopyLocation(assemblyPath, shadowDirectory);

        string sourceDirectory = Path.GetFullPath(Path.GetDirectoryName(assemblyPath)
            ?? throw new InvalidDataException($"Assembly path '{assemblyPath}' has no parent directory."));
        string destinationDirectory = Path.GetFullPath(shadowDirectory);
        // The directory can still hold the copy of an earlier process that had the same id. A file left over from it (say a
        // deps.json the new build no longer has) would change the dependency fingerprint and turn every in-place update of
        // this generation into a full reload.
        if (Directory.Exists(destinationDirectory))
            Directory.Delete(destinationDirectory, recursive: true);
        Directory.CreateDirectory(destinationDirectory);
        foreach (string sourcePath in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(sourceDirectory, sourcePath);
            string targetPath = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(sourcePath, targetPath, overwrite: true);
        }

        return Path.Combine(destinationDirectory, Path.GetFileName(assemblyPath));
    }

    private static void ValidateShadowCopyLocation(string assemblyPath, string shadowDirectory)
    {
        string sourceDirectory = Path.GetFullPath(Path.GetDirectoryName(assemblyPath)
            ?? throw new InvalidDataException($"Assembly path '{assemblyPath}' has no parent directory."));
        string destinationDirectory = Path.GetFullPath(shadowDirectory);
        string sourcePrefix = Path.TrimEndingDirectorySeparator(sourceDirectory) +
                              Path.DirectorySeparatorChar;
        string destinationPrefix = Path.TrimEndingDirectorySeparator(destinationDirectory) +
                                   Path.DirectorySeparatorChar;
        if (destinationPrefix.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Shadow-copy directory '{destinationDirectory}' must not be inside assembly directory '{sourceDirectory}'.");
        }
    }

    private static CSharpStatus AllocateBuffer(ReadOnlySpan<byte> bytes, CSharpBuffer* buffer)
    {
        if (buffer is null)
        {
            return CSharpStatus.InvalidArgument;
        }

        void* allocation = NativeMemory.Alloc((nuint)bytes.Length + 1);
        if (allocation is null)
        {
            throw new OutOfMemoryException();
        }

        bytes.CopyTo(new Span<byte>(allocation, bytes.Length));
        ((byte*)allocation)[bytes.Length] = 0;
        *buffer = new CSharpBuffer
        {
            Data = allocation,
            Size = checked((uint)bytes.Length),
            Capacity = checked((uint)bytes.Length + 1),
            OwnerToken = BufferOwnerToken,
        };
        return CSharpStatus.Success;
    }

    private static object? ConvertFromValue(CSharpValue value, Type targetType)
    {
        if (value.Kind == CSharpValueKind.Null)
        {
            return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null
                ? throw new InvalidValueException($"Null cannot be assigned to '{targetType}'.")
                : null;
        }

        Type effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (effectiveType.IsDefined(typeof(PlasmaMessageAttribute), inherit: false))
        {
            if (value.Kind != CSharpValueKind.UInt64)
            {
                throw new InvalidValueException(
                    $"Custom C# message '{targetType}' requires a managed registry token, " +
                    $"not C# ABI value kind '{value.Kind}'.");
            }

            return ManagedMessageRegistry.Resolve(value.Payload0, effectiveType);
        }

        if (effectiveType.IsDefined(typeof(GeneratedMessageAttribute), inherit: false))
        {
            return DeserializeGeneratedMessage(value, effectiveType);
        }

        if (value.Kind == CSharpValueKind.ObjectHandle)
        {
            return ConvertObjectHandle(value, effectiveType);
        }

        if (value.Kind == CSharpValueKind.ByteSpan)
        {
            return ConvertBlittableValue(value, effectiveType);
        }

        object raw = value.Kind switch
        {
            CSharpValueKind.Boolean => value.Payload0 != 0,
            CSharpValueKind.Int64 => unchecked((long)value.Payload0),
            CSharpValueKind.UInt64 => value.Payload0,
            CSharpValueKind.Double => BitConverter.Int64BitsToDouble(unchecked((long)value.Payload0)),
            CSharpValueKind.Utf8String => Decode((byte*)value.Payload0, checked((uint)value.Payload1)),
            _ => throw new InvalidValueException($"C# value kind '{value.Kind}' is not supported for managed input."),
        };

        if (effectiveType.IsInstanceOfType(raw))
        {
            return raw;
        }

        if (effectiveType.IsEnum)
        {
            object underlying = Convert.ChangeType(raw, Enum.GetUnderlyingType(effectiveType), CultureInfo.InvariantCulture);
            return Enum.ToObject(effectiveType, underlying);
        }

        try
        {
            return Convert.ChangeType(raw, effectiveType, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException)
        {
            throw new InvalidValueException(
                $"Cannot convert C# ABI value kind '{value.Kind}' to '{targetType}'.", exception);
        }
    }

    private static CSharpStatus ConvertToValue(object? managedValue, CSharpValue* value)
    {
        *value = default;
        switch (managedValue)
        {
            case null:
                value->Kind = CSharpValueKind.Null;
                return CSharpStatus.Success;
            case bool boolean:
                value->Kind = CSharpValueKind.Boolean;
                value->Payload0 = boolean ? 1UL : 0UL;
                return CSharpStatus.Success;
            case byte or sbyte or short or int or long:
                value->Kind = CSharpValueKind.Int64;
                value->Payload0 = unchecked((ulong)Convert.ToInt64(managedValue, CultureInfo.InvariantCulture));
                return CSharpStatus.Success;
            case ushort or uint or ulong:
                value->Kind = CSharpValueKind.UInt64;
                value->Payload0 = Convert.ToUInt64(managedValue, CultureInfo.InvariantCulture);
                return CSharpStatus.Success;
            case float or double:
                value->Kind = CSharpValueKind.Double;
                value->Payload0 = unchecked((ulong)BitConverter.DoubleToInt64Bits(
                    Convert.ToDouble(managedValue, CultureInfo.InvariantCulture)));
                return CSharpStatus.Success;
            case Enum enumeration:
                return ConvertToValue(Convert.ChangeType(
                    enumeration,
                    Enum.GetUnderlyingType(enumeration.GetType()),
                    CultureInfo.InvariantCulture), value);
            case string text:
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                void* allocation = NativeMemory.Alloc((nuint)bytes.Length + 1);
                if (allocation is null)
                {
                    throw new OutOfMemoryException();
                }
                bytes.CopyTo(new Span<byte>(allocation, bytes.Length));
                ((byte*)allocation)[bytes.Length] = 0;
                value->Kind = CSharpValueKind.Utf8String;
                value->Flags = CSharpValueFlags.ManagedOwned;
                value->Payload0 = (ulong)allocation;
                value->Payload1 = checked((ulong)bytes.Length);
                return CSharpStatus.Success;
            case Time time:
                return AllocateBlittableValue(time, value);
            case Angle angle:
                return AllocateBlittableValue(angle, value);
            case Vec2 vector2:
                return AllocateBlittableValue(vector2, value);
            case Vec2U32 vector2U32:
                return AllocateBlittableValue(vector2U32, value);
            case Vec3 vector3:
                return AllocateBlittableValue(vector3, value);
            case Vec4 vector4:
                return AllocateBlittableValue(vector4, value);
            case Quat quaternion:
                return AllocateBlittableValue(quaternion, value);
            case Color color:
                return AllocateBlittableValue(color, value);
            case Transform transform:
                return AllocateBlittableValue(transform, value);
            case NativeObject nativeObject:
                return ConvertNativeObjectToValue(nativeObject, value);
            case World world:
                return ConvertNativeObjectToValue(world.Native, value);
            case GameObject gameObject:
                return ConvertNativeObjectToValue(gameObject.Native, value);
            case Component component:
                return ConvertNativeObjectToValue(component.Native, value);
            default:
                throw new InvalidValueException(
                    $"Managed value type '{managedValue.GetType()}' is not supported by C# ABI value layout v2.");
        }
    }

    private static object DeserializeGeneratedMessage(CSharpValue value, Type targetType)
    {
        if (value.Kind is not (CSharpValueKind.Utf8String or CSharpValueKind.ByteSpan))
        {
            throw new InvalidValueException(
                $"Generated message '{targetType}' requires UTF-8 JSON, not C# ABI value kind '{value.Kind}'.");
        }

        if (value.Payload0 == 0 && value.Payload1 != 0)
        {
            throw new InvalidValueException(
                $"Generated message '{targetType}' has a null JSON pointer with a non-zero byte count.");
        }

        ReadOnlySpan<byte> json = new(
            (void*)value.Payload0,
            checked((int)value.Payload1));
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new GeneratedMessageJsonConverterFactory());
        try
        {
            JsonTypeInfo messageTypeInfo =
                JsonTypeInfo.CreateJsonTypeInfo(targetType, options);
            object? message = JsonSerializer.Deserialize(json, messageTypeInfo);
            return message ?? throw new InvalidValueException(
                $"UTF-8 JSON decoded to null for generated message '{targetType}'.");
        }
        catch (JsonException exception)
        {
            throw new InvalidValueException(
                $"Invalid UTF-8 JSON for generated message '{targetType}': {exception.Message}",
                exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidValueException(
                $"Generated message '{targetType}' cannot be deserialized from UTF-8 JSON: {exception.Message}",
                exception);
        }
    }

    private static bool IsComponentWrapper(Type type) =>
        type.IsValueType && type.GetInterfaces().Any(static candidate =>
            candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(INativeComponent<>));

    private static bool IsNativeObjectType(Type type) =>
        type == typeof(NativeObject) || type == typeof(World) || type == typeof(GameObject) ||
        type == typeof(Component) || IsComponentWrapper(type);

    private static object ConvertObjectHandle(CSharpValue value, Type targetType)
    {
        bool componentWrapper = IsComponentWrapper(targetType);
        NativeObjectKind expectedKind = targetType == typeof(World)
            ? NativeObjectKind.World
            : targetType == typeof(GameObject)
                ? NativeObjectKind.GameObject
                : targetType == typeof(Component) || componentWrapper
                    ? NativeObjectKind.Component
                    : NativeObjectKind.ReflectedObject;
        uint encodedKind = ((uint)value.Flags >> 8) & 0xFFu;
        NativeObjectKind kind = encodedKind is >= (uint)NativeObjectKind.World
            and <= (uint)NativeObjectKind.ReflectedObject
                ? (NativeObjectKind)encodedKind
                : expectedKind;
        if (targetType != typeof(NativeObject) && kind != expectedKind)
        {
            throw new InvalidValueException(
                $"C# ABI object kind '{kind}' cannot be assigned to managed type '{targetType}'.");
        }
        var nativeObject = new NativeObject(value.Payload0, value.Payload1, kind);

        if (targetType == typeof(NativeObject))
        {
            return nativeObject;
        }
        if (targetType == typeof(World))
        {
            return new World(nativeObject);
        }
        if (targetType == typeof(GameObject))
        {
            return new GameObject(nativeObject);
        }
        if (targetType == typeof(Component))
        {
            return new Component(nativeObject);
        }

        // A typed component field (an engine component wrapper generated into the game assembly).
        if (componentWrapper)
        {
            return Activator.CreateInstance(targetType, nativeObject)
                ?? throw new InvalidValueException($"Could not create component wrapper '{targetType}'.");
        }

        throw new InvalidValueException(
            $"C# ABI object handle cannot be converted to managed type '{targetType}'.");
    }

    private static object ConvertBlittableValue(CSharpValue value, Type targetType)
    {
        if (targetType == typeof(Time))
        {
            return ReadBlittableValue<Time>(value);
        }
        if (targetType == typeof(Angle))
        {
            return ReadBlittableValue<Angle>(value);
        }
        if (targetType == typeof(Vec2))
        {
            return ReadBlittableValue<Vec2>(value);
        }
        if (targetType == typeof(Vec2U32))
        {
            return ReadBlittableValue<Vec2U32>(value);
        }
        if (targetType == typeof(Vec3))
        {
            return ReadBlittableValue<Vec3>(value);
        }
        if (targetType == typeof(Vec4))
        {
            return ReadBlittableValue<Vec4>(value);
        }
        if (targetType == typeof(Quat))
        {
            return ReadBlittableValue<Quat>(value);
        }
        if (targetType == typeof(Color))
        {
            return ReadBlittableValue<Color>(value);
        }
        if (targetType == typeof(Transform))
        {
            return ReadBlittableValue<Transform>(value);
        }

        throw new InvalidValueException(
            $"C# ABI byte span cannot be converted to managed type '{targetType}'.");
    }

    private static T ReadBlittableValue<T>(CSharpValue value)
        where T : unmanaged
    {
        uint expectedSize = checked((uint)sizeof(T));
        if (value.Payload0 == 0 || value.Payload1 != expectedSize)
        {
            throw new InvalidValueException(
                $"C# ABI byte span for '{typeof(T)}' must contain exactly {expectedSize} bytes.");
        }

        return Unsafe.ReadUnaligned<T>((void*)value.Payload0);
    }

    private static CSharpStatus AllocateBlittableValue<T>(T managedValue, CSharpValue* value)
        where T : unmanaged
    {
        uint size = checked((uint)sizeof(T));
        void* allocation = NativeMemory.Alloc(size);
        if (allocation is null)
        {
            throw new OutOfMemoryException();
        }

        Unsafe.WriteUnaligned(allocation, managedValue);
        value->Kind = CSharpValueKind.ByteSpan;
        value->Flags = CSharpValueFlags.ManagedOwned;
        value->Payload0 = (ulong)allocation;
        value->Payload1 = size;
        return CSharpStatus.Success;
    }

    private static CSharpStatus ConvertNativeObjectToValue(
        NativeObject nativeObject,
        CSharpValue* value)
    {
        if (!nativeObject.IsValid)
        {
            value->Kind = CSharpValueKind.Null;
            return CSharpStatus.Success;
        }

        value->Kind = CSharpValueKind.ObjectHandle;
        value->Flags = (CSharpValueFlags)((uint)nativeObject.Kind << 8);
        value->Payload0 = nativeObject.Id;
        value->Payload1 = nativeObject.Generation;
        return CSharpStatus.Success;
    }

    private static string Decode(CSharpUtf8Span span) => Decode(span.Data, span.Length);

    private static string Decode(byte* data, uint length)
    {
        if (data is null || length == 0)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(data, checked((int)length)));
    }

    private static CSharpStatus Fail(CSharpStatus status, Exception exception) =>
        Fail(status, exception.ToString());

    private static CSharpStatus Fail(CSharpStatus status, string message)
    {
        s_lastError = message;
        return status;
    }

    private static void Log(CSharpLogLevel level, string message)
    {
        if (!s_initialized || s_nativeApi.Log == null)
        {
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(message);
        fixed (byte* data = bytes)
        {
            var span = new CSharpUtf8Span
            {
                Data = data,
                Length = checked((uint)bytes.Length),
            };
            _ = s_nativeApi.Log(level, span);
        }
    }

    // Immutable generations load in place and have no shadow directory, so an empty path is normal here.
    // Callers include the retirement timer, where an escaping exception would end the process.
    internal static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private sealed class Generation
    {
        public Generation(
            ulong id,
            string assemblyName,
            GenerationLoadContext loadContext,
            string shadowDirectory,
            IReadOnlyList<ScriptTypeDescriptor> descriptors,
            IReadOnlyList<ScriptCommandDescriptor> commands,
            Dictionary<ulong, ConsoleTool> tools,
            LifecycleData lifecycle,
            byte[] manifest)
        {
            Id = id;
            AssemblyName = assemblyName;
            LoadContext = loadContext;
            ShadowDirectory = shadowDirectory;
            Types = descriptors.ToDictionary(descriptor => descriptor.Id);
            Commands = commands.ToDictionary(command => command.Id);
            Tools = tools;
            Lifecycle = lifecycle;
            Manifest = manifest;
        }

        public ulong Id { get; }
        public string AssemblyName { get; }
        public Assembly? Assembly { get; set; }
        public Guid BaseMvid { get; set; }
        public Guid CurrentMvid { get; set; }
        public int DeltaSequence { get; set; }
        public List<string> AppliedDeltaHashes { get; } = [];
        public string DependencyFingerprint { get; set; } = string.Empty;
        public bool UpdateFailed { get; set; }
        public bool DeinitializingNotified { get; set; }
        public bool InitializingNotified { get; set; }
        public GenerationLoadContext LoadContext { get; private set; }
        public string ShadowDirectory { get; }
        public Dictionary<ulong, ScriptTypeDescriptor> Types { get; private set; }
        public Dictionary<ulong, ScriptCommandDescriptor> Commands { get; private set; }
        public Dictionary<ulong, ConsoleTool> Tools { get; private set; }
        public LifecycleData Lifecycle { get; private set; }
        public byte[] Manifest { get; private set; }

        public IReadOnlyList<string> ReleaseAndUnload()
        {
            GenerationLoadContext context = LoadContext;
            LifecycleData lifecycle = Lifecycle;

            // Run [OnCodeUnloading] in reverse order and release generation-owned clients first
            // while the load context is still valid. Failures are isolated and never block unload.
            List<string> unloadErrors = InvokeCodeUnloadingIsolated(Id, lifecycle);

            foreach (ConsoleTool tool in Tools.Values)
            {
                try
                {
                    tool.OnUnregistered();
                }
                catch (Exception exception)
                {
                    // A tool that throws on the way out must not block the unload; the load context
                    // has to go regardless.
                    Plasma.Log.Error(exception);
                }
            }

            Types = [];
            Assembly = null;
            Commands = [];
            Tools = [];
            Lifecycle = LifecycleData.Empty;
            Manifest = [];
            LoadContext = null!;
            context.Unload();
            ClearRuntimeTypeCaches();
            return unloadErrors;
        }
    }

    private sealed record Instance(
        ulong Id,
        ulong GenerationId,
        ScriptTypeDescriptor Type,
        ComponentScript Script)
    {
        public Guid? FailedUpdateMvid { get; set; }
    }

    private sealed record UnloadTicket(
        ulong GenerationId,
        string AssemblyName,
        WeakReference ContextReference,
        string ShadowDirectory,
        IReadOnlyList<string> UnloadErrors);

    private sealed class InvalidValueException : Exception
    {
        public InvalidValueException(string message)
            : base(message)
        {
        }

        public InvalidValueException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class GeneratedMessageJsonConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert.IsDefined(typeof(GeneratedMessageAttribute), inherit: false);

        public override JsonConverter CreateConverter(
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            _ = options;
            return new GeneratedMessageJsonConverter(typeToConvert);
        }
    }

    private sealed class GeneratedMessageJsonConverter : JsonConverter<object>
    {
        private readonly Type _messageType;

        public GeneratedMessageJsonConverter(Type messageType)
        {
            _messageType = messageType;
        }

        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert == _messageType;

        public override object Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException(
                    $"Generated message '{typeToConvert}' must be encoded as a JSON object.");
            }

            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            object message = Activator.CreateInstance(typeToConvert)
                ?? throw new JsonException(
                    $"Generated message '{typeToConvert}' could not be default-constructed.");

            PopulateObject(document.RootElement, typeToConvert, message, options);
            return message;
        }

        private static void PopulateObject(
            JsonElement json,
            Type targetType,
            object target,
            JsonSerializerOptions options)
        {
            foreach (PropertyInfo property in targetType.GetProperties(
                         BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.SetMethod is null ||
                    !TryGetJsonProperty(json, property.Name, out JsonElement value))
                {
                    continue;
                }

                property.SetValue(
                    target,
                    DeserializeProperty(value, property.PropertyType, options));
            }
        }

        public override void Write(
            Utf8JsonWriter writer,
            object value,
            JsonSerializerOptions options)
        {
            _ = writer;
            _ = value;
            _ = options;
            throw new NotSupportedException("Generated message JSON transport is receive-only.");
        }

        private static object? DeserializeProperty(
            JsonElement value,
            Type propertyType,
            JsonSerializerOptions options)
        {
            // The engine writes null for an empty value and for an object that no longer exists.
            if (value.ValueKind == JsonValueKind.Null)
            {
                return propertyType.IsValueType ? Activator.CreateInstance(propertyType) : null;
            }

            Type effectiveType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
            if (value.ValueKind == JsonValueKind.Object && IsNativeObjectType(effectiveType))
            {
                return ReadObjectHandle(value, effectiveType);
            }

            if (effectiveType.IsEnum)
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return Enum.Parse(effectiveType, value.GetString()!, ignoreCase: true);
                }

                Type underlyingType = Enum.GetUnderlyingType(effectiveType);
                object underlying = JsonSerializer.Deserialize(
                    value.GetRawText(),
                    underlyingType,
                    options) ?? throw new JsonException(
                    $"Could not decode enum value for '{effectiveType}'.");
                return Enum.ToObject(effectiveType, underlying);
            }

            if (effectiveType.Assembly.IsCollectible)
            {
                if (value.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException(
                        $"Collectible generated value '{effectiveType}' must be encoded as a JSON object.");
                }

                object nested = Activator.CreateInstance(effectiveType)
                    ?? throw new JsonException(
                        $"Collectible generated value '{effectiveType}' could not be default-constructed.");
                PopulateObject(value, effectiveType, nested, options);
                return nested;
            }

            return JsonSerializer.Deserialize(
                value.GetRawText(),
                propertyType,
                options);
        }

        private static object ReadObjectHandle(JsonElement value, Type targetType)
        {
            if (!TryGetJsonProperty(value, "Id", out JsonElement id) ||
                !TryGetJsonProperty(value, "Generation", out JsonElement generation) ||
                !TryGetJsonProperty(value, "Kind", out JsonElement kind))
            {
                throw new JsonException(
                    $"An object for '{targetType}' must be encoded with its Id, Generation and Kind.");
            }

            var handle = new CSharpValue
            {
                Kind = CSharpValueKind.ObjectHandle,
                Flags = (CSharpValueFlags)(kind.GetUInt32() << 8),
                Payload0 = id.GetUInt64(),
                Payload1 = generation.GetUInt64(),
            };
            return ConvertObjectHandle(handle, targetType);
        }

        private static bool TryGetJsonProperty(
            JsonElement message,
            string name,
            out JsonElement value)
        {
            foreach (JsonProperty property in message.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }
}
