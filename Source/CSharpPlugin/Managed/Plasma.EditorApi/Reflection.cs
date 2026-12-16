using System.Text.Json;

namespace Plasma.EditorApi;

public enum PropertyCategory : uint
{
    Constant = 0,
    Member = 1,
    Function = 2,
    Array = 3,
    Set = 4,
    Map = 5,
}

public sealed record EditorPropertyInfo(
    string Name,
    PropertyCategory Category,
    string SpecificType,
    bool IsReadOnly,
    bool IsHidden,
    bool IsEnum,
    bool IsBitflags,
    bool IsPointerOwner);

public sealed record EditorTypeInfo(
    string Name,
    string BaseType,
    bool IsAbstract,
    bool IsPhantom,
    bool IsEnum,
    bool IsBitflags,
    IReadOnlyList<EditorPropertyInfo> Properties);

public static unsafe class TypeRegistry
{
    public static EditorTypeInfo? GetType(string typeName)
    {
        if (EditorNativeBridge.Reflection == null || EditorNativeBridge.Reflection->GetTypeInfo == null)
            return null;
        string json = EditorNativeBridge.WithUtf8(typeName, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Reflection->GetTypeInfo(span, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return null;

        using var jdoc = JsonDocument.Parse(json);
        var r = jdoc.RootElement;
        var props = new List<EditorPropertyInfo>();
        if (r.TryGetProperty("properties", out var propArr))
        {
            foreach (var p in propArr.EnumerateArray())
            {
                props.Add(new EditorPropertyInfo(
                    p.GetProperty("name").GetString() ?? string.Empty,
                    (PropertyCategory)p.GetProperty("category").GetUInt32(),
                    p.GetProperty("specificType").GetString() ?? string.Empty,
                    p.GetProperty("readOnly").GetBoolean(),
                    p.GetProperty("hidden").GetBoolean(),
                    p.GetProperty("isEnum").GetBoolean(),
                    p.GetProperty("isBitflags").GetBoolean(),
                    p.GetProperty("pointerOwner").GetBoolean()));
            }
        }
        return new EditorTypeInfo(
            r.GetProperty("name").GetString() ?? string.Empty,
            r.GetProperty("baseType").GetString() ?? string.Empty,
            r.GetProperty("isAbstract").GetBoolean(),
            r.GetProperty("isPhantom").GetBoolean(),
            r.GetProperty("isEnum").GetBoolean(),
            r.GetProperty("isBitflags").GetBoolean(),
            props);
    }

    public static IReadOnlyList<string> GetDerivedTypes(string baseTypeName)
    {
        if (EditorNativeBridge.Reflection == null || EditorNativeBridge.Reflection->GetDerivedTypes == null)
            return [];
        string json = EditorNativeBridge.WithUtf8(baseTypeName, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Reflection->GetDerivedTypes(span, &buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
        if (string.IsNullOrEmpty(json))
            return [];
        return JsonSerializer.Deserialize<List<string>>(json) ?? [];
    }

    public static bool IsDerivedFrom(string typeName, string baseTypeName)
    {
        if (EditorNativeBridge.Reflection == null || EditorNativeBridge.Reflection->IsDerivedFrom == null)
            return false;
        return EditorNativeBridge.WithUtf8(typeName, tSpan =>
            EditorNativeBridge.WithUtf8(baseTypeName, bSpan =>
            {
                uint derived = 0;
                return EditorNativeBridge.Reflection->IsDerivedFrom(tSpan, bSpan, &derived) == EditorScriptStatus.Success && derived != 0;
            }));
    }
}
