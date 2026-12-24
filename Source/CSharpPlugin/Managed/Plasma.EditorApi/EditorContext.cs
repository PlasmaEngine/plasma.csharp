using System.Runtime.InteropServices;

namespace Plasma.EditorApi;

// The bits are those of plEditorUiMessageButton in the editor.
[Flags]
public enum MessageBoxButtons : uint
{
    Ok = 1 << 0,
    Yes = 1 << 4,
    No = 1 << 7,
    Cancel = 1 << 14,
    OkCancel = Ok | Cancel,
    YesNo = Yes | No,
    YesNoCancel = Yes | No | Cancel,
}

public static unsafe class EditorLog
{
    public static void Debug(string message) => Write(EditorScriptLogLevel.Debug, message);
    public static void Info(string message) => Write(EditorScriptLogLevel.Info, message);
    public static void Warning(string message) => Write(EditorScriptLogLevel.Warning, message);
    public static void Error(string message) => Write(EditorScriptLogLevel.Error, message);
    public static void Success(string message) => Write(EditorScriptLogLevel.Success, message);

    public static void Write(EditorScriptLogLevel level, string message)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->Log == null)
            return;
        EditorNativeBridge.WithUtf8(message, span => EditorNativeBridge.Native->Log(level, span));
    }

    public static void ReportDiagnostic(UiSeverity severity, string message, string? file = null, uint line = 0, uint column = 0, string? asset = null, string language = "csharp")
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->ReportDiagnostic == null)
            return;

        uint nativeSev = severity switch
        {
            UiSeverity.Info => 0u,
            UiSeverity.Warning => 1u,
            _ => 2u,
        };

        EditorNativeBridge.WithUtf8(language, langSpan =>
            EditorNativeBridge.WithUtf8(asset, assetSpan =>
                EditorNativeBridge.WithUtf8(file, fileSpan =>
                    EditorNativeBridge.WithUtf8(message, msgSpan =>
                    {
                        var desc = new DiagnosticDesc
                        {
                            Size = (uint)Marshal.SizeOf<DiagnosticDesc>(),
                            Severity = nativeSev,
                            Language = langSpan,
                            Asset = assetSpan,
                            File = fileSpan,
                            Line = line,
                            Column = column,
                            Message = msgSpan,
                        };
                        EditorNativeBridge.Native->ReportDiagnostic(&desc);
                    }))));
    }
}

public static unsafe class EditorContext
{
    public static bool IsProjectTrusted
    {
        get
        {
            if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->IsProjectTrusted == null)
                return false;
            uint trusted = 0;
            return EditorNativeBridge.Native->IsProjectTrusted(&trusted) == EditorScriptStatus.Success && trusted != 0;
        }
    }

    public static string ProjectDirectory
    {
        get
        {
            if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->GetProjectDirectory == null)
                return string.Empty;
            NativeBuffer buf = default;
            if (EditorNativeBridge.Native->GetProjectDirectory(&buf) != EditorScriptStatus.Success)
                return string.Empty;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        }
    }

    public static void ShowToast(string message, EditorScriptLogLevel level = EditorScriptLogLevel.Info)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->ShowToast == null)
            return;
        EditorNativeBridge.WithUtf8(message, span => EditorNativeBridge.Native->ShowToast(span, level));
    }

    public static string GetSetting(string key, string defaultValue = "")
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->GetSetting == null)
            return defaultValue;
        return EditorNativeBridge.WithUtf8(key, span =>
        {
            NativeBuffer buf = default;
            if (EditorNativeBridge.Native->GetSetting(span, &buf) != EditorScriptStatus.Success)
                return defaultValue;
            return EditorNativeBridge.ConsumeBuffer(ref buf);
        });
    }

    public static void SetSetting(string key, string value)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->SetSetting == null)
            return;
        EditorNativeBridge.WithUtf8(key, keySpan =>
            EditorNativeBridge.WithUtf8(value, valSpan =>
                EditorNativeBridge.Native->SetSetting(keySpan, valSpan)));
    }

    public static bool ExecuteAction(string category, string actionName)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->ExecuteAction == null)
            return false;
        return EditorNativeBridge.WithUtf8(category, catSpan =>
            EditorNativeBridge.WithUtf8(actionName, actSpan =>
                EditorNativeBridge.Native->ExecuteAction(catSpan, actSpan) == EditorScriptStatus.Success));
    }

    public static void MarkPanelDirty(string panelId)
    {
        if (EditorNativeBridge.Native == null || EditorNativeBridge.Native->MarkPanelDirty == null)
            return;
        EditorNativeBridge.WithUtf8(panelId, span => EditorNativeBridge.Native->MarkPanelDirty(span));
    }

    public static void RefreshInspectors()
    {
        if (EditorNativeBridge.Native != null && EditorNativeBridge.Native->RefreshInspectors != null)
            EditorNativeBridge.Native->RefreshInspectors();
    }

    public static MessageBoxButtons ShowMessageBox(string title, string message, MessageBoxButtons buttons = MessageBoxButtons.Ok)
    {
        if (EditorNativeBridge.Ui == null || EditorNativeBridge.Ui->ShowMessageBox == null)
            return MessageBoxButtons.Ok;
        return EditorNativeBridge.WithUtf8(title, titleSpan =>
            EditorNativeBridge.WithUtf8(message, msgSpan =>
            {
                uint result = 0;
                EditorNativeBridge.Ui->ShowMessageBox(titleSpan, msgSpan, (uint)buttons, &result);
                return (MessageBoxButtons)result;
            }));
    }
}
