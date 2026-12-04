namespace Plasma.EditorApi;

public enum DockRole : uint
{
    Center = 0,
    Left = 1,
    Right = 2,
    Bottom = 3,
}

public enum UiSeverity : uint
{
    None = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

public enum UiButtonStyle : uint
{
    Normal = 0,
    Primary = 1,
    Danger = 2,
}

public enum PropertyVisibility : uint
{
    Default = 0,
    Invisible = 1,
    Disabled = 2,
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class MenuActionAttribute(string menuPath) : Attribute
{
    public string MenuPath { get; } = menuPath;
    public string? DisplayName { get; set; }
    public string? Category { get; set; }
    public string? Shortcut { get; set; }
    public string? Icon { get; set; }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class AssetContextActionAttribute(string displayName) : Attribute
{
    public string DisplayName { get; } = displayName;
    public string? AssetTypes { get; set; }
    public string? Icon { get; set; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class EditorPanelAttribute(string id, string title) : Attribute
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public DockRole Role { get; set; } = DockRole.Right;
    public string? TabWith { get; set; }
    public string? Icon { get; set; }
    public bool OpenByDefault { get; set; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class CustomInspectorAttribute(string targetType) : Attribute
{
    public string TargetType { get; } = targetType;
    public bool SuppressDefaultChildren { get; set; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class PropertyEditorAttribute(string targetType, string propertyName) : Attribute
{
    public string TargetType { get; } = targetType;
    public string PropertyName { get; } = propertyName;
    public float Height { get; set; } = 24f;
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class InspectorHeaderAttribute(string targetType) : Attribute
{
    public string TargetType { get; } = targetType;
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class PropertyRowDecoratorAttribute(string targetType, string propertyName) : Attribute
{
    public string TargetType { get; } = targetType;
    public string PropertyName { get; } = propertyName;
    public string? Icon { get; set; }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PropertyMetaStateAttribute(string targetType) : Attribute
{
    public string TargetType { get; } = targetType;
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ProjectCheckAttribute(string checkId) : Attribute
{
    public string CheckId { get; } = checkId;
    public string? DisplayName { get; set; }
    public string? Applies { get; set; }
    public bool Blocking { get; set; }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ImportHookAttribute : Attribute
{
    public string[] AssetTypes { get; set; } = [];
    public uint Priority { get; set; }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class HeadlessScriptAttribute(string? name = null) : Attribute
{
    public string? Name { get; } = name;
}

/// Optional interface implemented by EditorPanel subclasses to preserve UI state across hot reload.
public interface IEditorStateful
{
    string? CaptureReloadState();
    void RestoreReloadState(string stateJson);
}
