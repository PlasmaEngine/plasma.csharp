#include <EditorPluginCSharp/EditorPluginCSharpPCH.h>

#include <EditorFramework/EditorScripting/EditorScriptHost.h>
#include <EditorPluginCSharp/CSharpEditorPaths.h>
#include <EditorPluginCSharp/EditorScripting/CSharpEditorScriptBackend.h>
#include <Foundation/Basics/Platform/Win/IncludeWindows.h>
#include <Foundation/IO/OSFile.h>
#include <Foundation/Logging/Log.h>
#include <Foundation/Strings/StringConversion.h>
#include <Foundation/Utilities/ConversionUtils.h>
#include <ToolsFoundation/FileSystem/FileSystemModel.h>

#include <coreclr_delegates.h>
#include <hostfxr.h>
#include <nethost.h>

namespace
{
  plCSharpEditorScriptBackend* s_pBackend = nullptr;
  constexpr const char* s_szLanguage = "csharp";

  using ManagedEditorInitFn = plEditorScriptStatus(PL_EDITOR_SCRIPT_CALL*)(const plEditorScriptNativeApiV1*, plEditorScriptBackendApiV1*);

  bool IsNewerVersion(plStringView sCandidate, plStringView sCurrent)
  {
    const plStringBuilder candidateText(sCandidate);
    const plStringBuilder currentText(sCurrent);
    plHybridArray<plStringView, 4> candidate;
    plHybridArray<plStringView, 4> current;
    candidateText.Split(false, candidate, ".");
    currentText.Split(false, current, ".");

    for (plUInt32 i = 0; i < plMath::Max(candidate.GetCount(), current.GetCount()); ++i)
    {
      plUInt32 uiCandidate = 0;
      plUInt32 uiCurrent = 0;
      if (i < candidate.GetCount())
        plConversionUtils::StringToUInt(candidate[i], uiCandidate).IgnoreResult();
      if (i < current.GetCount())
        plConversionUtils::StringToUInt(current[i], uiCurrent).IgnoreResult();
      if (uiCandidate != uiCurrent)
        return uiCandidate > uiCurrent;
    }
    return false;
  }

  plStringBuilder FindPrivateHostFxr(plStringView sDotNetRoot)
  {
    plStringBuilder sFxrRoot(sDotNetRoot);
    sFxrRoot.AppendPath("host/fxr");

    plDynamicArray<plFileStats> versions;
    plOSFile::GatherAllItemsInFolder(versions, sFxrRoot, plFileSystemIteratorFlags::ReportFolders);

    plStringBuilder sBest;
    plString sBestVersion;
    for (const plFileStats& version : versions)
    {
      plStringBuilder sCandidate(sFxrRoot);
      sCandidate.AppendPath(version.m_sName, "hostfxr.dll");
      if (!plOSFile::ExistsFile(sCandidate))
        continue;
      if (sBest.IsEmpty() || IsNewerVersion(version.m_sName, sBestVersion))
      {
        sBest = sCandidate;
        sBestVersion = version.m_sName;
      }
    }
    return sBest;
  }

  void HOSTFXR_CALLTYPE EditorHostFxrErrorWriter(const char_t* szMessage)
  {
    if (szMessage != nullptr)
      plLog::Error(".NET editor hostfxr: {}", plStringUtf8(szMessage).GetData());
  }

  plStringView ToSv(plEditorScriptUtf8Span s)
  {
    return (s.m_pData != nullptr && s.m_uiLength > 0) ? plStringView(s.m_pData, s.m_uiLength) : plStringView();
  }
} // namespace

void plCSharpEditorScriptBackend::Startup()
{
  if (s_pBackend != nullptr)
    return;

  plEditorScriptHost* pHost = plEditorScriptHost::GetSingleton();
  if (pHost == nullptr)
    return;

  s_pBackend = PL_DEFAULT_NEW(plCSharpEditorScriptBackend);

  plEditorScriptBackendApiV1 api;
  api.m_Language = {s_szLanguage, static_cast<plUInt32>(plStringUtils::GetStringElementCount(s_szLanguage)), 0};
  api.m_pUserData = s_pBackend;
  api.m_OnProjectOpened = &OnProjectOpened;
  api.m_OnProjectClosing = &OnProjectClosing;
  api.m_RequestReload = &RequestReload;
  api.m_InvokeMenuAction = &InvokeMenuAction;
  api.m_InvokeAssetContextAction = &InvokeAssetContextAction;
  api.m_BuildPanelUi = &BuildPanelUi;
  api.m_InvokeUiCallback = &InvokeUiCallback;
  api.m_CapturePanelState = &CapturePanelState;
  api.m_RestorePanelState = &RestorePanelState;
  api.m_BuildInspectorUi = &BuildInspectorUi;
  api.m_QueryPropertyMetaState = &QueryPropertyMetaState;
  api.m_RunProjectCheck = &RunProjectCheck;
  api.m_ApplyProjectCheckFix = &ApplyProjectCheckFix;
  api.m_RunImportHook = &RunImportHook;
  api.m_RunHeadlessScript = &RunHeadlessScript;
  api.m_GetTelemetry = &GetTelemetry;

  pHost->RegisterBackend(api);
}

void plCSharpEditorScriptBackend::Shutdown()
{
  if (s_pBackend == nullptr)
    return;

  if (plEditorScriptHost* pHost = plEditorScriptHost::GetSingleton())
    pHost->UnregisterBackend(s_szLanguage);

  PL_DEFAULT_DELETE(s_pBackend);
  s_pBackend = nullptr;
}

void plCSharpEditorScriptBackend::NotifyFileChanged(const plFileChangedEvent& event)
{
  if (s_pBackend == nullptr || s_pBackend->m_sWatchedEditorScriptsDir.IsEmpty())
    return;

  if (event.m_Type != plFileChangedEvent::Type::FileAdded &&
      event.m_Type != plFileChangedEvent::Type::FileChanged &&
      event.m_Type != plFileChangedEvent::Type::FileRemoved)
    return;

  plStringBuilder sAbs = event.m_Path.GetAbsolutePath();
  sAbs.MakeCleanPath();

  if (!sAbs.StartsWith_NoCase(s_pBackend->m_sWatchedEditorScriptsDir))
    return;

  const plStringView sExt = plPathUtils::GetFileExtension(sAbs);
  if (!sExt.IsEqual_NoCase("cs"))
    return;

  s_pBackend->m_bReloadPending = true;
  s_pBackend->m_LastChangeTime = plTime::Now();
}

void plCSharpEditorScriptBackend::TickIdle()
{
  if (s_pBackend == nullptr || !s_pBackend->m_bReloadPending)
    return;

  // Debounce rapid multi-file saves by 250 ms before triggering hot reload.
  if (plTime::Now() - s_pBackend->m_LastChangeTime < plTime::MakeFromMilliseconds(250))
    return;

  s_pBackend->m_bReloadPending = false;
  if (plEditorScriptHost* pHost = plEditorScriptHost::GetSingleton())
  {
    if (pHost->GetTrustState() == plEditorScriptTrustState::Trusted && pHost->GetActiveScope(s_szLanguage) != nullptr)
      pHost->RequestReload();
  }
}

plResult plCSharpEditorScriptBackend::EnsureInitialized()
{
  if (m_bInitialized)
    return PL_SUCCESS;
  if (m_bInitAttempted)
    return PL_FAILURE;

  m_bInitAttempted = true;
  if (BootCoreClrAndManagedHost().Succeeded())
  {
    m_bInitialized = true;
    return PL_SUCCESS;
  }
  return PL_FAILURE;
}

plResult plCSharpEditorScriptBackend::BootCoreClrAndManagedHost()
{
  plEditorScriptHost* pHost = plEditorScriptHost::GetSingleton();
  if (pHost == nullptr)
    return PL_FAILURE;

  plStringBuilder sPayloadRoot = plCSharpEditorPaths::FindPayloadRoot();
  plStringBuilder sEditorDir(sPayloadRoot);
  sEditorDir.AppendPath("CSharp/Editor");
  sEditorDir.MakeCleanPath();

  plStringBuilder sRuntimeConfig(sEditorDir);
  sRuntimeConfig.AppendPath("Plasma.EditorHost.runtimeconfig.json");
  plStringBuilder sManagedAssembly(sEditorDir);
  sManagedAssembly.AppendPath("Plasma.EditorHost.dll");

  if (!plOSFile::ExistsFile(sRuntimeConfig) || !plOSFile::ExistsFile(sManagedAssembly))
  {
    plLog::Error("C# editor scripting runtime missing. Expected '{}' and '{}'.", sRuntimeConfig, sManagedAssembly);
    return PL_FAILURE;
  }

  plStringBuilder sPrivateDotNetRoot(sPayloadRoot);
  sPrivateDotNetRoot.AppendPath("DotNet");
  sPrivateDotNetRoot.MakeCleanPath();
  const plStringBuilder sPrivateHostFxr = FindPrivateHostFxr(sPrivateDotNetRoot);
  const bool bUsePrivateRuntime = !sPrivateHostFxr.IsEmpty();

  sPrivateDotNetRoot.ReplaceAll("/", "\\");
  plStringWChar privateDotNetRootWide(sPrivateDotNetRoot);

  get_hostfxr_parameters hostFxrParameters = {};
  hostFxrParameters.size = sizeof(hostFxrParameters);
  hostFxrParameters.dotnet_root = bUsePrivateRuntime ? privateDotNetRootWide.GetData() : nullptr;

  wchar_t szHostFxrPath[4096] = {};
  size_t uiHostFxrPathLength = PL_ARRAY_SIZE(szHostFxrPath);
  const plInt32 iPathResult = get_hostfxr_path(szHostFxrPath, &uiHostFxrPathLength, bUsePrivateRuntime ? &hostFxrParameters : nullptr);
  if (iPathResult != 0)
  {
    plLog::Error("C# editor host could not resolve hostfxr (0x{}). Install .NET 10 or the bundled DotNet component.",
      plArgU(static_cast<plUInt32>(iPathResult), 8, true, 16, true));
    return PL_FAILURE;
  }

  HMODULE pHostFxr = LoadLibraryW(szHostFxrPath);
  if (pHostFxr == nullptr)
  {
    plLog::Error("C# editor host failed to load hostfxr from '{}'.", plStringUtf8(szHostFxrPath).GetData());
    return PL_FAILURE;
  }
  m_pHostFxrModule = pHostFxr;

  const auto initializeForConfig = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn>(GetProcAddress(pHostFxr, "hostfxr_initialize_for_runtime_config"));
  const auto getRuntimeDelegate = reinterpret_cast<hostfxr_get_runtime_delegate_fn>(GetProcAddress(pHostFxr, "hostfxr_get_runtime_delegate"));
  const auto closeHostContext = reinterpret_cast<hostfxr_close_fn>(GetProcAddress(pHostFxr, "hostfxr_close"));
  const auto setErrorWriter = reinterpret_cast<hostfxr_set_error_writer_fn>(GetProcAddress(pHostFxr, "hostfxr_set_error_writer"));

  if (initializeForConfig == nullptr || getRuntimeDelegate == nullptr || closeHostContext == nullptr)
  {
    plLog::Error("C# editor hostfxr missing required hosting exports.");
    return PL_FAILURE;
  }

  hostfxr_error_writer_fn pPrevWriter = setErrorWriter != nullptr ? setErrorWriter(&EditorHostFxrErrorWriter) : nullptr;

  plStringWChar runtimeConfigWide(sRuntimeConfig);
  plStringWChar appPathWide(plOSFile::GetApplicationPath());
  hostfxr_initialize_parameters initParams = {};
  initParams.size = sizeof(initParams);
  initParams.host_path = appPathWide.GetData();
  initParams.dotnet_root = bUsePrivateRuntime ? privateDotNetRootWide.GetData() : nullptr;

  hostfxr_handle pContext = nullptr;
  const plInt32 iInitRes = initializeForConfig(runtimeConfigWide.GetData(), &initParams, &pContext);
  if (iInitRes < 0 || pContext == nullptr)
  {
    if (setErrorWriter != nullptr)
      setErrorWriter(pPrevWriter);
    if (pContext != nullptr)
      closeHostContext(pContext);
    plLog::Error("C# editor hostfxr failed to initialize '{}' (0x{}).", sRuntimeConfig, plArgU(static_cast<plUInt32>(iInitRes), 8, true, 16, true));
    return PL_FAILURE;
  }

  load_assembly_and_get_function_pointer_fn loadAssembly = nullptr;
  const plInt32 iDelRes = getRuntimeDelegate(pContext, hdt_load_assembly_and_get_function_pointer, reinterpret_cast<void**>(&loadAssembly));
  closeHostContext(pContext);
  if (setErrorWriter != nullptr)
    setErrorWriter(pPrevWriter);

  if (iDelRes < 0 || loadAssembly == nullptr)
  {
    plLog::Error("C# editor host could not obtain load_assembly_and_get_function_pointer (0x{}).", plArgU(static_cast<plUInt32>(iDelRes), 8, true, 16, true));
    return PL_FAILURE;
  }

  ManagedEditorInitFn pInitFn = nullptr;
  plStringWChar managedAsmWide(sManagedAssembly);
  const plInt32 iLoadRes = loadAssembly(
    managedAsmWide.GetData(),
    L"Plasma.EditorHost.EditorBootstrap, Plasma.EditorHost",
    L"Initialize",
    UNMANAGEDCALLERSONLY_METHOD,
    nullptr,
    reinterpret_cast<void**>(&pInitFn));

  if (iLoadRes != 0 || pInitFn == nullptr)
  {
    plLog::Error("C# editor host could not load Plasma.EditorHost.EditorBootstrap::Initialize from '{}' (0x{}).",
      sManagedAssembly, plArgU(static_cast<plUInt32>(iLoadRes), 8, true, 16, true));
    return PL_FAILURE;
  }

  m_ManagedBackend = {};
  const plEditorScriptStatus st = pInitFn(pHost->GetNativeApi(), &m_ManagedBackend);
  if (st != plEditorScriptStatus::Success)
  {
    plLog::Error("Plasma.EditorHost.EditorBootstrap::Initialize returned status {}.", static_cast<plInt32>(st));
    m_ManagedBackend = {};
    return PL_FAILURE;
  }

  return PL_SUCCESS;
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::OnProjectOpened(void* pUserData, plEditorScriptHandle hScope, plEditorScriptUtf8Span projectDir, plEditorScriptUtf8Span packageScriptDirsJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr)
    return plEditorScriptStatus::NotInitialized;

  plStringBuilder sWatchDir = ToSv(projectDir);
  if (!sWatchDir.IsEmpty())
  {
    sWatchDir.AppendPath("EditorScripts");
    sWatchDir.MakeCleanPath();
    pSelf->m_sWatchedEditorScriptsDir = sWatchDir;
  }
  pSelf->m_bReloadPending = false;

  if (pSelf->EnsureInitialized().Failed() || pSelf->m_ManagedBackend.m_OnProjectOpened == nullptr)
    return plEditorScriptStatus::NotInitialized;

  return pSelf->m_ManagedBackend.m_OnProjectOpened(pSelf->m_ManagedBackend.m_pUserData, hScope, projectDir, packageScriptDirsJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::OnProjectClosing(void* pUserData, plEditorScriptHandle hScope)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr)
    return plEditorScriptStatus::Success;

  pSelf->m_sWatchedEditorScriptsDir.Clear();
  pSelf->m_bReloadPending = false;

  if (!pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_OnProjectClosing == nullptr)
    return plEditorScriptStatus::Success;

  return pSelf->m_ManagedBackend.m_OnProjectClosing(pSelf->m_ManagedBackend.m_pUserData, hScope);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::RequestReload(void* pUserData, plEditorScriptHandle hScope)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || pSelf->EnsureInitialized().Failed() || pSelf->m_ManagedBackend.m_RequestReload == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_RequestReload(pSelf->m_ManagedBackend.m_pUserData, hScope);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::InvokeMenuAction(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hActiveDoc)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_InvokeMenuAction == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_InvokeMenuAction(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, hActiveDoc);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::InvokeAssetContextAction(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span selectedFilesJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_InvokeAssetContextAction == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_InvokeAssetContextAction(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, selectedFilesJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::BuildPanelUi(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hUiSession, plEditorScriptHandle hActiveDoc)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_BuildPanelUi == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_BuildPanelUi(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, hUiSession, hActiveDoc);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::InvokeUiCallback(void* pUserData, plUInt64 uiCallbackToken, plUInt32 uiControlCallbackId, const plEditorScriptValue* pValue)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_InvokeUiCallback == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_InvokeUiCallback(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, uiControlCallbackId, pValue);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::CapturePanelState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptBuffer* out_pStateJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_CapturePanelState == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_CapturePanelState(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, out_pStateJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::RestorePanelState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span stateJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_RestorePanelState == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_RestorePanelState(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, stateJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::BuildInspectorUi(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hUiSession, plEditorScriptHandle hDoc, plEditorScriptHandle hTargetObj, plEditorScriptUtf8Span propName)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_BuildInspectorUi == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_BuildInspectorUi(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, hUiSession, hDoc, hTargetObj, propName);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::QueryPropertyMetaState(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hMetaCtx, plEditorScriptHandle hDoc, plEditorScriptHandle hTargetObj)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_QueryPropertyMetaState == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_QueryPropertyMetaState(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, hMetaCtx, hDoc, hTargetObj);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::RunProjectCheck(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptHandle hCheckCtx, plEditorScriptUtf8Span changedFilesJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_RunProjectCheck == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_RunProjectCheck(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, hCheckCtx, changedFilesJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::ApplyProjectCheckFix(void* pUserData, plUInt64 uiFixCallbackToken)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_ApplyProjectCheckFix == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_ApplyProjectCheckFix(pSelf->m_ManagedBackend.m_pUserData, uiFixCallbackToken);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::RunImportHook(void* pUserData, plUInt64 uiCallbackToken, plEditorScriptUtf8Span importInfoJson, plEditorScriptHandle hDoc, plEditorScriptHandle hPropsObj)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_RunImportHook == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_RunImportHook(pSelf->m_ManagedBackend.m_pUserData, uiCallbackToken, importInfoJson, hDoc, hPropsObj);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::RunHeadlessScript(void* pUserData, plEditorScriptUtf8Span entryPoint, plEditorScriptUtf8Span argsJson)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_RunHeadlessScript == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_RunHeadlessScript(pSelf->m_ManagedBackend.m_pUserData, entryPoint, argsJson);
}

plEditorScriptStatus PL_EDITOR_SCRIPT_CALL plCSharpEditorScriptBackend::GetTelemetry(void* pUserData, plEditorScriptTelemetry* out_pTelemetry)
{
  auto* pSelf = static_cast<plCSharpEditorScriptBackend*>(pUserData);
  if (pSelf == nullptr || !pSelf->m_bInitialized || pSelf->m_ManagedBackend.m_GetTelemetry == nullptr)
    return plEditorScriptStatus::NotInitialized;
  return pSelf->m_ManagedBackend.m_GetTelemetry(pSelf->m_ManagedBackend.m_pUserData, out_pTelemetry);
}
