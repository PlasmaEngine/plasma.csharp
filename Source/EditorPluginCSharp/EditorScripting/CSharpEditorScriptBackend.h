#pragma once

#include <EditorFramework/EditorScripting/EditorScriptAbi.h>
#include <Foundation/Strings/String.h>
#include <Foundation/Time/Time.h>

struct plFileChangedEvent;

/// C# language backend for plEditorScriptHost.
/// Lazily initializes CoreCLR in PlasmaEditor / EditorProcessor only when a trusted project with
/// editor scripts is opened (0 ms startup cost when unused).
class plCSharpEditorScriptBackend
{
public:
  static void Startup();
  static void Shutdown();
  static void NotifyFileChanged(const plFileChangedEvent& event);
  static void TickIdle();

private:
  plResult EnsureInitialized();
  plResult BootCoreClrAndManagedHost();

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL OnProjectOpened(void* pUserData, plEditorScriptHandle hScope, plEditorScriptUtf8Span projectDir, plEditorScriptUtf8Span packageScriptDirsJson);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL OnProjectClosing(void* pUserData, plEditorScriptHandle hScope);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL RequestReload(void* pUserData, plEditorScriptHandle hScope);

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL InvokeMenuAction(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hActiveDoc);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL InvokeAssetContextAction(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span selectedFilesJson);

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL BuildPanelUi(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hUiSession, plEditorScriptHandle hActiveDoc);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL InvokeUiCallback(void* pUserData, plUInt64 uiCallbackToken, plUInt32 uiControlCallbackId, const plEditorScriptValue* pValue);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL CapturePanelState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptBuffer* out_pStateJson);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL RestorePanelState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span stateJson);

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL BuildInspectorUi(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hUiSession, plEditorScriptHandle hDoc, plEditorScriptHandle hTargetObj, plEditorScriptUtf8Span propName);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL QueryPropertyMetaState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hMetaCtx, plEditorScriptHandle hDoc, plEditorScriptHandle hTargetObj);

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL RunProjectCheck(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hCheckCtx, plEditorScriptUtf8Span changedFilesJson);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL ApplyProjectCheckFix(void* pUserData, plUInt64 uiFixCallbackToken);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL RunImportHook(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span importInfoJson, plEditorScriptHandle hDoc, plEditorScriptHandle hPropsObj);

  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL RunHeadlessScript(void* pUserData, plEditorScriptUtf8Span entryPoint, plEditorScriptUtf8Span argsJson);
  static plEditorScriptStatus PL_EDITOR_SCRIPT_CALL GetTelemetry(void* pUserData, plEditorScriptTelemetry* out_pTelemetry);

  bool m_bInitialized = false;
  bool m_bInitAttempted = false;
  void* m_pHostFxrModule = nullptr;
  plEditorScriptBackendApiV1 m_ManagedBackend = {};

  plString m_sWatchedEditorScriptsDir;
  bool m_bReloadPending = false;
  plTime m_LastChangeTime;
};
