using System.Text.Json;

namespace Plasma.EditorApi;

public sealed unsafe class UiBuilder
{
    private readonly EditorHandle _session;
    private readonly Dictionary<uint, Action<EditorScriptValue>> _callbacks;
    private uint _nextCallbackId = 1;

    public UiBuilder(EditorHandle session, Dictionary<uint, Action<EditorScriptValue>> callbacks)
    {
        _session = session;
        _callbacks = callbacks;
    }

    private uint Register(Action<EditorScriptValue>? callback)
    {
        if (callback == null)
            return 0;
        uint id = _nextCallbackId++;
        _callbacks[id] = callback;
        return id;
    }

    public void Section(string title, uint rgbaColor = 0)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Section == null)
            return;
        EditorNativeBridge.WithUtf8(title, span => EditorNativeBridge.Ui->Section(_session, span, rgbaColor));
    }

    public void Label(string text, bool wrapped = true)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Label == null)
            return;
        EditorNativeBridge.WithUtf8(text, span => EditorNativeBridge.Ui->Label(_session, span, wrapped ? 1u : 0u));
    }

    public void HelpBox(string text, UiSeverity severity = UiSeverity.Info)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->HelpBox == null)
            return;
        EditorNativeBridge.WithUtf8(text, span => EditorNativeBridge.Ui->HelpBox(_session, span, (uint)severity));
    }

    public void CodeBlock(string code)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->CodeBlock == null)
            return;
        EditorNativeBridge.WithUtf8(code, span => EditorNativeBridge.Ui->CodeBlock(_session, span));
    }

    public void Gap(float height = 8f)
    {
        if (EditorNativeBridge.Ui != null && EditorNativeBridge.Ui->Gap != null)
            EditorNativeBridge.Ui->Gap(_session, height);
    }

    public void Button(string label, Action? onClick, UiButtonStyle style = UiButtonStyle.Normal, bool enabled = true, string? icon = null)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Button == null)
            return;
        uint cbId = Register(onClick != null ? _ => onClick() : null);
        EditorNativeBridge.WithUtf8(label, lblSpan =>
            EditorNativeBridge.WithUtf8(icon, iconSpan =>
                EditorNativeBridge.Ui->Button(_session, lblSpan, cbId, (uint)style, enabled ? 1u : 0u, iconSpan)));
    }

    public void CheckBox(string label, bool isChecked, Action<bool>? onChanged, bool enabled = true)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->CheckBox == null)
            return;
        uint cbId = Register(onChanged != null ? v => onChanged(v.IntValue != 0) : null);
        EditorNativeBridge.WithUtf8(label, span =>
            EditorNativeBridge.Ui->CheckBox(_session, span, isChecked ? 1u : 0u, cbId, enabled ? 1u : 0u));
    }

    public void Switch(string label, bool isOn, Action<bool>? onChanged)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Switch == null)
            return;
        uint cbId = Register(onChanged != null ? v => onChanged(v.IntValue != 0) : null);
        EditorNativeBridge.WithUtf8(label, span =>
            EditorNativeBridge.Ui->Switch(_session, span, isOn ? 1u : 0u, cbId));
    }

    public void TextField(string label, string value, Action<string>? onChanged, string? placeholder = null, bool readOnly = false)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->TextField == null)
            return;
        uint cbId = Register(onChanged != null ? v =>
        {
            var copy = v;
            onChanged(EditorValueMarshal.FromNative(ref copy)?.ToString() ?? string.Empty);
        } : null);
        EditorNativeBridge.WithUtf8(label, lblSpan =>
            EditorNativeBridge.WithUtf8(value, valSpan =>
                EditorNativeBridge.WithUtf8(placeholder, phSpan =>
                    EditorNativeBridge.Ui->TextField(_session, lblSpan, valSpan, phSpan, cbId, readOnly ? 1u : 0u))));
    }

    public void NumberField(string label, double value, Action<double>? onChanged, string? unit = null)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->NumberField == null)
            return;
        uint cbId = Register(onChanged != null ? v => onChanged(v.DoubleValue) : null);
        EditorNativeBridge.WithUtf8(label, lblSpan =>
            EditorNativeBridge.WithUtf8(unit, unitSpan =>
                EditorNativeBridge.Ui->NumberField(_session, lblSpan, value, cbId, unitSpan)));
    }

    public void Dropdown(string label, string currentText, IEnumerable<string> options, Action<int>? onSelected)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Dropdown == null)
            return;

        string[] choices = options.ToArray();
        uint cbId = Register(onSelected != null ? v =>
        {
            // The editor reports the text of the chosen option.
            var copy = v;
            int index = Array.IndexOf(choices, EditorValueMarshal.FromNative(ref copy)?.ToString());
            if (index >= 0)
                onSelected(index);
        } : null);

        string optsJson = JsonSerializer.Serialize(choices);
        EditorNativeBridge.WithUtf8(label, lblSpan =>
            EditorNativeBridge.WithUtf8(currentText, curSpan =>
                EditorNativeBridge.WithUtf8(optsJson, optSpan =>
                    EditorNativeBridge.Ui->Dropdown(_session, lblSpan, curSpan, optSpan, cbId))));
    }

    public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows, Action<int>? onRowClicked = null)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->Table == null)
            return;
        uint cbId = Register(onRowClicked != null ? v => onRowClicked((int)v.IntValue) : null);
        string headersJson = JsonSerializer.Serialize(headers);
        string rowsJson = JsonSerializer.Serialize(rows);
        EditorNativeBridge.WithUtf8(headersJson, hSpan =>
            EditorNativeBridge.WithUtf8(rowsJson, rSpan =>
                EditorNativeBridge.Ui->Table(_session, hSpan, rSpan, cbId)));
    }

    public void EmptyState(string title, string line, string? actionLabel = null, Action? onAction = null)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->EmptyState == null)
            return;
        uint cbId = Register(onAction != null ? _ => onAction() : null);
        EditorNativeBridge.WithUtf8(title, tSpan =>
            EditorNativeBridge.WithUtf8(line, lSpan =>
                EditorNativeBridge.WithUtf8(actionLabel, aSpan =>
                    EditorNativeBridge.Ui->EmptyState(_session, tSpan, lSpan, aSpan, cbId))));
    }

    public void StatusRow(string leftText, string rightText)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->StatusRow == null)
            return;
        EditorNativeBridge.WithUtf8(leftText, lSpan =>
            EditorNativeBridge.WithUtf8(rightText, rSpan =>
                EditorNativeBridge.Ui->StatusRow(_session, lSpan, rSpan)));
    }

    public void Row(string label, Action buildChildren)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->BeginRow == null || EditorNativeBridge.Ui->EndRow == null)
        {
            buildChildren();
            return;
        }
        EditorNativeBridge.WithUtf8(label, span => EditorNativeBridge.Ui->BeginRow(_session, span));
        try
        {
            buildChildren();
        }
        finally
        {
            EditorNativeBridge.Ui->EndRow(_session);
        }
    }

    public void DrawDefaultInspector()
    {
        if (EditorNativeBridge.Inspector != null && EditorNativeBridge.Inspector->DrawDefaultInspector != null)
            EditorNativeBridge.Inspector->DrawDefaultInspector(_session);
    }

    public void ExcludeDefaultProperty(string propertyName)
    {
        if (EditorNativeBridge.Inspector == null || EditorNativeBridge.Inspector->ExcludeDefaultProperty == null)
            return;
        EditorNativeBridge.WithUtf8(propertyName, span => EditorNativeBridge.Inspector->ExcludeDefaultProperty(_session, span));
    }
}

public abstract class EditorPanel
{
    public string PanelId { get; internal set; } = string.Empty;

    public abstract void BuildUi(UiBuilder ui, EditorDocument? activeDocument);

    public void MarkDirty()
    {
        if (!string.IsNullOrEmpty(PanelId))
            EditorContext.MarkPanelDirty(PanelId);
    }
}

public sealed class InspectorContext
{
    public EditorDocument Document { get; }
    public EditorObject Target { get; }
    public string PropertyName { get; }

    public InspectorContext(EditorDocument document, EditorObject target, string propertyName)
    {
        Document = document;
        Target = target;
        PropertyName = propertyName;
    }
}

public abstract class EditorInspector
{
    public abstract void BuildUi(UiBuilder ui, InspectorContext context);
}

public sealed unsafe class PropertyMetaStateContext
{
    private readonly EditorHandle _handle;

    public EditorDocument Document { get; }
    public EditorObject Target { get; }

    public PropertyMetaStateContext(EditorHandle handle, EditorDocument document, EditorObject target)
    {
        _handle = handle;
        Document = document;
        Target = target;
    }

    public void SetVisibility(string propertyName, PropertyVisibility visibility, string? newLabel = null)
    {
        if (EditorNativeBridge.Inspector == null || EditorNativeBridge.Inspector->SetPropertyMetaState == null)
            return;
        EditorNativeBridge.WithUtf8(propertyName, propSpan =>
            EditorNativeBridge.WithUtf8(newLabel, lblSpan =>
                EditorNativeBridge.Inspector->SetPropertyMetaState(_handle, propSpan, visibility, lblSpan)));
    }

    public void Hide(string propertyName) => SetVisibility(propertyName, PropertyVisibility.Invisible);
    public void Disable(string propertyName) => SetVisibility(propertyName, PropertyVisibility.Disabled);
    public void Rename(string propertyName, string newLabel) => SetVisibility(propertyName, PropertyVisibility.Default, newLabel);
}
