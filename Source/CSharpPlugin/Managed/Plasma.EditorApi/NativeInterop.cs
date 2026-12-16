using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Plasma.EditorApi;

public enum EditorScriptStatus : int
{
    Success = 0,
    InvalidArgument = 1,
    AbiMismatch = 2,
    NotInitialized = 3,
    Untrusted = 4,
    DisabledBySafeMode = 5,
    InvalidHandle = 6,
    NotFound = 7,
    PermissionDenied = 8,
    ReadOnly = 9,
    TransactionRequired = 10,
    ScriptException = 11,
    Quarantined = 12,
    NotSupported = 13,
    Failed = 14,
}

public enum EditorScriptLogLevel : uint
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
    Success = 4,
}

public enum EditorScriptHandleKind : uint
{
    Invalid = 0,
    Scope = 1,
    Document = 2,
    Object = 3,
    UiSession = 4,
    UiContainer = 5,
    UiControl = 6,
    MenuBuilder = 7,
    PropertyGridContext = 8,
    ImportContext = 9,
    CheckContext = 10,
}

public enum EditorScriptValueKind : uint
{
    Null = 0,
    Boolean = 1,
    Int64 = 2,
    UInt64 = 3,
    Double = 4,
    Utf8String = 5,
    Vec2 = 6,
    Vec3 = 7,
    Vec4 = 8,
    Quat = 9,
    Color = 10,
    Uuid = 11,
    Time = 12,
    Angle = 13,
    Handle = 14,
    Json = 15,
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Utf8Span
{
    public byte* Data;
    public uint Length;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeBuffer
{
    public byte* Data;
    public uint Length;
    public uint Capacity;
    public ulong OwnerToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct EditorHandle
{
    public ulong Id;
    public uint Generation;
    public uint Kind;
    public readonly bool IsValid => Id != 0 && Kind != 0;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
public unsafe struct EditorScriptValue
{
    [FieldOffset(0)] public EditorScriptValueKind Kind;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public long IntValue;
    [FieldOffset(8)] public ulong UIntValue;
    [FieldOffset(8)] public double DoubleValue;
    [FieldOffset(8)] public float Float0;
    [FieldOffset(12)] public float Float1;
    [FieldOffset(16)] public float Float2;
    [FieldOffset(20)] public float Float3;
    [FieldOffset(8)] public ulong UuidLo;
    [FieldOffset(16)] public ulong UuidHi;
    [FieldOffset(8)] public EditorHandle HandleValue;
    [FieldOffset(8)] public byte* StringData;
    [FieldOffset(16)] public uint StringLength;
    [FieldOffset(20)] public uint StringReserved;
}

[StructLayout(LayoutKind.Sequential)]
public struct DiagnosticDesc
{
    public uint Size;
    public uint Severity;
    public Utf8Span Language;
    public Utf8Span Asset;
    public Utf8Span File;
    public uint Line;
    public uint Column;
    public Utf8Span Message;
}

[StructLayout(LayoutKind.Sequential)]
public struct MenuActionDesc
{
    public uint Size;
    public uint Reserved;
    public Utf8Span ActionId;
    public Utf8Span DisplayName;
    public Utf8Span Category;
    public Utf8Span MenuPath;
    public Utf8Span Shortcut;
    public Utf8Span IconPath;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct AssetContextActionDesc
{
    public uint Size;
    public uint Reserved;
    public Utf8Span ActionId;
    public Utf8Span DisplayName;
    public Utf8Span AssetTypeFilter;
    public Utf8Span IconPath;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct PanelDesc
{
    public uint Size;
    public uint Role;
    public Utf8Span PanelId;
    public Utf8Span Title;
    public Utf8Span TabWith;
    public Utf8Span IconPath;
    public uint OpenByDefault;
    public uint Reserved;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct InspectorDesc
{
    public uint Size;
    public uint Kind;
    public Utf8Span ExtensionId;
    public Utf8Span TargetTypeName;
    public Utf8Span TargetPropertyName;
    public Utf8Span IconPath;
    public uint SuppressDefaultChildren;
    public float Height;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct MetaStateDesc
{
    public uint Size;
    public uint Reserved;
    public Utf8Span ExtensionId;
    public Utf8Span TargetTypeName;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct ProjectCheckDesc
{
    public uint Size;
    public uint BlockingByDefault;
    public Utf8Span CheckId;
    public Utf8Span DisplayName;
    public Utf8Span AppliesGlob;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct ImportHookDesc
{
    public uint Size;
    public uint Priority;
    public Utf8Span HookId;
    public Utf8Span AssetTypeFilter;
    public ulong CallbackToken;
}

[StructLayout(LayoutKind.Sequential)]
public struct EditorScriptTelemetry
{
    public uint Size;
    public uint Version;
    public ulong ActiveGeneration;
    public uint PendingUnloads;
    public uint OverdueUnloads;
    public uint LoadedAssemblies;
    public uint LastCompileMs;
    public uint UsingBundledCompiler;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeApiV1
{
    public uint Size;
    public uint Version;
    public uint PointerSize;
    public uint ValueLayoutVersion;

    public delegate* unmanaged[Cdecl]<EditorScriptLogLevel, Utf8Span, EditorScriptStatus> Log;
    public delegate* unmanaged[Cdecl]<DiagnosticDesc*, EditorScriptStatus> ReportDiagnostic;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, void**, EditorScriptStatus> QueryExtension;

    public delegate* unmanaged[Cdecl]<uint*, EditorScriptStatus> IsProjectTrusted;
    public delegate* unmanaged[Cdecl]<NativeBuffer*, EditorScriptStatus> GetProjectDirectory;

    public delegate* unmanaged[Cdecl]<EditorHandle, MenuActionDesc*, EditorScriptStatus> RegisterMenuAction;
    public delegate* unmanaged[Cdecl]<EditorHandle, AssetContextActionDesc*, EditorScriptStatus> RegisterAssetContextAction;
    public delegate* unmanaged[Cdecl]<EditorHandle, PanelDesc*, EditorScriptStatus> RegisterPanel;
    public delegate* unmanaged[Cdecl]<EditorHandle, InspectorDesc*, EditorScriptStatus> RegisterInspector;
    public delegate* unmanaged[Cdecl]<EditorHandle, MetaStateDesc*, EditorScriptStatus> RegisterPropertyMetaState;
    public delegate* unmanaged[Cdecl]<EditorHandle, ProjectCheckDesc*, EditorScriptStatus> RegisterProjectCheck;
    public delegate* unmanaged[Cdecl]<EditorHandle, ImportHookDesc*, EditorScriptStatus> RegisterImportHook;

    public delegate* unmanaged[Cdecl]<EditorScriptValue*, EditorScriptStatus> ReleaseValue;
    public delegate* unmanaged[Cdecl]<NativeBuffer*, EditorScriptStatus> FreeBuffer;

    public delegate* unmanaged[Cdecl]<Utf8Span, EditorScriptLogLevel, EditorScriptStatus> ShowToast;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> GetSetting;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, EditorScriptStatus> SetSetting;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, EditorScriptStatus> ExecuteAction;
    public delegate* unmanaged[Cdecl]<Utf8Span, EditorScriptStatus> MarkPanelDirty;
    public delegate* unmanaged[Cdecl]<EditorScriptStatus> RefreshInspectors;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct DocumentApiV1
{
    public uint Size;
    public uint Version;

    public delegate* unmanaged[Cdecl]<EditorHandle*, EditorScriptStatus> GetActiveDocument;
    public delegate* unmanaged[Cdecl]<NativeBuffer*, EditorScriptStatus> GetOpenDocuments;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, EditorHandle*, EditorScriptStatus> OpenDocument;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, EditorScriptStatus> SaveDocument;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> CloseDocument;
    public delegate* unmanaged[Cdecl]<EditorHandle, NativeBuffer*, EditorScriptStatus> GetDocumentInfo;

    public delegate* unmanaged[Cdecl]<EditorHandle, EditorHandle*, EditorScriptStatus> GetRootObject;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorHandle*, EditorScriptStatus> GetObjectByGuid;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint*, EditorScriptStatus> IsObjectAlive;
    public delegate* unmanaged[Cdecl]<EditorHandle, NativeBuffer*, EditorScriptStatus> GetObjectInfo;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, NativeBuffer*, EditorScriptStatus> GetChildObjects;

    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptValue*, EditorScriptValue*, EditorScriptStatus> GetProperty;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptValue*, EditorScriptValue*, EditorScriptStatus> SetProperty;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptValue*, EditorScriptValue*, EditorScriptStatus> InsertPropertyValue;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptValue*, EditorScriptStatus> RemovePropertyValue;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, int*, EditorScriptStatus> GetPropertyCount;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, NativeBuffer*, EditorScriptStatus> GetPropertyKeys;

    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptValue*, Utf8Span, EditorHandle*, EditorScriptStatus> AddObject;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> RemoveObject;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorHandle, Utf8Span, EditorScriptValue*, EditorScriptStatus> MoveObject;

    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> StartTransaction;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> FinishTransaction;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> CancelTransaction;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> BeginTemporaryCommands;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> FinishTemporaryCommands;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> CancelTemporaryCommands;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, EditorScriptStatus> Undo;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, EditorScriptStatus> Redo;
    public delegate* unmanaged[Cdecl]<EditorHandle, NativeBuffer*, EditorScriptStatus> GetHistoryInfo;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct ReflectionApiV1
{
    public uint Size;
    public uint Version;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> GetTypeInfo;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> GetDerivedTypes;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, uint*, EditorScriptStatus> IsDerivedFrom;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct SelectionApiV1
{
    public uint Size;
    public uint Version;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, NativeBuffer*, EditorScriptStatus> GetSelection;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> SetSelection;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> ClearSelection;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorHandle, EditorScriptStatus> AddToSelection;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorHandle, EditorScriptStatus> RemoveFromSelection;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct AssetApiV1
{
    public uint Size;
    public uint Version;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> QueryAssets;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> FindAsset;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, NativeBuffer*, EditorScriptStatus> GetReferencers;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, NativeBuffer*, EditorScriptStatus> GetDependencies;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, NativeBuffer*, EditorScriptStatus> ReplaceAssetReference;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, EditorScriptStatus> TransformAsset;
    public delegate* unmanaged[Cdecl]<EditorScriptStatus> TransformAllAssets;
    public delegate* unmanaged[Cdecl]<Utf8Span, uint, Utf8Span, NativeBuffer*, EditorScriptStatus> ReimportAssets;
    public delegate* unmanaged[Cdecl]<Utf8Span, EditorScriptStatus> NotifyFileChanged;
    public delegate* unmanaged[Cdecl]<Utf8Span, NativeBuffer*, EditorScriptStatus> ResolveDataPath;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint*, EditorScriptStatus> CheckIsSelected;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, Utf8Span, Utf8Span, Utf8Span, uint, uint*, EditorScriptStatus> CheckAddProblem;
    public delegate* unmanaged[Cdecl]<EditorHandle, uint, Utf8Span, ulong, EditorScriptStatus> CheckAddFix;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> CheckSkip;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct UiApiV1
{
    public uint Size;
    public uint Version;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, EditorScriptStatus> Section;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, EditorScriptStatus> Label;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, EditorScriptStatus> HelpBox;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> CodeBlock;
    public delegate* unmanaged[Cdecl]<EditorHandle, float, EditorScriptStatus> Gap;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, uint, uint, Utf8Span, EditorScriptStatus> Button;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, uint, uint, EditorScriptStatus> CheckBox;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, uint, uint, EditorScriptStatus> Switch;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, Utf8Span, Utf8Span, uint, uint, EditorScriptStatus> TextField;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, double, uint, Utf8Span, EditorScriptStatus> NumberField;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, Utf8Span, Utf8Span, uint, EditorScriptStatus> Dropdown;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, Utf8Span, uint, EditorScriptStatus> Table;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, Utf8Span, Utf8Span, uint, EditorScriptStatus> EmptyState;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, Utf8Span, EditorScriptStatus> StatusRow;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> BeginRow;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> EndRow;
    public delegate* unmanaged[Cdecl]<Utf8Span, Utf8Span, uint, uint*, EditorScriptStatus> ShowMessageBox;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct InspectorApiV1
{
    public uint Size;
    public uint Version;
    public delegate* unmanaged[Cdecl]<EditorHandle, EditorScriptStatus> DrawDefaultInspector;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, EditorScriptStatus> ExcludeDefaultProperty;
    public delegate* unmanaged[Cdecl]<EditorHandle, Utf8Span, PropertyVisibility, Utf8Span, EditorScriptStatus> SetPropertyMetaState;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct BackendApiV1
{
    public uint Size;
    public uint Version;
    public Utf8Span Language;
    public void* UserData;

    public delegate* unmanaged[Cdecl]<void*, EditorHandle, Utf8Span, Utf8Span, EditorScriptStatus> OnProjectOpened;
    public delegate* unmanaged[Cdecl]<void*, EditorHandle, EditorScriptStatus> OnProjectClosing;
    public delegate* unmanaged[Cdecl]<void*, EditorHandle, EditorScriptStatus> RequestReload;

    public delegate* unmanaged[Cdecl]<void*, ulong, EditorHandle, EditorScriptStatus> InvokeMenuAction;
    public delegate* unmanaged[Cdecl]<void*, ulong, Utf8Span, EditorScriptStatus> InvokeAssetContextAction;

    public delegate* unmanaged[Cdecl]<void*, ulong, EditorHandle, EditorHandle, EditorScriptStatus> BuildPanelUi;
    public delegate* unmanaged[Cdecl]<void*, ulong, uint, EditorScriptValue*, EditorScriptStatus> InvokeUiCallback;
    public delegate* unmanaged[Cdecl]<void*, ulong, NativeBuffer*, EditorScriptStatus> CapturePanelState;
    public delegate* unmanaged[Cdecl]<void*, ulong, Utf8Span, EditorScriptStatus> RestorePanelState;

    public delegate* unmanaged[Cdecl]<void*, ulong, EditorHandle, EditorHandle, EditorHandle, Utf8Span, EditorScriptStatus> BuildInspectorUi;
    public delegate* unmanaged[Cdecl]<void*, ulong, EditorHandle, EditorHandle, EditorHandle, EditorScriptStatus> QueryPropertyMetaState;

    public delegate* unmanaged[Cdecl]<void*, ulong, EditorHandle, Utf8Span, EditorScriptStatus> RunProjectCheck;
    public delegate* unmanaged[Cdecl]<void*, ulong, EditorScriptStatus> ApplyProjectCheckFix;
    public delegate* unmanaged[Cdecl]<void*, ulong, Utf8Span, EditorHandle, EditorHandle, EditorScriptStatus> RunImportHook;

    public delegate* unmanaged[Cdecl]<void*, Utf8Span, Utf8Span, EditorScriptStatus> RunHeadlessScript;
    public delegate* unmanaged[Cdecl]<void*, EditorScriptTelemetry*, EditorScriptStatus> GetTelemetry;
}

public static unsafe class EditorNativeBridge
{
    internal static NativeApiV1* Native;
    internal static DocumentApiV1* Document;
    internal static ReflectionApiV1* Reflection;
    internal static SelectionApiV1* Selection;
    internal static AssetApiV1* Asset;
    internal static UiApiV1* Ui;
    internal static InspectorApiV1* Inspector;

    public static bool IsBound => Native != null;

    public static void Bind(NativeApiV1* nativeApi)
    {
        Native = nativeApi;
        Document = null;
        Reflection = null;
        Selection = null;
        Asset = null;
        Ui = null;
        Inspector = null;

        if (nativeApi == null || nativeApi->QueryExtension == null)
            return;

        Document = Query<DocumentApiV1>("plasma.editor.document", 1);
        Reflection = Query<ReflectionApiV1>("plasma.editor.reflection", 1);
        Selection = Query<SelectionApiV1>("plasma.editor.selection", 1);
        Asset = Query<AssetApiV1>("plasma.editor.asset", 1);
        Ui = Query<UiApiV1>("plasma.editor.ui", 1);
        Inspector = Query<InspectorApiV1>("plasma.editor.inspector", 1);
    }

    private static T* Query<T>(string name, uint minVersion) where T : unmanaged
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes)
        {
            var span = new Utf8Span { Data = p, Length = (uint)bytes.Length };
            void* ptr = null;
            if (Native->QueryExtension(span, minVersion, &ptr) == EditorScriptStatus.Success)
                return (T*)ptr;
        }
        return null;
    }

    public static string ConsumeBuffer(ref NativeBuffer buf)
    {
        if (buf.Data == null || buf.Length == 0)
            return string.Empty;
        string s = Encoding.UTF8.GetString(buf.Data, (int)buf.Length);
        if (Native != null && Native->FreeBuffer != null)
        {
            fixed (NativeBuffer* pBuf = &buf)
                Native->FreeBuffer(pBuf);
        }
        return s;
    }

    public static string ReadSpan(Utf8Span span)
        => (span.Data == null || span.Length == 0) ? string.Empty : Encoding.UTF8.GetString(span.Data, (int)span.Length);

    public static void WithUtf8(string? value, Action<Utf8Span> action)
    {
        if (string.IsNullOrEmpty(value))
        {
            action(default);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        fixed (byte* p = bytes)
        {
            action(new Utf8Span { Data = p, Length = (uint)bytes.Length });
        }
    }

    public static T WithUtf8<T>(string? value, Func<Utf8Span, T> func)
    {
        if (string.IsNullOrEmpty(value))
            return func(default);
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        fixed (byte* p = bytes)
        {
            return func(new Utf8Span { Data = p, Length = (uint)bytes.Length });
        }
    }

    public static void ThrowIfFailed(EditorScriptStatus status, string op)
    {
        if (status != EditorScriptStatus.Success)
            throw new InvalidOperationException($"{op} failed with native status {status}.");
    }
}
