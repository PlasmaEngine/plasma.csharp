using System.Text;
using System.Text.Json;

namespace Plasma.EditorApi;

public readonly record struct Vec2(float X, float Y);
public readonly record struct Vec3(float X, float Y, float Z);
public readonly record struct Vec4(float X, float Y, float Z, float W);
public readonly record struct Quat(float X, float Y, float Z, float W);
public readonly record struct Color(float R, float G, float B, float A = 1f);

public sealed record DocumentInfo(string Guid, string Path, string TypeName, bool IsModified, bool IsReadOnly);
public sealed record ObjectInfo(string Guid, string TypeName, string ParentProperty, string? ParentGuid);
public sealed record HistoryInfo(bool CanUndo, bool CanRedo, string UndoDisplayName, string RedoDisplayName, uint UndoStackSize, uint RedoStackSize, bool InTransaction);

internal static unsafe class EditorValueMarshal
{
    public static object? FromNative(ref EditorScriptValue raw)
    {
        try
        {
            return raw.Kind switch
            {
                EditorScriptValueKind.Null => null,
                EditorScriptValueKind.Boolean => raw.IntValue != 0,
                EditorScriptValueKind.Int64 => raw.IntValue,
                EditorScriptValueKind.UInt64 => raw.UIntValue,
                EditorScriptValueKind.Double => raw.DoubleValue,
                EditorScriptValueKind.Time => TimeSpan.FromSeconds(raw.DoubleValue),
                EditorScriptValueKind.Angle => raw.DoubleValue,
                EditorScriptValueKind.Utf8String or EditorScriptValueKind.Json =>
                    (raw.StringData != null && raw.StringLength > 0)
                        ? Encoding.UTF8.GetString(raw.StringData, (int)raw.StringLength)
                        : string.Empty,
                EditorScriptValueKind.Vec2 => new Vec2(raw.Float0, raw.Float1),
                EditorScriptValueKind.Vec3 => new Vec3(raw.Float0, raw.Float1, raw.Float2),
                EditorScriptValueKind.Vec4 => new Vec4(raw.Float0, raw.Float1, raw.Float2, raw.Float3),
                EditorScriptValueKind.Quat => new Quat(raw.Float0, raw.Float1, raw.Float2, raw.Float3),
                EditorScriptValueKind.Color => new Color(raw.Float0, raw.Float1, raw.Float2, raw.Float3),
                EditorScriptValueKind.Uuid => ReadGuid(raw.UuidLo, raw.UuidHi),
                EditorScriptValueKind.Handle => raw.HandleValue,
                _ => null,
            };
        }
        finally
        {
            if ((raw.Flags & 1u) != 0 && EditorNativeBridge.Native != null && EditorNativeBridge.Native->ReleaseValue != null)
            {
                fixed (EditorScriptValue* p = &raw)
                    EditorNativeBridge.Native->ReleaseValue(p);
            }
        }
    }

    private static Guid ReadGuid(ulong lo, ulong hi)
    {
        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes[..8], lo);
        BitConverter.TryWriteBytes(bytes[8..], hi);
        return new Guid(bytes);
    }

    public static T WithNativeValue<T>(object? value, Func<EditorScriptValue, T> func)
    {
        if (value == null)
            return func(new EditorScriptValue { Kind = EditorScriptValueKind.Null });

        switch (value)
        {
            case bool b:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Boolean, IntValue = b ? 1 : 0 });
            case sbyte or short or int or long:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Int64, IntValue = Convert.ToInt64(value) });
            case byte or ushort or uint or ulong:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.UInt64, UIntValue = Convert.ToUInt64(value) });
            case float f:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Double, DoubleValue = f });
            case double d:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Double, DoubleValue = d });
            case Vec2 v2:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Vec2, Float0 = v2.X, Float1 = v2.Y });
            case Vec3 v3:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Vec3, Float0 = v3.X, Float1 = v3.Y, Float2 = v3.Z });
            case Vec4 v4:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Vec4, Float0 = v4.X, Float1 = v4.Y, Float2 = v4.Z, Float3 = v4.W });
            case Quat q:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Quat, Float0 = q.X, Float1 = q.Y, Float2 = q.Z, Float3 = q.W });
            case Color c:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Color, Float0 = c.R, Float1 = c.G, Float2 = c.B, Float3 = c.A });
            case TimeSpan ts:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Time, DoubleValue = ts.TotalSeconds });
            case Guid g:
            {
                Span<byte> b = stackalloc byte[16];
                g.TryWriteBytes(b);
                return func(new EditorScriptValue
                {
                    Kind = EditorScriptValueKind.Uuid,
                    UuidLo = BitConverter.ToUInt64(b[..8]),
                    UuidHi = BitConverter.ToUInt64(b[8..]),
                });
            }
            case EditorHandle h:
                return func(new EditorScriptValue { Kind = EditorScriptValueKind.Handle, HandleValue = h });
            case string s:
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                fixed (byte* p = utf8)
                {
                    return func(new EditorScriptValue
                    {
                        Kind = EditorScriptValueKind.Utf8String,
                        StringData = p,
                        StringLength = (uint)utf8.Length,
                    });
                }
            }
            default:
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty);
                fixed (byte* p = utf8)
                {
                    return func(new EditorScriptValue
                    {
                        Kind = EditorScriptValueKind.Utf8String,
                        StringData = p,
                        StringLength = (uint)utf8.Length,
                    });
                }
            }
        }
    }
}

public sealed unsafe class EditorDocument
{
    public EditorHandle Handle { get; }

    public EditorDocument(EditorHandle handle)
    {
        Handle = handle;
    }

    public static EditorDocument? Active
    {
        get
        {
            if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetActiveDocument == null)
                return null;
            EditorHandle h = default;
            if (EditorNativeBridge.Document->GetActiveDocument(&h) != EditorScriptStatus.Success || !h.IsValid)
                return null;
            return new EditorDocument(h);
        }
    }

    public static IReadOnlyList<EditorDocument> GetOpenDocuments()
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetOpenDocuments == null)
            return [];
        NativeBuffer buf = default;
        if (EditorNativeBridge.Document->GetOpenDocuments(&buf) != EditorScriptStatus.Success)
            return [];
        string json = EditorNativeBridge.ConsumeBuffer(ref buf);
        if (string.IsNullOrEmpty(json))
            return [];

        using var doc = JsonDocument.Parse(json);
        var list = new List<EditorDocument>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            ulong id = el.GetProperty("handleId").GetUInt64();
            uint gen = el.GetProperty("handleGen").GetUInt32();
            list.Add(new EditorDocument(new EditorHandle { Id = id, Generation = gen, Kind = (uint)EditorScriptHandleKind.Document }));
        }
        return list;
    }

    public static EditorDocument? Open(string pathOrGuid, bool openWindow = false)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->OpenDocument == null)
            return null;
        return EditorNativeBridge.WithUtf8(pathOrGuid, span =>
        {
            EditorHandle h = default;
            if (EditorNativeBridge.Document->OpenDocument(span, openWindow ? 1u : 0u, &h) != EditorScriptStatus.Success || !h.IsValid)
                return null;
            return new EditorDocument(h);
        });
    }

    public DocumentInfo GetInfo()
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetDocumentInfo == null)
            return new DocumentInfo(string.Empty, string.Empty, string.Empty, false, true);
        NativeBuffer buf = default;
        EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->GetDocumentInfo(Handle, &buf), nameof(GetInfo));
        string json = EditorNativeBridge.ConsumeBuffer(ref buf);
        using var jdoc = JsonDocument.Parse(json);
        var root = jdoc.RootElement;
        return new DocumentInfo(
            root.GetProperty("guid").GetString() ?? string.Empty,
            root.GetProperty("path").GetString() ?? string.Empty,
            root.GetProperty("type").GetString() ?? string.Empty,
            root.GetProperty("modified").GetBoolean(),
            root.GetProperty("readOnly").GetBoolean());
    }

    public string Path => GetInfo().Path;
    public string TypeName => GetInfo().TypeName;
    public string Guid => GetInfo().Guid;
    public bool IsModified => GetInfo().IsModified;
    public bool IsReadOnly => GetInfo().IsReadOnly;

    public EditorObject? RootObject
    {
        get
        {
            if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetRootObject == null)
                return null;
            EditorHandle h = default;
            if (EditorNativeBridge.Document->GetRootObject(Handle, &h) != EditorScriptStatus.Success || !h.IsValid)
                return null;
            return new EditorObject(h, this);
        }
    }

    public EditorObject? GetObjectByGuid(string guid)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetObjectByGuid == null)
            return null;
        return EditorNativeBridge.WithUtf8(guid, span =>
        {
            EditorHandle h = default;
            if (EditorNativeBridge.Document->GetObjectByGuid(Handle, span, &h) != EditorScriptStatus.Success || !h.IsValid)
                return null;
            return new EditorObject(h, this);
        });
    }

    public EditorSelection Selection => new(this);

    public HistoryInfo GetHistoryInfo()
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetHistoryInfo == null)
            return new HistoryInfo(false, false, string.Empty, string.Empty, 0, 0, false);
        NativeBuffer buf = default;
        EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->GetHistoryInfo(Handle, &buf), nameof(GetHistoryInfo));
        string json = EditorNativeBridge.ConsumeBuffer(ref buf);
        using var jdoc = JsonDocument.Parse(json);
        var r = jdoc.RootElement;
        return new HistoryInfo(
            r.GetProperty("canUndo").GetBoolean(),
            r.GetProperty("canRedo").GetBoolean(),
            r.GetProperty("undoDisplayName").GetString() ?? string.Empty,
            r.GetProperty("redoDisplayName").GetString() ?? string.Empty,
            r.GetProperty("undoStackSize").GetUInt32(),
            r.GetProperty("redoStackSize").GetUInt32(),
            r.GetProperty("inTransaction").GetBoolean());
    }

    public UndoTransaction BeginTransaction(string displayName) => new(this, displayName);

    public TemporaryEditScope BeginTemporaryEdit(string displayName) => new(this, displayName);

    public bool Save(bool force = false)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->SaveDocument == null)
            return false;
        return EditorNativeBridge.Document->SaveDocument(Handle, force ? 1u : 0u) == EditorScriptStatus.Success;
    }

    public void Close()
    {
        if (EditorNativeBridge.Document != null && EditorNativeBridge.Document->CloseDocument != null)
            EditorNativeBridge.Document->CloseDocument(Handle);
    }

    public bool Undo(uint steps = 1)
        => EditorNativeBridge.Document != null && EditorNativeBridge.Document->Undo != null
           && EditorNativeBridge.Document->Undo(Handle, steps) == EditorScriptStatus.Success;

    public bool Redo(uint steps = 1)
        => EditorNativeBridge.Document != null && EditorNativeBridge.Document->Redo != null
           && EditorNativeBridge.Document->Redo(Handle, steps) == EditorScriptStatus.Success;
}

public sealed unsafe class UndoTransaction : IDisposable
{
    private readonly EditorDocument _document;
    private bool _finished;

    internal UndoTransaction(EditorDocument document, string displayName)
    {
        _document = document;
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->StartTransaction == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(displayName, span =>
            EditorNativeBridge.Document->StartTransaction(document.Handle, span));
        EditorNativeBridge.ThrowIfFailed(status, nameof(UndoTransaction));
    }

    public void Commit()
    {
        if (_finished)
            return;
        _finished = true;
        if (EditorNativeBridge.Document != null && EditorNativeBridge.Document->FinishTransaction != null)
            EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->FinishTransaction(_document.Handle), nameof(Commit));
    }

    public void Cancel()
    {
        if (_finished)
            return;
        _finished = true;
        if (EditorNativeBridge.Document != null && EditorNativeBridge.Document->CancelTransaction != null)
            EditorNativeBridge.Document->CancelTransaction(_document.Handle);
    }

    public void Dispose()
    {
        if (!_finished)
            Cancel();
    }
}

public sealed unsafe class TemporaryEditScope : IDisposable
{
    private readonly EditorDocument _document;
    private bool _finished;

    internal TemporaryEditScope(EditorDocument document, string displayName)
    {
        _document = document;
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->BeginTemporaryCommands == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(displayName, span =>
            EditorNativeBridge.Document->BeginTemporaryCommands(document.Handle, span));
        EditorNativeBridge.ThrowIfFailed(status, nameof(TemporaryEditScope));
    }

    public void Commit()
    {
        if (_finished)
            return;
        _finished = true;
        if (EditorNativeBridge.Document != null && EditorNativeBridge.Document->FinishTemporaryCommands != null)
            EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->FinishTemporaryCommands(_document.Handle), nameof(Commit));
    }

    public void Cancel()
    {
        if (_finished)
            return;
        _finished = true;
        if (EditorNativeBridge.Document != null && EditorNativeBridge.Document->CancelTemporaryCommands != null)
            EditorNativeBridge.Document->CancelTemporaryCommands(_document.Handle);
    }

    public void Dispose()
    {
        if (!_finished)
            Cancel();
    }
}

public sealed unsafe class EditorObject
{
    public EditorHandle Handle { get; }
    public EditorDocument Document { get; }

    public EditorObject(EditorHandle handle, EditorDocument document)
    {
        Handle = handle;
        Document = document;
    }

    public bool IsAlive
    {
        get
        {
            if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->IsObjectAlive == null)
                return false;
            uint alive = 0;
            return EditorNativeBridge.Document->IsObjectAlive(Handle, &alive) == EditorScriptStatus.Success && alive != 0;
        }
    }

    public ObjectInfo GetInfo()
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetObjectInfo == null)
            return new ObjectInfo(string.Empty, string.Empty, string.Empty, null);
        NativeBuffer buf = default;
        EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->GetObjectInfo(Handle, &buf), nameof(GetInfo));
        string json = EditorNativeBridge.ConsumeBuffer(ref buf);
        using var jdoc = JsonDocument.Parse(json);
        var r = jdoc.RootElement;
        string? parentGuid = r.TryGetProperty("parentGuid", out var pg) ? pg.GetString() : null;
        return new ObjectInfo(
            r.GetProperty("guid").GetString() ?? string.Empty,
            r.GetProperty("type").GetString() ?? string.Empty,
            r.GetProperty("parentProperty").GetString() ?? string.Empty,
            parentGuid);
    }

    public string Guid => GetInfo().Guid;
    public string TypeName => GetInfo().TypeName;
    public string ParentProperty => GetInfo().ParentProperty;

    public IReadOnlyList<EditorObject> GetChildren(string? propertyName = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetChildObjects == null)
            return [];
        string json = EditorNativeBridge.WithUtf8(propertyName, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Document->GetChildObjects(Handle, span, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return [];

        using var jdoc = JsonDocument.Parse(json);
        var result = new List<EditorObject>();
        foreach (var el in jdoc.RootElement.EnumerateArray())
        {
            ulong id = el.GetProperty("handleId").GetUInt64();
            uint gen = el.GetProperty("handleGen").GetUInt32();
            result.Add(new EditorObject(new EditorHandle { Id = id, Generation = gen, Kind = (uint)EditorScriptHandleKind.Object }, Document));
        }
        return result;
    }

    public object? GetProperty(string propertyName, object? index = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetProperty == null)
            return null;
        return EditorNativeBridge.WithUtf8(propertyName, propSpan =>
            EditorValueMarshal.WithNativeValue(index, idxVal =>
            {
                EditorScriptValue outVal = default;
                EditorScriptValue* pIdx = index != null ? &idxVal : null;
                EditorScriptStatus status = EditorNativeBridge.Document->GetProperty(Handle, propSpan, pIdx, &outVal);
                if (status != EditorScriptStatus.Success)
                    return null;
                return EditorValueMarshal.FromNative(ref outVal);
            }));
    }

    public T GetProperty<T>(string propertyName, T defaultValue = default!, object? index = null)
    {
        object? val = GetProperty(propertyName, index);
        if (val == null)
            return defaultValue;
        if (val is T typed)
            return typed;
        try
        {
            return (T)Convert.ChangeType(val, typeof(T));
        }
        catch
        {
            return defaultValue;
        }
    }

    public void SetProperty(string propertyName, object? value, object? index = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->SetProperty == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(propertyName, propSpan =>
            EditorValueMarshal.WithNativeValue(value, nativeVal =>
                EditorValueMarshal.WithNativeValue(index, idxVal =>
                {
                    EditorScriptValue localVal = nativeVal;
                    EditorScriptValue localIdx = idxVal;
                    EditorScriptValue* pIdx = index != null ? &localIdx : null;
                    return EditorNativeBridge.Document->SetProperty(Handle, propSpan, &localVal, pIdx);
                })));
        EditorNativeBridge.ThrowIfFailed(status, $"{nameof(SetProperty)}({propertyName})");
    }

    public void InsertPropertyValue(string propertyName, object? value, object? index = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->InsertPropertyValue == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(propertyName, propSpan =>
            EditorValueMarshal.WithNativeValue(value, nativeVal =>
                EditorValueMarshal.WithNativeValue(index, idxVal =>
                {
                    EditorScriptValue localVal = nativeVal;
                    EditorScriptValue localIdx = idxVal;
                    EditorScriptValue* pIdx = index != null ? &localIdx : null;
                    return EditorNativeBridge.Document->InsertPropertyValue(Handle, propSpan, &localVal, pIdx);
                })));
        EditorNativeBridge.ThrowIfFailed(status, $"{nameof(InsertPropertyValue)}({propertyName})");
    }

    public void RemovePropertyValue(string propertyName, object? index)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->RemovePropertyValue == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(propertyName, propSpan =>
            EditorValueMarshal.WithNativeValue(index, idxVal =>
                EditorNativeBridge.Document->RemovePropertyValue(Handle, propSpan, &idxVal)));
        EditorNativeBridge.ThrowIfFailed(status, $"{nameof(RemovePropertyValue)}({propertyName})");
    }

    public int GetPropertyCount(string propertyName)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetPropertyCount == null)
            return 0;
        return EditorNativeBridge.WithUtf8(propertyName, propSpan =>
        {
            int count = 0;
            return EditorNativeBridge.Document->GetPropertyCount(Handle, propSpan, &count) == EditorScriptStatus.Success ? count : 0;
        });
    }

    public IReadOnlyList<string> GetPropertyKeys(string propertyName)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->GetPropertyKeys == null)
            return [];
        string json = EditorNativeBridge.WithUtf8(propertyName, propSpan =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Document->GetPropertyKeys(Handle, propSpan, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return [];
        return JsonSerializer.Deserialize<List<string>>(json) ?? [];
    }

    public EditorObject AddChild(string parentProperty, string typeName, object? index = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->AddObject == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorHandle newHandle = default;
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(parentProperty, propSpan =>
            EditorNativeBridge.WithUtf8(typeName, typeSpan =>
                EditorValueMarshal.WithNativeValue(index, idxVal =>
                {
                    EditorScriptValue* pIdx = index != null ? &idxVal : null;
                    EditorHandle h = default;
                    var s = EditorNativeBridge.Document->AddObject(Handle, propSpan, pIdx, typeSpan, &h);
                    newHandle = h;
                    return s;
                })));
        EditorNativeBridge.ThrowIfFailed(status, $"{nameof(AddChild)}({parentProperty}, {typeName})");
        return new EditorObject(newHandle, Document);
    }

    public void Remove()
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->RemoveObject == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorNativeBridge.ThrowIfFailed(EditorNativeBridge.Document->RemoveObject(Handle), nameof(Remove));
    }

    public void MoveTo(EditorObject newParent, string parentProperty, object? index = null)
    {
        if (EditorNativeBridge.Document == null || EditorNativeBridge.Document->MoveObject == null)
            throw new InvalidOperationException("Document API is not bound.");
        EditorScriptStatus status = EditorNativeBridge.WithUtf8(parentProperty, propSpan =>
            EditorValueMarshal.WithNativeValue(index, idxVal =>
            {
                EditorScriptValue* pIdx = index != null ? &idxVal : null;
                return EditorNativeBridge.Document->MoveObject(Handle, newParent.Handle, propSpan, pIdx);
            }));
        EditorNativeBridge.ThrowIfFailed(status, nameof(MoveTo));
    }
}

public sealed unsafe class EditorSelection
{
    private readonly EditorDocument _document;

    internal EditorSelection(EditorDocument document)
    {
        _document = document;
    }

    public IReadOnlyList<EditorObject> GetObjects(bool topLevelOnly = false)
    {
        if (EditorNativeBridge.Selection == null || EditorNativeBridge.Selection->GetSelection == null)
            return [];
        NativeBuffer buf = default;
        if (EditorNativeBridge.Selection->GetSelection(_document.Handle, topLevelOnly ? 1u : 0u, &buf) != EditorScriptStatus.Success)
            return [];
        string json = EditorNativeBridge.ConsumeBuffer(ref buf);
        if (string.IsNullOrEmpty(json))
            return [];

        using var jdoc = JsonDocument.Parse(json);
        var list = new List<EditorObject>();
        foreach (var el in jdoc.RootElement.EnumerateArray())
        {
            ulong id = el.GetProperty("handleId").GetUInt64();
            uint gen = el.GetProperty("handleGen").GetUInt32();
            list.Add(new EditorObject(new EditorHandle { Id = id, Generation = gen, Kind = (uint)EditorScriptHandleKind.Object }, _document));
        }
        return list;
    }

    public void Set(IEnumerable<string> guids)
    {
        if (EditorNativeBridge.Selection == null || EditorNativeBridge.Selection->SetSelection == null)
            return;
        string json = JsonSerializer.Serialize(guids);
        EditorNativeBridge.WithUtf8(json, span => EditorNativeBridge.Selection->SetSelection(_document.Handle, span));
    }

    public void Set(IEnumerable<EditorObject> objects) => Set(objects.Select(o => o.Guid));

    public void Clear()
    {
        if (EditorNativeBridge.Selection != null && EditorNativeBridge.Selection->ClearSelection != null)
            EditorNativeBridge.Selection->ClearSelection(_document.Handle);
    }

    public void Add(EditorObject obj)
    {
        if (EditorNativeBridge.Selection != null && EditorNativeBridge.Selection->AddToSelection != null)
            EditorNativeBridge.Selection->AddToSelection(_document.Handle, obj.Handle);
    }

    public void Remove(EditorObject obj)
    {
        if (EditorNativeBridge.Selection != null && EditorNativeBridge.Selection->RemoveFromSelection != null)
            EditorNativeBridge.Selection->RemoveFromSelection(_document.Handle, obj.Handle);
    }
}
