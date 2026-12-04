using System.Text.Json;

namespace Plasma.EditorApi;

public enum ReimportMode : uint
{
    FromSource = 0,
    ReapplyRecorded = 1,
    SwitchPreset = 2,
}

public sealed record AssetInfo(
    string Guid,
    string Name,
    string TypeName,
    string AbsolutePath,
    string RelativePath,
    uint TransformState);

public sealed class AssetQuery
{
    public string? Type { get; set; }
    public string? Folder { get; set; }
    public string? NameContains { get; set; }
    public int? TransformState { get; set; }
}

public sealed record ReplaceReferenceResult(uint DocumentsModified, uint DocumentsFailed, uint PropertiesReplaced);
public sealed record ReimportResult(uint Updated, uint Skipped, uint Declined, uint Failed, uint RolledBack);

public static unsafe class AssetDatabase
{
    public static IReadOnlyList<AssetInfo> Query(AssetQuery? query = null)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->QueryAssets == null)
            return [];

        string filterJson = string.Empty;
        if (query != null)
        {
            var dict = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(query.Type)) dict["type"] = query.Type;
            if (!string.IsNullOrEmpty(query.Folder)) dict["folder"] = query.Folder;
            if (!string.IsNullOrEmpty(query.NameContains)) dict["nameContains"] = query.NameContains;
            if (query.TransformState.HasValue) dict["transformState"] = query.TransformState.Value;
            filterJson = JsonSerializer.Serialize(dict);
        }

        string json = EditorNativeBridge.WithUtf8(filterJson, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Asset->QueryAssets(span, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return [];

        using var jdoc = JsonDocument.Parse(json);
        var list = new List<AssetInfo>();
        foreach (var el in jdoc.RootElement.EnumerateArray())
            list.Add(ParseAssetInfo(el));
        return list;
    }

    public static AssetInfo? Find(string pathOrGuid)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->FindAsset == null)
            return null;
        string json = EditorNativeBridge.WithUtf8(pathOrGuid, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Asset->FindAsset(span, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return null;
        using var jdoc = JsonDocument.Parse(json);
        return ParseAssetInfo(jdoc.RootElement);
    }

    public static IReadOnlyList<string> GetReferencers(string guid, bool transitive = false)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->GetReferencers == null)
            return [];
        string json = EditorNativeBridge.WithUtf8(guid, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Asset->GetReferencers(span, transitive ? 1u : 0u, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        return string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<List<string>>(json) ?? []);
    }

    public static IReadOnlyList<string> GetDependencies(string guid, bool transitive = true)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->GetDependencies == null)
            return [];
        string json = EditorNativeBridge.WithUtf8(guid, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Asset->GetDependencies(span, transitive ? 1u : 0u, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        return string.IsNullOrEmpty(json) ? [] : (JsonSerializer.Deserialize<List<string>>(json) ?? []);
    }

    public static ReplaceReferenceResult ReplaceReference(string oldGuid, string newGuid)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->ReplaceAssetReference == null)
            return new ReplaceReferenceResult(0, 0, 0);
        string json = EditorNativeBridge.WithUtf8(oldGuid, oldSpan =>
            EditorNativeBridge.WithUtf8(newGuid, newSpan =>
            {
                NativeBuffer buf = default;
                EditorNativeBridge.Asset->ReplaceAssetReference(oldSpan, newSpan, &buf);
                return EditorNativeBridge.ConsumeBuffer(ref buf);
            }));
        if (string.IsNullOrEmpty(json))
            return new ReplaceReferenceResult(0, 0, 0);
        using var jdoc = JsonDocument.Parse(json);
        var r = jdoc.RootElement;
        return new ReplaceReferenceResult(
            r.GetProperty("documentsModified").GetUInt32(),
            r.GetProperty("documentsFailed").GetUInt32(),
            r.GetProperty("propertiesReplaced").GetUInt32());
    }

    public static bool Transform(string guid, bool triggeredManually = true)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->TransformAsset == null)
            return false;
        return EditorNativeBridge.WithUtf8(guid, span =>
            EditorNativeBridge.Asset->TransformAsset(span, triggeredManually ? 1u : 0u) == EditorScriptStatus.Success);
    }

    public static bool TransformAll()
        => EditorNativeBridge.Asset != null && EditorNativeBridge.Asset->TransformAllAssets != null
           && EditorNativeBridge.Asset->TransformAllAssets() == EditorScriptStatus.Success;

    public static ReimportResult Reimport(IEnumerable<string> guids, ReimportMode mode = ReimportMode.FromSource, string? switchPresetGuid = null)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->ReimportAssets == null)
            return new ReimportResult(0, 0, 0, 0, 0);
        string guidsJson = JsonSerializer.Serialize(guids);
        string json = EditorNativeBridge.WithUtf8(guidsJson, guidSpan =>
            EditorNativeBridge.WithUtf8(switchPresetGuid, presetSpan =>
            {
                NativeBuffer buf = default;
                EditorNativeBridge.Asset->ReimportAssets(guidSpan, (uint)mode, presetSpan, &buf);
                return EditorNativeBridge.ConsumeBuffer(ref buf);
            }));
        if (string.IsNullOrEmpty(json))
            return new ReimportResult(0, 0, 0, 0, 0);
        using var jdoc = JsonDocument.Parse(json);
        var r = jdoc.RootElement;
        return new ReimportResult(
            r.GetProperty("updated").GetUInt32(),
            r.GetProperty("skipped").GetUInt32(),
            r.GetProperty("declined").GetUInt32(),
            r.GetProperty("failed").GetUInt32(),
            r.GetProperty("rolledBack").GetUInt32());
    }

    public static void NotifyFileChanged(string absolutePath)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->NotifyFileChanged == null)
            return;
        EditorNativeBridge.WithUtf8(absolutePath, span => EditorNativeBridge.Asset->NotifyFileChanged(span));
    }

    public static string? ResolveDataPath(string relativePath)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->ResolveDataPath == null)
            return null;
        return EditorNativeBridge.WithUtf8(relativePath, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Asset->ResolveDataPath(span, &buf) != EditorScriptStatus.Success)
                return null;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
    }

    private static AssetInfo ParseAssetInfo(JsonElement el) => new(
        el.GetProperty("guid").GetString() ?? string.Empty,
        el.GetProperty("name").GetString() ?? string.Empty,
        el.GetProperty("type").GetString() ?? string.Empty,
        el.GetProperty("absolutePath").GetString() ?? string.Empty,
        el.GetProperty("relativePath").GetString() ?? string.Empty,
        el.GetProperty("transformState").GetUInt32());
}

public sealed unsafe class ProjectCheckProblem
{
    private readonly EditorHandle _ctxHandle;
    private readonly uint _problemIndex;
    private readonly Func<Action, ulong> _registerFix;

    internal ProjectCheckProblem(EditorHandle ctxHandle, uint problemIndex, Func<Action, ulong> registerFix)
    {
        _ctxHandle = ctxHandle;
        _problemIndex = problemIndex;
        _registerFix = registerFix;
    }

    public ProjectCheckProblem AddFix(string label, Action fix)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->CheckAddFix == null)
            return this;
        ulong token = _registerFix(fix);
        EditorNativeBridge.WithUtf8(label, span =>
            EditorNativeBridge.Asset->CheckAddFix(_ctxHandle, _problemIndex, span, token));
        return this;
    }
}

public sealed unsafe class ProjectCheckContext
{
    private readonly EditorHandle _handle;
    private readonly Func<Action, ulong> _registerFix;

    public IReadOnlyList<string> ChangedFiles { get; }

    public ProjectCheckContext(EditorHandle handle, IReadOnlyList<string> changedFiles, Func<Action, ulong> registerFix)
    {
        _handle = handle;
        ChangedFiles = changedFiles;
        _registerFix = registerFix;
    }

    public bool IsSelected(string relativePath)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->CheckIsSelected == null)
            return true;
        return EditorNativeBridge.WithUtf8(relativePath, span =>
        {
            uint selected = 0;
            return EditorNativeBridge.Asset->CheckIsSelected(_handle, span, &selected) == EditorScriptStatus.Success && selected != 0;
        });
    }

    public ProjectCheckProblem AddInfo(string message, string? asset = null, string? file = null, uint line = 0)
        => AddProblem(0, message, asset, file, line);

    public ProjectCheckProblem AddWarning(string message, string? asset = null, string? file = null, uint line = 0)
        => AddProblem(1, message, asset, file, line);

    public ProjectCheckProblem AddError(string message, string? asset = null, string? file = null, uint line = 0)
        => AddProblem(2, message, asset, file, line);

    private ProjectCheckProblem AddProblem(uint severity, string message, string? asset, string? file, uint line)
    {
        uint idx = 0;
        if (EditorNativeBridge.Asset != null && EditorNativeBridge.Asset->CheckAddProblem != null)
        {
            idx = EditorNativeBridge.WithUtf8(message, msgSpan =>
                EditorNativeBridge.WithUtf8(asset, assetSpan =>
                    EditorNativeBridge.WithUtf8(file, fileSpan =>
                    {
                        uint localIdx = 0;
                        EditorNativeBridge.Asset->CheckAddProblem(_handle, severity, msgSpan, assetSpan, fileSpan, line, &localIdx);
                        return localIdx;
                    })));
        }
        return new ProjectCheckProblem(_handle, idx, _registerFix);
    }

    public void Skip(string reason)
    {
        if (EditorNativeBridge.Asset == null || EditorNativeBridge.Asset->CheckSkip == null)
            return;
        EditorNativeBridge.WithUtf8(reason, span => EditorNativeBridge.Asset->CheckSkip(_handle, span));
    }
}

public sealed class ImportContext
{
    public string SourceFile { get; }
    public string AssetFile { get; }
    public string AssetType { get; }
    public EditorDocument Document { get; }
    public EditorObject Properties { get; }

    public ImportContext(string sourceFile, string assetFile, string assetType, EditorDocument document, EditorObject properties)
    {
        SourceFile = sourceFile;
        AssetFile = assetFile;
        AssetType = assetType;
        Document = document;
        Properties = properties;
    }
}
