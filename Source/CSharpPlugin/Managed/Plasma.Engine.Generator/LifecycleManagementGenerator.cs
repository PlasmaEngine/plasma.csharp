using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Plasma.Engine.Generator;

/// <summary>
/// Generates compile-time static-state reset helpers for <c>[AutoStaticsCleanup]</c> and a single
/// <c>IScriptLifecycleProvider</c> for code-reload and Play-mode transition callbacks so the host
/// never reflects over user assemblies during Play-mode entry or generation unload.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class LifecycleManagementGenerator : IIncrementalGenerator
{
    private const string AutoStaticsCleanupName = "Plasma.AutoStaticsCleanupAttribute";
    private const string NoAutoStaticsCleanupName = "Plasma.NoAutoStaticsCleanupAttribute";

    private static readonly (string AttributeName, string StageExpr, string ShortName)[] LifecycleAttributes =
    [
        ("Plasma.OnCodeLoadedAttribute", "global::Plasma.ScriptLifecycleStage.CodeLoaded", "OnCodeLoaded"),
        ("Plasma.OnCodeInitializingAttribute", "global::Plasma.ScriptLifecycleStage.CodeInitializing", "OnCodeInitializing"),
        ("Plasma.OnCodeDeinitializingAttribute", "global::Plasma.ScriptLifecycleStage.CodeDeinitializing", "OnCodeDeinitializing"),
        ("Plasma.OnCodeUnloadingAttribute", "global::Plasma.ScriptLifecycleStage.CodeUnloading", "OnCodeUnloading"),
        ("Plasma.OnEnteringPlayModeAttribute", "global::Plasma.ScriptLifecycleStage.EnteringPlayMode", "OnEnteringPlayMode"),
        ("Plasma.OnExitingPlayModeAttribute", "global::Plasma.ScriptLifecycleStage.ExitingPlayMode", "OnExitingPlayMode"),
    ];

    private static readonly DiagnosticDescriptor MustBePartial = new(
        "PLCS030",
        "Type using [AutoStaticsCleanup] must be partial",
        "Type '{0}' (and all enclosing types) must be declared partial so [AutoStaticsCleanup] can generate static cleanup code",
        "Plasma.Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor GenericTypeUnsupported = new(
        "PLCS031",
        "Generic type cannot use [AutoStaticsCleanup]",
        "Generic type '{0}' cannot use [AutoStaticsCleanup]; reset its static state via a non-generic [OnEnteringPlayMode] or [OnExitingPlayMode] callback",
        "Plasma.Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidCleanupMember = new(
        "PLCS032",
        "Invalid [AutoStaticsCleanup] target member",
        "Member '{0}.{1}' cannot use [AutoStaticsCleanup]: {2}",
        "Plasma.Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor ReadonlyNotClearable = new(
        "PLCS033",
        "Read-only static member cannot be auto-cleaned",
        "Static read-only member '{0}.{1}' of type '{2}' has no accessible parameterless Clear() method and cannot be reassigned; add [NoAutoStaticsCleanup] or make it writable",
        "Plasma.Scripting",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidLifecycleSignature = new(
        "PLCS034",
        "Invalid lifecycle callback signature",
        "[{2}] method '{0}.{1}' must be a non-generic static void method with no parameters",
        "Plasma.Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InaccessibleLifecycleMethod = new(
        "PLCS035",
        "Lifecycle callback is not accessible to generated provider",
        "[{2}] method '{0}.{1}' cannot be called by the generated lifecycle provider: {3}",
        "Plasma.Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor ConflictingCleanupAttributes = new(
        "PLCS036",
        "Conflicting static cleanup attributes",
        "'{0}' has both [AutoStaticsCleanup] and [NoAutoStaticsCleanup]; [NoAutoStaticsCleanup] takes precedence",
        "Plasma.Scripting",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor AssemblyCleanupSkippedNonPartial = new(
        "PLCS037",
        "Non-partial type skipped by [assembly: AutoStaticsCleanup]",
        "Type '{0}' has static state under [assembly: AutoStaticsCleanup] but is not declared partial; mark it partial or add [NoAutoStaticsCleanup]",
        "Plasma.Scripting",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<Compilation> compilationProvider = context.CompilationProvider;
        context.RegisterSourceOutput(compilationProvider, static (sourceContext, compilation) =>
            Emit(sourceContext, compilation));
    }

    private static void Emit(SourceProductionContext context, Compilation compilation)
    {
        if (compilation.GetTypeByMetadataName(AutoStaticsCleanupName) is null)
        {
            return;
        }

        int? assemblyCleanupTiming = TryGetCleanupTiming(compilation.Assembly);

        var hooks = new List<HookModel>();
        var privateHookForwarders = new Dictionary<string, PrivateForwarderBucket>(StringComparer.Ordinal);
        var cleanupBuckets = new List<CleanupTypeModel>();

        foreach (INamedTypeSymbol type in EnumerateAssemblyTypes(compilation.Assembly.GlobalNamespace)
                     .OrderBy(static t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal))
        {
            if (IsCompilerOrGeneratorType(type))
            {
                continue;
            }

            CollectLifecycleHooks(context, type, hooks, privateHookForwarders);
            CollectStaticCleanups(context, type, assemblyCleanupTiming, cleanupBuckets);
        }

        if (hooks.Count == 0 && cleanupBuckets.Count == 0)
        {
            return;
        }

        // Emit per-type partial files for static cleanups and private lifecycle hook forwarders.
        var partialOutputs = new SortedDictionary<string, PartialTypeOutput>(StringComparer.Ordinal);
        foreach (CleanupTypeModel cleanup in cleanupBuckets)
        {
            if (!partialOutputs.TryGetValue(cleanup.FullyQualifiedName, out PartialTypeOutput? output))
            {
                output = new PartialTypeOutput(cleanup.FullyQualifiedName, cleanup.SafeFileStem, cleanup.NamespaceName, cleanup.EnclosingChain, cleanup.Usings);
                partialOutputs.Add(cleanup.FullyQualifiedName, output);
            }
            output.Cleanups.Add(cleanup);
        }

        foreach (KeyValuePair<string, PrivateForwarderBucket> pair in privateHookForwarders)
        {
            if (!partialOutputs.TryGetValue(pair.Key, out PartialTypeOutput? output))
            {
                PrivateForwarderBucket bucket = pair.Value;
                output = new PartialTypeOutput(bucket.FullyQualifiedName, bucket.SafeFileStem, bucket.NamespaceName, bucket.EnclosingChain, []);
                partialOutputs.Add(pair.Key, output);
            }
            output.Forwarders.AddRange(pair.Value.Forwarders);
        }

        int fileIndex = 0;
        foreach (PartialTypeOutput output in partialOutputs.Values)
        {
            string hintName = $"PlasmaLifecyclePart_{fileIndex:D3}_{output.SafeFileStem}.g.cs";
            context.AddSource(hintName, SourceText.From(RenderPartialType(output), Encoding.UTF8));
            ++fileIndex;
        }

        hooks.Sort(static (a, b) =>
        {
            int c = a.StageOrder.CompareTo(b.StageOrder);
            if (c != 0) return c;
            c = a.Order.CompareTo(b.Order);
            if (c != 0) return c;
            c = string.Compare(a.DisplayTypeName, b.DisplayTypeName, StringComparison.Ordinal);
            if (c != 0) return c;
            return string.Compare(a.MethodName, b.MethodName, StringComparison.Ordinal);
        });

        cleanupBuckets.Sort(static (a, b) =>
        {
            int c = string.Compare(a.DisplayTypeName, b.DisplayTypeName, StringComparison.Ordinal);
            if (c != 0) return c;
            return a.Timing.CompareTo(b.Timing);
        });

        context.AddSource(
            "PlasmaGeneratedLifecycle.g.cs",
            SourceText.From(RenderProvider(hooks, cleanupBuckets), Encoding.UTF8));
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateAssemblyTypes(INamespaceSymbol ns)
    {
        foreach (INamedTypeSymbol type in ns.GetTypeMembers())
        {
            foreach (INamedTypeSymbol nested in EnumerateTypeAndNested(type))
            {
                yield return nested;
            }
        }

        foreach (INamespaceSymbol child in ns.GetNamespaceMembers())
        {
            foreach (INamedTypeSymbol type in EnumerateAssemblyTypes(child))
            {
                yield return type;
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateTypeAndNested(INamedTypeSymbol type)
    {
        yield return type;
        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            foreach (INamedTypeSymbol inner in EnumerateTypeAndNested(nested))
            {
                yield return inner;
            }
        }
    }

    private static bool IsCompilerOrGeneratorType(INamedTypeSymbol type)
    {
        if (type.IsImplicitlyDeclared || type.Name.StartsWith("<", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (AttributeData attr in type.GetAttributes())
        {
            string? fullName = attr.AttributeClass?.ToDisplayString();
            if (fullName is "System.Runtime.CompilerServices.CompilerGeneratedAttribute"
                or "System.CodeDom.Compiler.GeneratedCodeAttribute")
            {
                return true;
            }
        }

        // Skip types whose declarations live solely in generated .g.cs files.
        bool hasUserTree = false;
        foreach (SyntaxReference syntaxRef in type.DeclaringSyntaxReferences)
        {
            string path = syntaxRef.SyntaxTree.FilePath;
            if (!path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            {
                hasUserTree = true;
                break;
            }
        }

        return !hasUserTree;
    }

    private static void CollectLifecycleHooks(
        SourceProductionContext context,
        INamedTypeSymbol type,
        List<HookModel> hooks,
        Dictionary<string, PrivateForwarderBucket> privateForwarders)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }

            for (int stageIndex = 0; stageIndex < LifecycleAttributes.Length; ++stageIndex)
            {
                (string attrName, string stageExpr, string shortName) = LifecycleAttributes[stageIndex];
                AttributeData? attr = FindAttribute(method, attrName);
                if (attr is null)
                {
                    continue;
                }

                Location location = method.Locations.FirstOrDefault() ?? Location.None;
                string displayType = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

                if (!method.IsStatic || !method.ReturnsVoid || method.Parameters.Length != 0 || method.Arity != 0 || method.IsAsync)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidLifecycleSignature, location, displayType, method.Name, shortName));
                    continue;
                }

                if (HasGenericInChain(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InaccessibleLifecycleMethod, location, displayType, method.Name, shortName,
                        "containing type must not be generic"));
                    continue;
                }

                if (!IsTypeChainAccessibleFromAssembly(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InaccessibleLifecycleMethod, location, displayType, method.Name, shortName,
                        "containing type(s) must be public or internal"));
                    continue;
                }

                int order = GetOrderArgument(attr);
                string fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                bool directlyAccessible = method.DeclaredAccessibility is Accessibility.Public
                    or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal;

                string invokeExpr;
                if (directlyAccessible)
                {
                    invokeExpr = $"{fqn}.{method.Name}";
                }
                else if (IsTypeChainPartial(type))
                {
                    string forwarderName = $"__PlasmaLifecycleHook_{shortName}_{method.Name}";
                    if (!privateForwarders.TryGetValue(fqn, out PrivateForwarderBucket? bucket))
                    {
                        bucket = new PrivateForwarderBucket(
                            fqn,
                            MakeSafeFileStem(displayType),
                            GetNamespaceName(type),
                            BuildEnclosingChain(type));
                        privateForwarders.Add(fqn, bucket);
                    }
                    if (!bucket.Forwarders.Any(f => f.ForwarderName == forwarderName))
                    {
                        bucket.Forwarders.Add(new ForwarderMethod(forwarderName, method.Name));
                    }
                    invokeExpr = $"{fqn}.{forwarderName}";
                }
                else
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InaccessibleLifecycleMethod, location, displayType, method.Name, shortName,
                        "make the method public/internal or declare the containing type(s) partial"));
                    continue;
                }

                hooks.Add(new HookModel(stageIndex, stageExpr, order, displayType, method.Name, invokeExpr));
            }
        }
    }

    private static void CollectStaticCleanups(
        SourceProductionContext context,
        INamedTypeSymbol type,
        int? assemblyTiming,
        List<CleanupTypeModel> cleanupBuckets)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return;
        }

        string displayType = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        Location typeLocation = type.Locations.FirstOrDefault() ?? Location.None;

        int? typeTiming = TryGetCleanupTiming(type);
        bool typeOptOut = HasAttribute(type, NoAutoStaticsCleanupName);

        if (typeTiming.HasValue && typeOptOut)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ConflictingCleanupAttributes, typeLocation, displayType));
        }

        bool typeExplicitOptIn = typeTiming.HasValue && !typeOptOut;
        int? effectiveDefaultTiming = typeOptOut ? null : (typeTiming ?? assemblyTiming);

        var membersByTiming = new Dictionary<int, List<CleanupMemberModel>>();
        bool hasExplicitMemberOptIn = false;
        var syntaxTreesForUsings = new HashSet<SyntaxTree>();

        foreach (ISymbol member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared)
            {
                continue;
            }

            if (member is not (IFieldSymbol or IPropertySymbol or IEventSymbol))
            {
                continue;
            }

            // Skip backing fields for events/auto-properties; they are handled through the event/property symbol.
            if (member is IFieldSymbol fieldSym && fieldSym.AssociatedSymbol is not null)
            {
                continue;
            }

            int? memberTiming = TryGetCleanupTiming(member);
            bool memberOptOut = HasAttribute(member, NoAutoStaticsCleanupName);
            Location memberLoc = member.Locations.FirstOrDefault() ?? typeLocation;

            if (memberTiming.HasValue && memberOptOut)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ConflictingCleanupAttributes, memberLoc, $"{displayType}.{member.Name}"));
            }

            if (memberOptOut)
            {
                continue;
            }

            bool explicitMember = memberTiming.HasValue;
            int? chosenTiming = memberTiming ?? effectiveDefaultTiming;
            if (!chosenTiming.HasValue)
            {
                continue;
            }

            if (explicitMember)
            {
                hasExplicitMemberOptIn = true;
            }

            CleanupMemberModel? model = AnalyzeCleanupMember(
                context, type, displayType, member, explicitMember, typeExplicitOptIn, memberLoc);
            if (model is null)
            {
                continue;
            }

            if (!membersByTiming.TryGetValue(chosenTiming.Value, out List<CleanupMemberModel>? list))
            {
                list = [];
                membersByTiming.Add(chosenTiming.Value, list);
            }
            list.Add(model);

            foreach (SyntaxReference sr in member.DeclaringSyntaxReferences)
            {
                syntaxTreesForUsings.Add(sr.SyntaxTree);
            }
        }

        if (membersByTiming.Count == 0)
        {
            // Still validate explicit [AutoStaticsCleanup] on a generic or non-partial type even if it has no statics yet.
            if (typeExplicitOptIn)
            {
                if (HasGenericInChain(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(GenericTypeUnsupported, typeLocation, displayType));
                }
                else if (!IsTypeChainPartial(type))
                {
                    context.ReportDiagnostic(Diagnostic.Create(MustBePartial, typeLocation, displayType));
                }
            }
            return;
        }

        bool explicitOptIn = typeExplicitOptIn || hasExplicitMemberOptIn;

        if (HasGenericInChain(type))
        {
            if (explicitOptIn)
            {
                context.ReportDiagnostic(Diagnostic.Create(GenericTypeUnsupported, typeLocation, displayType));
            }
            return;
        }

        if (!IsTypeChainAccessibleFromAssembly(type))
        {
            if (explicitOptIn)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MustBePartial, typeLocation, displayType));
            }
            return;
        }

        if (!IsTypeChainPartial(type))
        {
            if (explicitOptIn)
            {
                context.ReportDiagnostic(Diagnostic.Create(MustBePartial, typeLocation, displayType));
            }
            else if (assemblyTiming.HasValue)
            {
                context.ReportDiagnostic(Diagnostic.Create(AssemblyCleanupSkippedNonPartial, typeLocation, displayType));
            }
            return;
        }

        string fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string safeStem = MakeSafeFileStem(displayType);
        string nsName = GetNamespaceName(type);
        List<TypeNesting> chain = BuildEnclosingChain(type);
        List<string> usings = CollectUsings(syntaxTreesForUsings);

        foreach (KeyValuePair<int, List<CleanupMemberModel>> pair in membersByTiming.OrderBy(static p => p.Key))
        {
            pair.Value.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            string methodName = membersByTiming.Count == 1
                ? "__PlasmaResetStatics"
                : pair.Key switch
                {
                    1 => "__PlasmaResetStatics_OnEnter",
                    2 => "__PlasmaResetStatics_OnExit",
                    _ => "__PlasmaResetStatics_EnterAndExit",
                };

            cleanupBuckets.Add(new CleanupTypeModel(
                fqn,
                displayType,
                safeStem,
                nsName,
                chain,
                usings,
                pair.Key,
                methodName,
                pair.Value));
        }
    }

    private static CleanupMemberModel? AnalyzeCleanupMember(
        SourceProductionContext context,
        INamedTypeSymbol containingType,
        string displayType,
        ISymbol member,
        bool explicitMember,
        bool explicitType,
        Location location)
    {
        if (member is IFieldSymbol field)
        {
            if (!field.IsStatic)
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, field.Name, "member must be static"));
                }
                return null;
            }

            if (field.IsConst)
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, field.Name, "const fields cannot be reset"));
                }
                return null;
            }

            if (field.IsReadOnly)
            {
                if (HasParameterlessMethod(field.Type, "Clear"))
                {
                    return new CleanupMemberModel(
                        field.Name,
                        CleanupActionKind.ClearOnly,
                        field.Type.IsValueType,
                        IsNullableValueType(field.Type),
                        null,
                        DisposeKind.None);
                }

                if (explicitMember || explicitType)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ReadonlyNotClearable, location, displayType, field.Name,
                        field.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
                }
                return null;
            }

            string? initializer = ExtractFieldInitializer(field);
            DisposeKind disposeKind = GetDisposeKind(field.Type);
            return new CleanupMemberModel(
                field.Name,
                CleanupActionKind.Reassign,
                field.Type.IsValueType,
                IsNullableValueType(field.Type),
                initializer,
                disposeKind);
        }

        if (member is IPropertySymbol prop)
        {
            if (!prop.IsStatic)
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, prop.Name, "property must be static"));
                }
                return null;
            }

            if (prop.IsIndexer || !IsAutoProperty(containingType, prop))
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, prop.Name, "only static auto-properties are supported"));
                }
                return null;
            }

            bool writable = prop.SetMethod is not null && !prop.SetMethod.IsInitOnly;
            if (!writable)
            {
                if (HasParameterlessMethod(prop.Type, "Clear"))
                {
                    return new CleanupMemberModel(
                        prop.Name,
                        CleanupActionKind.ClearOnly,
                        prop.Type.IsValueType,
                        IsNullableValueType(prop.Type),
                        null,
                        DisposeKind.None);
                }

                if (explicitMember || explicitType)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        ReadonlyNotClearable, location, displayType, prop.Name,
                        prop.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
                }
                return null;
            }

            string? initializer = ExtractPropertyInitializer(prop);
            DisposeKind disposeKind = GetDisposeKind(prop.Type);
            return new CleanupMemberModel(
                prop.Name,
                CleanupActionKind.Reassign,
                prop.Type.IsValueType,
                IsNullableValueType(prop.Type),
                initializer,
                disposeKind);
        }

        if (member is IEventSymbol ev)
        {
            if (!ev.IsStatic)
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, ev.Name, "event must be static"));
                }
                return null;
            }

            if (!IsFieldLikeEvent(containingType, ev))
            {
                if (explicitMember)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidCleanupMember, location, displayType, ev.Name,
                        "only field-like static events (without custom add/remove accessors) can be auto-cleared"));
                }
                return null;
            }

            return new CleanupMemberModel(
                ev.Name,
                CleanupActionKind.NullEvent,
                false,
                false,
                null,
                DisposeKind.None);
        }

        return null;
    }

    private static bool IsAutoProperty(INamedTypeSymbol containingType, IPropertySymbol property)
    {
        foreach (ISymbol member in containingType.GetMembers())
        {
            if (member is IFieldSymbol backing && SymbolEqualityComparer.Default.Equals(backing.AssociatedSymbol, property))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsFieldLikeEvent(INamedTypeSymbol containingType, IEventSymbol ev)
    {
        if (ev.AddMethod is { IsImplicitlyDeclared: true } && ev.RemoveMethod is { IsImplicitlyDeclared: true })
        {
            return true;
        }

        foreach (SyntaxReference sr in ev.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is VariableDeclaratorSyntax)
            {
                return true;
            }
        }

        foreach (ISymbol member in containingType.GetMembers())
        {
            if (member is IFieldSymbol backing && SymbolEqualityComparer.Default.Equals(backing.AssociatedSymbol, ev))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ExtractFieldInitializer(IFieldSymbol field)
    {
        foreach (SyntaxReference sr in field.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is VariableDeclaratorSyntax declarator && declarator.Initializer is not null)
            {
                return declarator.Initializer.Value.ToString();
            }
        }
        return null;
    }

    private static string? ExtractPropertyInitializer(IPropertySymbol property)
    {
        foreach (SyntaxReference sr in property.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is PropertyDeclarationSyntax decl && decl.Initializer is not null)
            {
                return decl.Initializer.Value.ToString();
            }
        }
        return null;
    }

    private static bool IsNullableValueType(ITypeSymbol type) =>
        type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    private static ITypeSymbol UnwrapNullableValueType(ITypeSymbol type) =>
        type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            ? named.TypeArguments[0]
            : type;

    private static DisposeKind GetDisposeKind(ITypeSymbol type)
    {
        ITypeSymbol target = UnwrapNullableValueType(type);
        if (HasParameterlessMethod(target, "Dispose", includeExplicitIDisposable: false))
        {
            return DisposeKind.Direct;
        }

        if (target.AllInterfaces.Any(static i => i.ToDisplayString() == "System.IDisposable"))
        {
            return DisposeKind.ViaIDisposable;
        }

        return DisposeKind.None;
    }

    private static bool HasParameterlessMethod(ITypeSymbol type, string methodName, bool includeExplicitIDisposable = true)
    {
        ITypeSymbol target = UnwrapNullableValueType(type);
        for (ITypeSymbol? current = target; current is not null; current = current.BaseType)
        {
            foreach (ISymbol member in current.GetMembers(methodName))
            {
                if (member is IMethodSymbol m &&
                    !m.IsStatic &&
                    m.MethodKind == MethodKind.Ordinary &&
                    m.Parameters.Length == 0 &&
                    m.Arity == 0 &&
                    m.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
                {
                    return true;
                }
            }
        }

        foreach (INamedTypeSymbol iface in target.AllInterfaces)
        {
            foreach (ISymbol member in iface.GetMembers(methodName))
            {
                if (member is IMethodSymbol m &&
                    !m.IsStatic &&
                    m.MethodKind == MethodKind.Ordinary &&
                    m.Parameters.Length == 0 &&
                    m.Arity == 0 &&
                    m.DeclaredAccessibility == Accessibility.Public)
                {
                    if (includeExplicitIDisposable && iface.ToDisplayString() == "System.IDisposable")
                    {
                        return true;
                    }
                    ISymbol? impl = target.FindImplementationForInterfaceMember(m);
                    if (impl is IMethodSymbol implMethod &&
                        implMethod.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int? TryGetCleanupTiming(ISymbol symbol)
    {
        AttributeData? attr = FindAttribute(symbol, AutoStaticsCleanupName);
        if (attr is null)
        {
            return null;
        }

        foreach (KeyValuePair<string, TypedConstant> named in attr.NamedArguments)
        {
            if (named.Key == "Timing" && named.Value.Value is int namedTiming)
            {
                return namedTiming;
            }
        }

        if (attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Value is int timing)
        {
            return timing;
        }

        return 0; // AutoStaticsCleanupTiming.EnterAndExit
    }

    private static int GetOrderArgument(AttributeData attr)
    {
        foreach (KeyValuePair<string, TypedConstant> named in attr.NamedArguments)
        {
            if (named.Key == "Order" && named.Value.Value is int order)
            {
                return order;
            }
        }
        return 0;
    }

    private static bool HasAttribute(ISymbol symbol, string metadataName) => FindAttribute(symbol, metadataName) is not null;

    private static AttributeData? FindAttribute(ISymbol symbol, string metadataName)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == metadataName)
            {
                return attr;
            }
        }
        return null;
    }

    private static bool HasGenericInChain(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            if (cur.Arity != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsTypeChainAccessibleFromAssembly(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            if (cur.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsTypeChainPartial(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            bool isPartial = false;
            foreach (SyntaxReference sr in cur.DeclaringSyntaxReferences)
            {
                if (sr.GetSyntax() is TypeDeclarationSyntax decl &&
                    decl.Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    isPartial = true;
                    break;
                }
            }
            if (!isPartial)
            {
                return false;
            }
        }
        return true;
    }

    private static string GetNamespaceName(INamedTypeSymbol type) =>
        type.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : type.ContainingNamespace.ToDisplayString();

    private static List<TypeNesting> BuildEnclosingChain(INamedTypeSymbol type)
    {
        var chain = new List<TypeNesting>();
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            string keyword = cur.IsRecord
                ? (cur.TypeKind == TypeKind.Struct ? "record struct" : "record")
                : (cur.TypeKind == TypeKind.Struct ? "struct" : "class");
            string staticMod = cur.IsStatic ? "static " : string.Empty;
            chain.Add(new TypeNesting(cur.Name, staticMod, keyword));
        }
        chain.Reverse();
        return chain;
    }

    private static List<string> CollectUsings(IEnumerable<SyntaxTree> trees)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (SyntaxTree tree in trees)
        {
            if (tree.GetRoot() is not CompilationUnitSyntax unit)
            {
                continue;
            }

            foreach (UsingDirectiveSyntax u in unit.Usings)
            {
                if (u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                {
                    continue;
                }
                string text = u.WithoutTrivia().ToFullString().Trim();
                if (seen.Add(text))
                {
                    result.Add(text);
                }
            }

            foreach (BaseNamespaceDeclarationSyntax ns in unit.Members.OfType<BaseNamespaceDeclarationSyntax>())
            {
                foreach (UsingDirectiveSyntax u in ns.Usings)
                {
                    string text = u.WithoutTrivia().ToFullString().Trim();
                    if (seen.Add(text))
                    {
                        result.Add(text);
                    }
                }
            }
        }
        return result;
    }

    private static string MakeSafeFileStem(string displayType)
    {
        var sb = new StringBuilder(displayType.Length);
        foreach (char c in displayType)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.ToString();
    }

    private static string RenderPartialType(PartialTypeOutput output)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable disable");
        sb.AppendLine("#pragma warning disable CS0162, CS0168, CS0219, CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8625");

        foreach (string u in output.Usings)
        {
            sb.AppendLine(u);
        }

        if (output.Usings.Count > 0)
        {
            sb.AppendLine();
        }

        string indent = string.Empty;
        if (!string.IsNullOrEmpty(output.NamespaceName))
        {
            sb.Append("namespace ").AppendLine(output.NamespaceName);
            sb.AppendLine("{");
            indent = "    ";
        }

        foreach (TypeNesting nesting in output.EnclosingChain)
        {
            sb.Append(indent).Append(nesting.StaticModifier).Append("partial ").Append(nesting.Keyword).Append(' ').AppendLine(nesting.Name);
            sb.Append(indent).AppendLine("{");
            indent += "    ";
        }

        foreach (CleanupTypeModel cleanup in output.Cleanups)
        {
            sb.Append(indent).Append("internal static void ").Append(cleanup.ResetMethodName).AppendLine("()");
            sb.Append(indent).AppendLine("{");
            string bodyIndent = indent + "    ";
            foreach (CleanupMemberModel m in cleanup.Members)
            {
                switch (m.Kind)
                {
                    case CleanupActionKind.NullEvent:
                        sb.Append(bodyIndent).Append(m.Name).AppendLine(" = null;");
                        break;

                    case CleanupActionKind.ClearOnly:
                        if (m.IsValueType && !m.IsNullableValueType)
                        {
                            sb.Append(bodyIndent).Append(m.Name).AppendLine(".Clear();");
                        }
                        else if (m.IsNullableValueType)
                        {
                            sb.Append(bodyIndent).Append("if (").Append(m.Name).Append(".HasValue) { var __v = ").Append(m.Name).AppendLine(".Value; __v.Clear(); }");
                        }
                        else
                        {
                            sb.Append(bodyIndent).Append(m.Name).AppendLine("?.Clear();");
                        }
                        break;

                    case CleanupActionKind.Reassign:
                        if (m.DisposeKind != DisposeKind.None)
                        {
                            if (m.DisposeKind == DisposeKind.ViaIDisposable)
                            {
                                sb.Append(bodyIndent).Append('(').Append(m.Name).AppendLine(" as global::System.IDisposable)?.Dispose();");
                            }
                            else if (m.IsValueType && !m.IsNullableValueType)
                            {
                                sb.Append(bodyIndent).Append(m.Name).AppendLine(".Dispose();");
                            }
                            else if (m.IsNullableValueType)
                            {
                                sb.Append(bodyIndent).Append("if (").Append(m.Name).Append(".HasValue) { var __v = ").Append(m.Name).AppendLine(".Value; __v.Dispose(); }");
                            }
                            else
                            {
                                sb.Append(bodyIndent).Append(m.Name).AppendLine("?.Dispose();");
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(m.InitializerExpr))
                        {
                            sb.Append(bodyIndent).Append(m.Name).Append(" = ").Append(m.InitializerExpr).AppendLine(";");
                        }
                        else
                        {
                            sb.Append(bodyIndent).Append(m.Name).AppendLine(" = default;");
                        }
                        break;
                }
            }
            sb.Append(indent).AppendLine("}");
        }

        foreach (ForwarderMethod fwd in output.Forwarders)
        {
            sb.Append(indent).Append("internal static void ").Append(fwd.ForwarderName).Append("() => ").Append(fwd.TargetMethodName).AppendLine("();");
        }

        for (int i = output.EnclosingChain.Count - 1; i >= 0; --i)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.Append(indent).AppendLine("}");
        }

        if (!string.IsNullOrEmpty(output.NamespaceName))
        {
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    private static string RenderProvider(List<HookModel> hooks, List<CleanupTypeModel> cleanups)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Plasma.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine("    internal sealed class GeneratedLifecycleProvider : global::Plasma.IScriptLifecycleProvider");
        sb.AppendLine("    {");
        sb.AppendLine("        private static readonly global::Plasma.ScriptLifecycleHookDescriptor[] s_hooks =");
        sb.AppendLine("        [");
        foreach (HookModel hook in hooks)
        {
            sb.Append("            new global::Plasma.ScriptLifecycleHookDescriptor(")
              .Append(hook.StageExpr).Append(", ")
              .Append(hook.Order.ToString(CultureInfo.InvariantCulture)).Append(", ")
              .Append(Escape(hook.DisplayTypeName)).Append(", ")
              .Append(Escape(hook.MethodName)).Append(", ")
              .Append(hook.InvokeExpr).AppendLine("),");
        }
        sb.AppendLine("        ];");
        sb.AppendLine();
        sb.AppendLine("        private static readonly global::Plasma.ScriptStaticCleanupDescriptor[] s_cleanups =");
        sb.AppendLine("        [");
        foreach (CleanupTypeModel cleanup in cleanups)
        {
            string timingExpr = cleanup.Timing switch
            {
                1 => "global::Plasma.AutoStaticsCleanupTiming.OnEnterPlayMode",
                2 => "global::Plasma.AutoStaticsCleanupTiming.OnExitPlayMode",
                _ => "global::Plasma.AutoStaticsCleanupTiming.EnterAndExit",
            };
            sb.Append("            new global::Plasma.ScriptStaticCleanupDescriptor(")
              .Append(Escape(cleanup.DisplayTypeName)).Append(", ")
              .Append(timingExpr).Append(", ")
              .Append(cleanup.FullyQualifiedName).Append('.').Append(cleanup.ResetMethodName).AppendLine("),");
        }
        sb.AppendLine("        ];");
        sb.AppendLine();
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyList<global::Plasma.ScriptLifecycleHookDescriptor> GetHooks() => s_hooks;");
        sb.AppendLine("        public global::System.Collections.Generic.IReadOnlyList<global::Plasma.ScriptStaticCleanupDescriptor> GetStaticCleanups() => s_cleanups;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Escape(string value) =>
        SymbolDisplay.FormatLiteral(value, quote: true);

    private enum CleanupActionKind
    {
        Reassign,
        ClearOnly,
        NullEvent,
    }

    private enum DisposeKind
    {
        None,
        Direct,
        ViaIDisposable,
    }

    private sealed class TypeNesting(string name, string staticModifier, string keyword)
    {
        public string Name { get; } = name;
        public string StaticModifier { get; } = staticModifier;
        public string Keyword { get; } = keyword;
    }

    private sealed class CleanupMemberModel(
        string name,
        CleanupActionKind kind,
        bool isValueType,
        bool isNullableValueType,
        string? initializerExpr,
        DisposeKind disposeKind)
    {
        public string Name { get; } = name;
        public CleanupActionKind Kind { get; } = kind;
        public bool IsValueType { get; } = isValueType;
        public bool IsNullableValueType { get; } = isNullableValueType;
        public string? InitializerExpr { get; } = initializerExpr;
        public DisposeKind DisposeKind { get; } = disposeKind;
    }

    private sealed class CleanupTypeModel(
        string fullyQualifiedName,
        string displayTypeName,
        string safeFileStem,
        string namespaceName,
        List<TypeNesting> enclosingChain,
        List<string> usings,
        int timing,
        string resetMethodName,
        List<CleanupMemberModel> members)
    {
        public string FullyQualifiedName { get; } = fullyQualifiedName;
        public string DisplayTypeName { get; } = displayTypeName;
        public string SafeFileStem { get; } = safeFileStem;
        public string NamespaceName { get; } = namespaceName;
        public List<TypeNesting> EnclosingChain { get; } = enclosingChain;
        public List<string> Usings { get; } = usings;
        public int Timing { get; } = timing;
        public string ResetMethodName { get; } = resetMethodName;
        public List<CleanupMemberModel> Members { get; } = members;
    }

    private sealed class HookModel(
        int stageOrder,
        string stageExpr,
        int order,
        string displayTypeName,
        string methodName,
        string invokeExpr)
    {
        public int StageOrder { get; } = stageOrder;
        public string StageExpr { get; } = stageExpr;
        public int Order { get; } = order;
        public string DisplayTypeName { get; } = displayTypeName;
        public string MethodName { get; } = methodName;
        public string InvokeExpr { get; } = invokeExpr;
    }

    private sealed class ForwarderMethod(string forwarderName, string targetMethodName)
    {
        public string ForwarderName { get; } = forwarderName;
        public string TargetMethodName { get; } = targetMethodName;
    }

    private sealed class PrivateForwarderBucket(
        string fullyQualifiedName,
        string safeFileStem,
        string namespaceName,
        List<TypeNesting> enclosingChain)
    {
        public string FullyQualifiedName { get; } = fullyQualifiedName;
        public string SafeFileStem { get; } = safeFileStem;
        public string NamespaceName { get; } = namespaceName;
        public List<TypeNesting> EnclosingChain { get; } = enclosingChain;
        public List<ForwarderMethod> Forwarders { get; } = [];
    }

    private sealed class PartialTypeOutput(
        string fullyQualifiedName,
        string safeFileStem,
        string namespaceName,
        List<TypeNesting> enclosingChain,
        List<string> usings)
    {
        public string FullyQualifiedName { get; } = fullyQualifiedName;
        public string SafeFileStem { get; } = safeFileStem;
        public string NamespaceName { get; } = namespaceName;
        public List<TypeNesting> EnclosingChain { get; } = enclosingChain;
        public List<string> Usings { get; } = usings;
        public List<CleanupTypeModel> Cleanups { get; } = [];
        public List<ForwarderMethod> Forwarders { get; } = [];
    }
}
