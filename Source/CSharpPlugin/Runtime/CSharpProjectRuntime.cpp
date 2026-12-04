#include <CSharpPlugin/CSharpPluginPCH.h>

#include <CSharpPlugin/Hosting/CSharpHost.h>
#include <CSharpPlugin/Runtime/CSharpConsoleRegistry.h>
#include <CSharpPlugin/Runtime/CSharpProjectRuntime.h>
#include <Core/GameApplication/GameApplicationBase.h>
#include <Core/Scripting/ScriptReloadReport.h>
#include <Foundation/Algorithm/HashingUtils.h>
#if PL_ENABLED(PL_PLATFORM_WINDOWS)
#  include <Foundation/Basics/Platform/Win/IncludeWindows.h>
#endif
#include <Foundation/Communication/GlobalEvent.h>
#include <Foundation/Containers/DynamicArray.h>
#include <Foundation/IO/JSONReader.h>
#include <Foundation/IO/MemoryStream.h>
#include <Foundation/IO/OSFile.h>
#include <Foundation/Profiling/ProfilerStream.h>
#include <Foundation/Strings/PathUtils.h>
#include <Foundation/Strings/StringBuilder.h>

namespace
{
  using plScriptPlayModeEventCallbackFn = void (*)(plUInt8 uiType, plUInt8 uiMode, void* pWorld, void* pUserData);
  using plScriptLeakRowCallbackFn = void (*)(void* pRows, void* pUserData);
  using plAddPlayModeHandlerFn = plUInt64 (*)(plScriptPlayModeEventCallbackFn, void*);
  using plRemovePlayModeHandlerFn = void (*)(plUInt64);
  using plAddLeakRowHandlerFn = plUInt64 (*)(plScriptLeakRowCallbackFn, void*);
  using plRemoveLeakRowHandlerFn = void (*)(plUInt64);

  static plCSharpUtf8Span MakeSpan(plStringView value)
  {
    plCSharpUtf8Span span;
    span.m_pData = value.GetStartPointer();
    span.m_uiLength = value.GetElementCount();
    return span;
  }

  static const plCSharpManagedLifecycleApiV1* QueryLifecycleApi(const plCSharpManagedApiV1* pApi)
  {
    if (pApi == nullptr || pApi->m_QueryExtension == nullptr)
      return nullptr;

    void* pExtension = nullptr;
    if (pApi->m_QueryExtension(MakeSpan("Plasma.Lifecycle"), 1, &pExtension) != plCSharpStatus::Success || pExtension == nullptr)
      return nullptr;

    const auto* pLifecycle = static_cast<const plCSharpManagedLifecycleApiV1*>(pExtension);
    if (pLifecycle->m_uiSize < sizeof(plCSharpManagedLifecycleApiV1) || pLifecycle->m_uiVersion < 1)
      return nullptr;

    return pLifecycle;
  }

  static const plCSharpManagedGenerationApiV2* QueryGenerationApiV2(const plCSharpManagedApiV1* pApi)
  {
    if (pApi == nullptr || pApi->m_QueryExtension == nullptr)
      return nullptr;

    void* pExtension = nullptr;
    if (pApi->m_QueryExtension(MakeSpan("Plasma.Generation"), 2, &pExtension) != plCSharpStatus::Success || pExtension == nullptr)
      return nullptr;

    const auto* pGenV2 = static_cast<const plCSharpManagedGenerationApiV2*>(pExtension);
    if (pGenV2->m_uiSize < sizeof(plCSharpManagedGenerationApiV2) || pGenV2->m_uiVersion < 2)
      return nullptr;

    return pGenV2;
  }

  static plString ReadLastManagedError(const plCSharpManagedApiV1* pApi)
  {
    plString sResult;
    if (pApi == nullptr || pApi->m_GetLastError == nullptr || pApi->m_FreeBuffer == nullptr)
      return sResult;

    plCSharpBuffer error;
    if (pApi->m_GetLastError(&error) == plCSharpStatus::Success && error.m_pData != nullptr)
    {
      sResult = plStringView(static_cast<const char*>(error.m_pData), error.m_uiSize);
      pApi->m_FreeBuffer(&error);
    }
    return sResult;
  }

  static plString ReadStringField(const plVariantDictionary& dict, plStringView sKey)
  {
    const plVariant* pValue = dict.GetValue(sKey);
    if (pValue != nullptr && pValue->IsA<plString>())
      return pValue->Get<plString>();
    return {};
  }

  static double ReadDoubleField(const plVariantDictionary& dict, plStringView sKey, double fDefault = 0.0)
  {
    const plVariant* pValue = dict.GetValue(sKey);
    if (pValue != nullptr && pValue->IsNumber())
      return pValue->ConvertTo<double>();
    return fDefault;
  }

  static plUInt64 ReadUInt64Field(const plVariantDictionary& dict, plStringView sKey, plUInt64 uiDefault = 0)
  {
    const plVariant* pValue = dict.GetValue(sKey);
    if (pValue != nullptr && pValue->IsNumber())
      return pValue->ConvertTo<plUInt64>();
    return uiDefault;
  }

  static plUInt32 ReadUInt32Field(const plVariantDictionary& dict, plStringView sKey, plUInt32 uiDefault = 0)
  {
    const plVariant* pValue = dict.GetValue(sKey);
    if (pValue != nullptr && pValue->IsNumber())
      return pValue->ConvertTo<plUInt32>();
    return uiDefault;
  }

  /// Fingerprints the entry assembly and its managed/native dependency closure. Symbols do not
  /// affect execution, but changed helpers and runtime configuration must invalidate reuse.
  static plResult HashAssemblyContents(plStringView sAssemblyPath, plStringBuilder& out_sKey)
  {
    out_sKey.Clear();

    plUInt64 uiHash = 0x9E3779B97F4A7C15ULL;
    plDynamicArray<plUInt8> buffer;
    buffer.SetCountUninitialized(64 * 1024);

    plStringBuilder directory = sAssemblyPath;
    directory.PathParentDirectory();
    plDynamicArray<plString> dependencies;
    plFileSystemIterator iterator;
    for (iterator.StartSearch(directory, plFileSystemIteratorFlags::ReportFilesRecursive); iterator.IsValid(); iterator.Next())
    {
      plStringBuilder path = iterator.GetCurrentPath();
      path.AppendPath(iterator.GetStats().m_sName);
      if (path.HasExtension("dll") || path.HasExtension("json"))
        dependencies.PushBack(path);
    }
    dependencies.Sort();
    if (dependencies.IsEmpty() || !plOSFile::ExistsFile(sAssemblyPath))
      return PL_FAILURE;
    for (const plString& dependency : dependencies)
    {
      plStringBuilder relative = dependency;
      PL_SUCCEED_OR_RETURN(relative.MakeRelativeTo(directory));
      relative.ReplaceAll("\\", "/");
      const plUInt32 length = relative.GetElementCount();
      uiHash = plHashingUtils::xxHash64(&length, sizeof(length), uiHash);
      uiHash = plHashingUtils::xxHash64(relative.GetData(), length, uiHash);
      plOSFile file;
      PL_SUCCEED_OR_RETURN(file.Open(dependency, plFileOpenMode::Read));
      const plUInt64 size = file.GetFileSize();
      uiHash = plHashingUtils::xxHash64(&size, sizeof(size), uiHash);
      while (true)
      {
        const plUInt64 uiRead = file.Read(buffer.GetData(), buffer.GetCount());
        if (uiRead == 0)
          break;
        uiHash = plHashingUtils::xxHash64(buffer.GetData(), static_cast<size_t>(uiRead), uiHash);
      }
    }

    out_sKey.SetFormat("{}", plArgU(uiHash, 16, true, 16, true));
    return PL_SUCCESS;
  }

#if PL_ENABLED(PL_PLATFORM_WINDOWS)
  static void* ResolveCoreExport(const char* szName)
  {
    if (HMODULE hCore = GetModuleHandleA("plCore.dll"))
    {
      if (FARPROC pProc = GetProcAddress(hCore, szName))
        return reinterpret_cast<void*>(pProc);
    }
    if (HMODULE hMain = GetModuleHandleA(nullptr))
    {
      if (FARPROC pProc = GetProcAddress(hMain, szName))
        return reinterpret_cast<void*>(pProc);
    }
    return nullptr;
  }
#endif
} // namespace

// Fallback Play-mode integration for abi7 engines that do not export plScriptPlayModeEvents.
// Ignored automatically when plScriptPlayModeEvents is dynamically bound.
PL_ON_GLOBAL_EVENT(AfterGameStateActivation)
{
  PL_IGNORE_UNUSED(param0);
  PL_IGNORE_UNUSED(param1);
  PL_IGNORE_UNUSED(param2);
  PL_IGNORE_UNUSED(param3);
  plCSharpProjectRuntime& runtime = plCSharpProjectRuntime::GetSingleton();
  if (!runtime.IsUsingNativePlayModeEvents())
  {
    runtime.NotifyPlayModeEntering();
  }
}

PL_ON_GLOBAL_EVENT(BeforeGameStateDeactivation)
{
  PL_IGNORE_UNUSED(param0);
  PL_IGNORE_UNUSED(param1);
  PL_IGNORE_UNUSED(param2);
  PL_IGNORE_UNUSED(param3);
  plCSharpProjectRuntime& runtime = plCSharpProjectRuntime::GetSingleton();
  if (!runtime.IsUsingNativePlayModeEvents())
  {
    runtime.NotifyPlayModeExiting();
  }
}

plCSharpProjectRuntime& plCSharpProjectRuntime::GetSingleton()
{
  static plCSharpProjectRuntime runtime;
  return runtime;
}

void plCSharpProjectRuntime::StartupLifecycleSubscriptions()
{
  PL_LOCK(m_Mutex);
  if (m_bSubscriptionsActive)
    return;

  m_bSubscriptionsActive = true;
  m_LastLeakPollTime = plTime::Now();

  if (plGameApplicationBase* pApp = plGameApplicationBase::GetGameApplicationBaseInstance())
  {
    m_ExecutionEventSubscription = pApp->m_ExecutionEvents.AddEventHandler(
      plMakeDelegate(&plCSharpProjectRuntime::OnExecutionEvent, this));
  }

#if PL_ENABLED(PL_PLATFORM_WINDOWS)
  if (auto pAddHandler = reinterpret_cast<plAddPlayModeHandlerFn>(ResolveCoreExport("plScriptPlayModeEvents_AddHandler")))
  {
    m_pRemovePlayModeHandlerFn = ResolveCoreExport("plScriptPlayModeEvents_RemoveHandler");
    m_uiPlayModeEventSubscription = pAddHandler(&plCSharpProjectRuntime::OnNativePlayModeEvent, this);
    if (m_uiPlayModeEventSubscription != 0)
    {
      m_bUsingNativePlayModeEvents = true;
    }
  }

  if (auto pAddLeakRow = reinterpret_cast<plAddLeakRowHandlerFn>(ResolveCoreExport("plScriptPlayModeEvents_AddLeakRowHandler")))
  {
    m_pRemoveLeakRowHandlerFn = ResolveCoreExport("plScriptPlayModeEvents_RemoveLeakRowHandler");
    m_uiLeakRowSubscription = pAddLeakRow(&plCSharpProjectRuntime::OnNativeCollectLeakRows, this);
  }
#endif
}

void plCSharpProjectRuntime::ShutdownLifecycleSubscriptions()
{
  plEventSubscriptionID execSub = 0;
  plUInt64 uiPlaySub = 0;
  plUInt64 uiLeakSub = 0;
  void* pRemovePlayFn = nullptr;
  void* pRemoveLeakFn = nullptr;

  {
    PL_LOCK(m_Mutex);
    m_bSubscriptionsActive = false;
    m_bUsingNativePlayModeEvents = false;
    execSub = m_ExecutionEventSubscription;
    m_ExecutionEventSubscription = 0;
    uiPlaySub = m_uiPlayModeEventSubscription;
    m_uiPlayModeEventSubscription = 0;
    uiLeakSub = m_uiLeakRowSubscription;
    m_uiLeakRowSubscription = 0;
    pRemovePlayFn = m_pRemovePlayModeHandlerFn;
    m_pRemovePlayModeHandlerFn = nullptr;
    pRemoveLeakFn = m_pRemoveLeakRowHandlerFn;
    m_pRemoveLeakRowHandlerFn = nullptr;
    m_ReportedLeakedGenerations.Clear();
    m_ReportedLeakedGenerations.Compact();
  }

  if (execSub != 0)
  {
    if (plGameApplicationBase* pApp = plGameApplicationBase::GetGameApplicationBaseInstance())
    {
      pApp->m_ExecutionEvents.RemoveEventHandler(execSub);
    }
  }

  if (uiPlaySub != 0 && pRemovePlayFn != nullptr)
  {
    reinterpret_cast<plRemovePlayModeHandlerFn>(pRemovePlayFn)(uiPlaySub);
  }

  if (uiLeakSub != 0 && pRemoveLeakFn != nullptr)
  {
    reinterpret_cast<plRemoveLeakRowHandlerFn>(pRemoveLeakFn)(uiLeakSub);
  }
}

void plCSharpProjectRuntime::EnsureExecutionEventSubscribed()
{
  PL_LOCK(m_Mutex);
  if (!m_bSubscriptionsActive || m_ExecutionEventSubscription != 0)
    return;

  if (plGameApplicationBase* pApp = plGameApplicationBase::GetGameApplicationBaseInstance())
  {
    m_ExecutionEventSubscription = pApp->m_ExecutionEvents.AddEventHandler(
      plMakeDelegate(&plCSharpProjectRuntime::OnExecutionEvent, this));
  }
}

void plCSharpProjectRuntime::OnExecutionEvent(const plGameApplicationExecutionEvent& e)
{
  if (e.m_Type != plGameApplicationExecutionEvent::Type::BeforeWorldUpdates)
    return;

  if (HasPendingCodeInitializing())
  {
    FlushPendingCodeInitializing();
  }

  const plTime now = plTime::Now();
  if (now - m_LastLeakPollTime >= plTime::MakeFromSeconds(5.0))
  {
    m_LastLeakPollTime = now;
    PollLeakDiagnostics(false);
  }
}

void plCSharpProjectRuntime::OnNativePlayModeEvent(plUInt8 uiType, plUInt8 uiMode, void* pWorld, void* pUserData)
{
  PL_IGNORE_UNUSED(uiMode);
  PL_IGNORE_UNUSED(pWorld);
  auto* pRuntime = static_cast<plCSharpProjectRuntime*>(pUserData);
  if (pRuntime == nullptr)
    return;

  if (uiType == 0) // BeforeEnter
  {
    pRuntime->NotifyPlayModeEntering();
  }
  else if (uiType == 1) // BeforeExit
  {
    pRuntime->NotifyPlayModeExiting();
  }
}

void plCSharpProjectRuntime::OnNativeCollectLeakRows(void* pRows, void* pUserData)
{
  auto* pRuntime = static_cast<plCSharpProjectRuntime*>(pUserData);
  auto* pRowArray = static_cast<plDynamicArray<plProfilerLeakRow>*>(pRows);
  if (pRuntime == nullptr || pRowArray == nullptr)
    return;

  pRuntime->CollectLeakTrackerRows(*pRowArray);
}

void plCSharpProjectRuntime::CollectLeakTrackerRows(plDynamicArray<plProfilerLeakRow>& ref_rows)
{
  plUInt32 uiActiveCount = 0;
  {
    PL_LOCK(m_Mutex);
    uiActiveCount = m_Generations.GetCount();
  }

  plUInt32 uiRetiredCount = 0;
  if (const plCSharpManagedApiV1* pApi = GetManagedApi())
  {
    void* pExtension = nullptr;
    if (pApi->m_QueryExtension != nullptr &&
        pApi->m_QueryExtension(MakeSpan("Plasma.Generation"), 1, &pExtension) == plCSharpStatus::Success &&
        pExtension != nullptr)
    {
      const auto* pRetirement = static_cast<const plCSharpManagedGenerationApiV1*>(pExtension);
      plUInt32 uiOverdue = 0;
      if (pRetirement->m_GetStatus != nullptr)
      {
        pRetirement->m_GetStatus(&uiRetiredCount, &uiOverdue);
      }
    }
  }

  {
    plProfilerLeakRow& row = ref_rows.ExpandAndGetRef();
    row.m_Kind = plProfilerLeakKind::Managed;
    row.m_uiNameId = plProfilerStreamer::InternString("CSharp/ActiveGenerations");
    row.m_Counts.PushBack(uiActiveCount);
  }

  {
    plProfilerLeakRow& row = ref_rows.ExpandAndGetRef();
    row.m_Kind = plProfilerLeakKind::Managed;
    row.m_uiNameId = plProfilerStreamer::InternString("CSharp/RetiredGenerations");
    row.m_Counts.PushBack(uiRetiredCount);
  }
}

void plCSharpProjectRuntime::ReportLifecycleErrors(plStringView sOperation, plStringView sErrorsJson)
{
  if (sErrorsJson.IsEmpty())
    return;

  plRawMemoryStreamReader stream(sErrorsJson.GetStartPointer(), sErrorsJson.GetElementCount());
  plJSONReader reader;
  if (reader.Parse(stream).Failed() || reader.GetTopLevelElementType() != plJSONReader::ElementType::Array)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->ReportManagedError(sOperation, sErrorsJson);
    return;
  }

  plCSharpHost* pHost = plCSharpHost::GetSingleton();
  for (const plVariant& item : reader.GetTopLevelArray())
  {
    if (!item.IsA<plVariantDictionary>())
      continue;

    const plVariantDictionary& entry = item.Get<plVariantDictionary>();
    const plString sCode = ReadStringField(entry, "code");
    const plString sType = ReadStringField(entry, "type");
    const plString sMethod = ReadStringField(entry, "method");
    const plString sMessage = ReadStringField(entry, "message");

    if (pHost != nullptr && !sMessage.IsEmpty())
    {
      plStringBuilder op;
      if (!sType.IsEmpty() && !sMethod.IsEmpty())
        op.SetFormat("{} ({}.{})", sOperation, sType, sMethod);
      else
        op = sOperation;
      pHost->ReportManagedError(op, sMessage);
    }

    plScriptReloadReport report;
    report.m_sLanguage = "C#";
    report.m_sScript = sType;
    report.m_sInstance = sMethod;
    report.m_Outcome = plScriptReloadOutcome::Failed;
    report.m_Fate = plScriptReloadFate::Kept;
    report.m_sCode = sCode.IsEmpty() ? plString(sOperation) : sCode;

    plStringView sFirstLine = sMessage;
    if (const char* szBreak = sFirstLine.FindSubString("\n"))
      sFirstLine = plStringView(sFirstLine.GetStartPointer(), szBreak);
    report.m_sReason = sFirstLine;
    plScriptReloadReports::Report(report);
  }
}

void plCSharpProjectRuntime::FlushPendingCodeInitializing()
{
  plHybridArray<plUInt64, 4> pendingIds;
  {
    PL_LOCK(m_Mutex);
    for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
    {
      if (it.Value().m_bPendingCodeInitializing)
      {
        it.Value().m_bPendingCodeInitializing = false;
        pendingIds.PushBack(it.Value().m_uiId);
      }
    }
    m_uiPendingCodeInitializingCount = 0;
  }

  if (pendingIds.IsEmpty())
    return;

  const plCSharpManagedApiV1* pApi = GetManagedApi();
  const plCSharpManagedLifecycleApiV1* pLifecycle = QueryLifecycleApi(pApi);
  if (pLifecycle == nullptr || pLifecycle->m_NotifyCodeInitializing == nullptr)
    return;

  for (plUInt64 uiGeneration : pendingIds)
  {
    plCSharpBuffer errorsBuf;
    const plCSharpStatus status = pLifecycle->m_NotifyCodeInitializing(uiGeneration, &errorsBuf);
    if (errorsBuf.m_pData != nullptr)
    {
      const plStringView sErrors(static_cast<const char*>(errorsBuf.m_pData), errorsBuf.m_uiSize);
      ReportLifecycleErrors("OnCodeInitializing", sErrors);
      pApi->m_FreeBuffer(&errorsBuf);
    }
    else if (status != plCSharpStatus::Success && status != plCSharpStatus::GenerationNotFound)
    {
      if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
        pHost->LogManagedError("run [OnCodeInitializing] hooks", status);
    }
  }
}

void plCSharpProjectRuntime::NotifyPlayModeEntering()
{
  PL_PROFILE_SCOPE("CSharp.PlayModeEnter");

  FlushPendingCodeInitializing();

  plHybridArray<plUInt64, 4> activeIds;
  {
    PL_LOCK(m_Mutex);
    for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
    {
      activeIds.PushBack(it.Value().m_uiId);
    }
  }

  if (activeIds.IsEmpty())
    return;

  const plCSharpManagedApiV1* pApi = GetManagedApi();
  const plCSharpManagedLifecycleApiV1* pLifecycle = QueryLifecycleApi(pApi);
  if (pLifecycle == nullptr || pLifecycle->m_NotifyPlayMode == nullptr)
    return;

  for (plUInt64 uiGeneration : activeIds)
  {
    plCSharpBuffer errorsBuf;
    const plCSharpStatus status = pLifecycle->m_NotifyPlayMode(uiGeneration, plCSharpPlayModeTransition::EnteringPlayMode, &errorsBuf);
    if (errorsBuf.m_pData != nullptr)
    {
      const plStringView sErrors(static_cast<const char*>(errorsBuf.m_pData), errorsBuf.m_uiSize);
      ReportLifecycleErrors("OnEnteringPlayMode", sErrors);
      pApi->m_FreeBuffer(&errorsBuf);
    }
    else if (status != plCSharpStatus::Success && status != plCSharpStatus::GenerationNotFound)
    {
      if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
        pHost->LogManagedError("run Play-mode enter hooks and static reset", status);
    }
  }
}

void plCSharpProjectRuntime::NotifyPlayModeExiting()
{
  PL_PROFILE_SCOPE("CSharp.PlayModeExit");

  plHybridArray<plUInt64, 4> activeIds;
  {
    PL_LOCK(m_Mutex);
    for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
    {
      activeIds.PushBack(it.Value().m_uiId);
    }
  }

  if (activeIds.IsEmpty())
    return;

  const plCSharpManagedApiV1* pApi = GetManagedApi();
  const plCSharpManagedLifecycleApiV1* pLifecycle = QueryLifecycleApi(pApi);
  if (pLifecycle == nullptr || pLifecycle->m_NotifyPlayMode == nullptr)
    return;

  for (plUInt64 uiGeneration : activeIds)
  {
    plCSharpBuffer errorsBuf;
    const plCSharpStatus status = pLifecycle->m_NotifyPlayMode(uiGeneration, plCSharpPlayModeTransition::ExitingPlayMode, &errorsBuf);
    if (errorsBuf.m_pData != nullptr)
    {
      const plStringView sErrors(static_cast<const char*>(errorsBuf.m_pData), errorsBuf.m_uiSize);
      ReportLifecycleErrors("OnExitingPlayMode", sErrors);
      pApi->m_FreeBuffer(&errorsBuf);
    }
    else if (status != plCSharpStatus::Success && status != plCSharpStatus::GenerationNotFound)
    {
      if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
        pHost->LogManagedError("run Play-mode exit hooks and static reset", status);
    }
  }
}

plUInt32 plCSharpProjectRuntime::PollLeakDiagnostics(bool bForceSweep, double fMinAgeSeconds, plUInt32 uiMinSweeps)
{
  const plCSharpManagedApiV1* pApi = GetManagedApi();
  const plCSharpManagedGenerationApiV2* pGenV2 = QueryGenerationApiV2(pApi);
  if (pGenV2 == nullptr || pGenV2->m_GetDiagnostics == nullptr)
    return 0;

  if (bForceSweep && pGenV2->m_SweepNow != nullptr)
  {
    pGenV2->m_SweepNow();
  }

  plCSharpBuffer diagBuf;
  if (pGenV2->m_GetDiagnostics(&diagBuf) != plCSharpStatus::Success || diagBuf.m_pData == nullptr)
    return 0;

  const plString sJson(plStringView(static_cast<const char*>(diagBuf.m_pData), diagBuf.m_uiSize));
  pApi->m_FreeBuffer(&diagBuf);

  plRawMemoryStreamReader stream(sJson.GetData(), sJson.GetElementCount());
  plJSONReader reader;
  if (reader.Parse(stream).Failed() || reader.GetTopLevelElementType() != plJSONReader::ElementType::Dictionary)
    return 0;

  const plVariantDictionary& root = reader.GetTopLevelObject();
  const plUInt32 uiActiveMessages = ReadUInt32Field(root, "activeMessages", 0);
  const plVariant* pRetired = root.GetValue("retired");
  if (pRetired == nullptr || !pRetired->IsA<plVariantArray>())
    return 0;

  plHybridArray<plUInt64, 16> liveRetiredIds;
  plHybridArray<plScriptReloadReport, 4> pendingReports;
  plUInt32 uiOverdueCount = 0;

  for (const plVariant& entryVal : pRetired->Get<plVariantArray>())
  {
    if (!entryVal.IsA<plVariantDictionary>())
      continue;

    const plVariantDictionary& entry = entryVal.Get<plVariantDictionary>();
    const plUInt64 uiGen = ReadUInt64Field(entry, "generation", 0);
    if (uiGen == 0)
      continue;

    liveRetiredIds.PushBack(uiGen);

    const double fAgeSeconds = ReadDoubleField(entry, "ageSeconds", 0.0);
    const plUInt32 uiSweeps = ReadUInt32Field(entry, "sweeps", 0);
    if (fAgeSeconds < fMinAgeSeconds || uiSweeps < uiMinSweeps)
      continue;

    ++uiOverdueCount;

    bool bNewlyReported = false;
    {
      PL_LOCK(m_Mutex);
      bNewlyReported = !m_ReportedLeakedGenerations.Insert(uiGen);
    }
    if (!bNewlyReported)
      continue;

    const plString sAssembly = ReadStringField(entry, "assembly");
    const plUInt32 uiUnownedClients = ReadUInt32Field(entry, "unownedClients", 0);

    plStringBuilder sReason;
    sReason.SetFormat(
      "Retired C# generation {} ({}) is still alive after {}s ({} GC sweeps).",
      uiGen, sAssembly.IsEmpty() ? plStringView("unknown") : sAssembly.GetView(), plArgF(fAgeSeconds, 1), uiSweeps);

    plStringBuilder sDetail;
    sDetail.Set("Check static fields, event subscriptions, background tasks, or unowned clients; use dotnet-dump analyze / gcroot if needed.");
    if (uiUnownedClients > 0)
      sDetail.AppendFormat(" Unowned clients: {}.", uiUnownedClients);
    if (uiActiveMessages > 0)
      sDetail.AppendFormat(" Active managed messages: {}.", uiActiveMessages);

    if (const plVariant* pErrors = entry.GetValue("unloadErrors"); pErrors != nullptr && pErrors->IsA<plVariantArray>())
    {
      const plVariantArray& errArr = pErrors->Get<plVariantArray>();
      if (!errArr.IsEmpty())
        sDetail.AppendFormat(" Unload hook errors: {}.", errArr.GetCount());
    }

    plLog::Warning("C-LEAK-WARN: {} {}", sReason, sDetail);

    plScriptReloadReport& report = pendingReports.ExpandAndGetRef();
    report.m_sLanguage = "C#";
    report.m_sScript = sAssembly;
    report.m_Outcome = plScriptReloadOutcome::Failed;
    report.m_Fate = plScriptReloadFate::Kept;
    report.m_sCode = "C-LEAK-WARN";
    report.m_sReason = sReason;
    report.m_sDetail = sDetail;
  }

  // Prune any previously warned generations that have now been collected.
  {
    PL_LOCK(m_Mutex);
    plHybridArray<plUInt64, 8> toRemove;
    for (auto it = m_ReportedLeakedGenerations.GetIterator(); it.IsValid(); ++it)
    {
      if (!liveRetiredIds.Contains(it.Key()))
        toRemove.PushBack(it.Key());
    }
    for (plUInt64 uiId : toRemove)
      m_ReportedLeakedGenerations.Remove(uiId);
  }

  for (const plScriptReloadReport& report : pendingReports)
  {
    plScriptReloadReports::Report(report);
  }

  return uiOverdueCount;
}

plResult plCSharpProjectRuntime::AcquireGeneration(
  plStringView sAssemblyPath, plStringView sShadowCopyRoot,
  plCSharpGenerationLease& out_lease, plString& out_sDescriptorJson)
{
  PL_PROFILE_SCOPE("CSharp.AcquireGeneration");

  out_lease = {};
  out_sDescriptorJson.Clear();

  plCSharpHost* pHost = plCSharpHost::GetSingleton();
  if (pHost == nullptr || pHost->Initialize().Failed())
  {
    plLog::Error("The C# runtime host could not be initialized.");
    return PL_FAILURE;
  }

  EnsureExecutionEventSubscribed();

  const plCSharpManagedApiV1* pApi = pHost->GetManagedApi();
  if (pApi == nullptr)
    return PL_FAILURE;

  // Keyed on contents rather than path. The container is extracted to a directory named after its
  // asset hash, which moves whenever anything in the container changes - including a PDB or a
  // reordered deps.json. Keying on the path alone therefore swapped the load context, and destroyed
  // and recreated every live script instance, for rebuilds that produced exactly the same code.
  plStringBuilder generationKey;
  if (HashAssemblyContents(sAssemblyPath, generationKey).Failed())
  {
    plLog::Error("Could not fingerprint the C# assembly '{}'.", sAssemblyPath);
    return PL_FAILURE;
  }

  const plString sAssemblyName(plPathUtils::GetFileNameAndExtension(sAssemblyPath));
  plString generationKeyString(generationKey);
  plHybridArray<plUInt64, 4> generationsToDeinitialize;

  {
    PL_LOCK(m_Mutex);

    Generation* pExisting = nullptr;
    if (m_Generations.TryGetValue(generationKeyString, pExisting) && pExisting != nullptr)
    {
      SetOutcome("C-SAME|The rebuild produced the same code; the running generation was kept.");
      ++pExisting->m_uiRefCount;
      out_lease.m_sGenerationKey = generationKeyString;
      out_lease.m_uiGeneration = pExisting->m_uiId;
      out_sDescriptorJson = pExisting->m_sDescriptorJson;
      return PL_SUCCESS;
    }

    plCSharpGenerationLoadDesc loadDesc;
    loadDesc.m_AssemblyPath = MakeSpan(sAssemblyPath);
    loadDesc.m_ShadowCopyRoot = MakeSpan(sShadowCopyRoot);
    void* pExtension = nullptr;
    if (pApi->m_QueryExtension(MakeSpan("Plasma.HotReload"), 1, &pExtension) == plCSharpStatus::Success && pExtension != nullptr)
    {
      const auto* pUpdates = static_cast<const plCSharpManagedHotReloadApiV1*>(pExtension);
      plUInt64 uiUpdated = 0;
      if (pUpdates->m_uiSize >= sizeof(plCSharpManagedHotReloadApiV1) && pUpdates->m_uiVersion == 1 &&
          pUpdates->m_TryUpdate != nullptr && pUpdates->m_TryUpdate(&loadDesc, &uiUpdated) == plCSharpStatus::Success)
      {
        for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
        {
          if (it.Value().m_uiId != uiUpdated)
            continue;
          Generation updated = it.Value();
          ++updated.m_uiRefCount;
          const plString previousKey = it.Key();
          m_Generations.Remove(previousKey);
          m_Generations.Insert(generationKeyString, updated);
          out_lease.m_sGenerationKey = generationKeyString;
          out_lease.m_uiGeneration = uiUpdated;
          out_sDescriptorJson = updated.m_sDescriptorJson;
          plLog::Success("C# generation {} updated in place; live script state retained.", uiUpdated);
          SetOutcome("C-INPLACE|Only method bodies changed; applied as a metadata update. Constructors, field initializers and Initialize did not run.");
          return PL_SUCCESS;
        }
      }

      // The managed side names why it could not patch in place ("CODE|sentence").
      SetOutcome("C-FULL|The full assembly was loaded.");
      const plString sError = ReadLastManagedError(pApi);
      if (sError.StartsWith("C-"))
        SetOutcome(sError);
    }

    if (m_uiIncompleteUnloadCount >= 3)
    {
      plLog::Error(
        "C# scripting has three collectible generations that did not unload. "
        "Restart the editor engine before loading another script build.");
      SetOutcome("C-LEAK-STUCK|Three script generations did not unload; restart the engine process to load another build.");
      plScriptReloadReport report;
      report.m_sLanguage = "C#";
      report.m_sScript = sAssemblyName;
      report.m_Outcome = plScriptReloadOutcome::Failed;
      report.m_Fate = plScriptReloadFate::Kept;
      report.m_sCode = "C-LEAK-STUCK";
      report.m_sReason = "Three script generations did not unload; restart the engine process to load another build.";
      plScriptReloadReports::Report(report);
      return PL_FAILURE;
    }

    pExtension = nullptr;
    if (pApi->m_QueryExtension(MakeSpan("Plasma.Generation"), 1, &pExtension) == plCSharpStatus::Success && pExtension != nullptr)
    {
      const auto* pRetirement = static_cast<const plCSharpManagedGenerationApiV1*>(pExtension);
      plUInt32 pending = 0, overdue = 0;
      if (pRetirement->m_GetStatus(&pending, &overdue) == plCSharpStatus::Success && pending >= 16)
      {
        plStringBuilder sReason;
        sReason.SetFormat(
          "Sixteen retired script generations ({} overdue) are waiting for collection; reload refused until collected or engine restarts.",
          overdue);
        plLog::Error("C-LEAK-STUCK: {}", sReason);
        plStringBuilder sCodeAndReason;
        sCodeAndReason.Set("C-LEAK-STUCK|", sReason);
        SetOutcome(sCodeAndReason);

        plScriptReloadReport report;
        report.m_sLanguage = "C#";
        report.m_sScript = sAssemblyName;
        report.m_Outcome = plScriptReloadOutcome::Failed;
        report.m_Fate = plScriptReloadFate::Kept;
        report.m_sCode = "C-LEAK-STUCK";
        report.m_sReason = sReason;
        report.m_sDetail = "Use dotnet-dump analyze / gcroot to inspect what holds a reference to retired AssemblyLoadContexts.";
        plScriptReloadReports::Report(report);
        return PL_FAILURE;
      }
    }

    plUInt64 uiGeneration = 0;
    pExtension = nullptr;
    if (pApi->m_QueryExtension(MakeSpan("Plasma.ImmutableGenerations"), 1, &pExtension) == plCSharpStatus::Success)
      loadDesc.m_uiFlags = 1; // The resource backend validated and extracted this process-local, immutable container.
    plCSharpStatus status = pApi->m_LoadGeneration(&loadDesc, &uiGeneration);
    if (status != plCSharpStatus::Success)
    {
      const plString sLastError = ReadLastManagedError(pApi);
      if (sLastError.StartsWith("C-HOOK-LOAD|"))
      {
        plStringView sReasonView(sLastError.GetData() + 12, sLastError.GetView().GetEndPointer());
        plStringView sFirstLine = sReasonView;
        if (const char* szBreak = sFirstLine.FindSubString("\n"))
          sFirstLine = plStringView(sFirstLine.GetStartPointer(), szBreak);

        plStringBuilder sOutcome;
        sOutcome.Set("C-HOOK-LOAD|", sFirstLine);
        SetOutcome(sOutcome);

        plScriptReloadReport report;
        report.m_sLanguage = "C#";
        report.m_sScript = sAssemblyName;
        report.m_Outcome = plScriptReloadOutcome::Failed;
        report.m_Fate = plScriptReloadFate::Kept;
        report.m_sCode = "C-HOOK-LOAD";
        report.m_sReason = sFirstLine;
        report.m_sDetail = "New generation aborted; previous generation kept running.";
        plScriptReloadReports::Report(report);
      }

      pHost->LogManagedError("load script generation", status);
      return PL_FAILURE;
    }

    plCSharpBuffer descriptor;
    status = pApi->m_GetGenerationDescriptor(uiGeneration, &descriptor);
    if (status != plCSharpStatus::Success || descriptor.m_pData == nullptr)
    {
      pHost->LogManagedError("read script generation descriptor", status);
      plCSharpUnloadReport report;
      const plCSharpStatus unloadStatus =
        pApi->m_UnloadGeneration(uiGeneration, &report);
      if (unloadStatus != plCSharpStatus::Success ||
          report.m_bLoadContextAlive != 0)
      {
        ++m_uiIncompleteUnloadCount;
        pHost->LogManagedError(
          "clean up generation after descriptor failure", unloadStatus);
      }
      return PL_FAILURE;
    }

    plString descriptorJson(plStringView(
      static_cast<const char*>(descriptor.m_pData), descriptor.m_uiSize));
    pApi->m_FreeBuffer(&descriptor);

    // Notify any previous active generations of the same assembly that they are being replaced.
    for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
    {
      if (!it.Value().m_bCodeDeinitializingCalled &&
          it.Value().m_sAssemblyName.IsEqual_NoCase(sAssemblyName))
      {
        it.Value().m_bCodeDeinitializingCalled = true;
        generationsToDeinitialize.PushBack(it.Value().m_uiId);
      }
    }

    Generation& generation = m_Generations[generationKeyString];
    generation.m_uiId = uiGeneration;
    generation.m_uiRefCount = 1;
    generation.m_sAssemblyName = sAssemblyName;
    generation.m_sDescriptorJson = descriptorJson;
    generation.m_bPendingCodeInitializing = true;
    generation.m_bCodeDeinitializingCalled = false;
    m_uiPendingCodeInitializingCount.Increment();

    plCSharpConsoleRegistry::GetSingleton().RegisterGeneration(uiGeneration, descriptorJson);

    plLog::Success("C# script generation {} loaded from '{}' (code {}).", uiGeneration,
      sAssemblyPath, generationKeyString);

    out_lease.m_sGenerationKey = generationKeyString;
    out_lease.m_uiGeneration = uiGeneration;
    out_sDescriptorJson = std::move(descriptorJson);
  }

  // Run [OnCodeDeinitializing] on replaced generations outside m_Mutex.
  if (!generationsToDeinitialize.IsEmpty())
  {
    if (const plCSharpManagedLifecycleApiV1* pLifecycle = QueryLifecycleApi(pApi);
        pLifecycle != nullptr && pLifecycle->m_NotifyCodeDeinitializing != nullptr)
    {
      for (plUInt64 uiOldGen : generationsToDeinitialize)
      {
        plCSharpBuffer errorsBuf;
        const plCSharpStatus deinitStatus = pLifecycle->m_NotifyCodeDeinitializing(uiOldGen, &errorsBuf);
        if (errorsBuf.m_pData != nullptr)
        {
          const plStringView sErrors(static_cast<const char*>(errorsBuf.m_pData), errorsBuf.m_uiSize);
          ReportLifecycleErrors("OnCodeDeinitializing", sErrors);
          pApi->m_FreeBuffer(&errorsBuf);
        }
        else if (deinitStatus != plCSharpStatus::Success && deinitStatus != plCSharpStatus::GenerationNotFound)
        {
          pHost->LogManagedError("run [OnCodeDeinitializing] hooks", deinitStatus);
        }
      }
    }
  }

  // Opportunistic leak diagnostics check on full loads.
  PollLeakDiagnostics(false);

  return PL_SUCCESS;
}

void plCSharpProjectRuntime::SetOutcome(plStringView sCodeAndReason)
{
  const char* szBar = sCodeAndReason.FindSubString("|");
  if (szBar == nullptr)
  {
    m_sLastCode = sCodeAndReason;
    m_sLastReason.Clear();
    return;
  }

  m_sLastCode = plStringView(sCodeAndReason.GetStartPointer(), szBar);
  m_sLastReason = plStringView(szBar + 1, sCodeAndReason.GetEndPointer());
}

void plCSharpProjectRuntime::GetLastOutcome(plString& out_sCode, plString& out_sReason) const
{
  PL_LOCK(m_Mutex);
  out_sCode = m_sLastCode.GetView();
  out_sReason = m_sLastReason.GetView();
}

void plCSharpProjectRuntime::ReleaseGeneration(plCSharpGenerationLease& inout_lease)
{
  if (!inout_lease.IsValid())
    return;

  plUInt64 uiGeneration = 0;
  bool bNeedDeinitializing = false;
  {
    PL_LOCK(m_Mutex);

    Generation* pGeneration = nullptr;
    // An in-place update changes the content key while existing class resources still own
    // leases to the preceding key. The generation id remains the ownership identity.
    plString currentKey = inout_lease.m_sGenerationKey;
    if (!m_Generations.TryGetValue(inout_lease.m_sGenerationKey, pGeneration) ||
        pGeneration == nullptr || pGeneration->m_uiId != inout_lease.m_uiGeneration)
    {
      pGeneration = nullptr;
      for (auto it = m_Generations.GetIterator(); it.IsValid(); ++it)
      {
        if (it.Value().m_uiId == inout_lease.m_uiGeneration)
        {
          pGeneration = &it.Value();
          currentKey = it.Key();
          break;
        }
      }
      if (pGeneration == nullptr)
      {
        inout_lease = {};
        return;
      }
    }

    if (--pGeneration->m_uiRefCount > 0)
    {
      inout_lease = {};
      return;
    }

    uiGeneration = pGeneration->m_uiId;
    if (pGeneration->m_bPendingCodeInitializing)
    {
      pGeneration->m_bPendingCodeInitializing = false;
      m_uiPendingCodeInitializingCount.Decrement();
    }
    if (!pGeneration->m_bCodeDeinitializingCalled)
    {
      pGeneration->m_bCodeDeinitializingCalled = true;
      bNeedDeinitializing = true;
    }

    m_Generations.Remove(currentKey);
    if (m_Generations.IsEmpty())
      m_Generations.Compact();
  }

  inout_lease = {};

  // Strictly before the unload. A registered command holds a method id into the load context that is
  // about to be collected, and unlike a script instance it is reachable from a console keystroke at
  // any time. This also has to happen when the unload below fails.
  plCSharpConsoleRegistry::GetSingleton().UnregisterGeneration(uiGeneration);

  const plCSharpManagedApiV1* pApi = GetManagedApi();
  if (pApi == nullptr)
    return;

  // Ensure [OnCodeDeinitializing] always ran before [OnCodeUnloading], even when unloading without a replacement.
  if (bNeedDeinitializing)
  {
    if (const plCSharpManagedLifecycleApiV1* pLifecycle = QueryLifecycleApi(pApi);
        pLifecycle != nullptr && pLifecycle->m_NotifyCodeDeinitializing != nullptr)
    {
      plCSharpBuffer errorsBuf;
      const plCSharpStatus deinitStatus = pLifecycle->m_NotifyCodeDeinitializing(uiGeneration, &errorsBuf);
      if (errorsBuf.m_pData != nullptr)
      {
        const plStringView sErrors(static_cast<const char*>(errorsBuf.m_pData), errorsBuf.m_uiSize);
        ReportLifecycleErrors("OnCodeDeinitializing", sErrors);
        pApi->m_FreeBuffer(&errorsBuf);
      }
      else if (deinitStatus != plCSharpStatus::Success && deinitStatus != plCSharpStatus::GenerationNotFound)
      {
        if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
          pHost->LogManagedError("run [OnCodeDeinitializing] hooks", deinitStatus);
      }
    }
  }

  void* pExtension = nullptr;
  if (pApi->m_QueryExtension(MakeSpan("Plasma.Generation"), 1, &pExtension) == plCSharpStatus::Success && pExtension != nullptr)
  {
    const auto* pRetirement = static_cast<const plCSharpManagedGenerationApiV1*>(pExtension);
    if (pRetirement->m_Retire(uiGeneration) == plCSharpStatus::Success)
      return;
  }

  plCSharpUnloadReport report;
  const plCSharpStatus status = pApi->m_UnloadGeneration(uiGeneration, &report);
  if (status == plCSharpStatus::Success && report.m_bLoadContextAlive == 0)
    return;

  plUInt32 uiIncompleteUnloadCount = 0;
  {
    PL_LOCK(m_Mutex);
    ++m_uiIncompleteUnloadCount;
    uiIncompleteUnloadCount = m_uiIncompleteUnloadCount;
  }

  if (status == plCSharpStatus::UnloadIncomplete ||
      report.m_bLoadContextAlive != 0)
  {
    plLog::Error(
      "C# generation {} did not unload after {} GC cycles. Live managed instances: {}. "
      "Incomplete unload count: {}.",
      uiGeneration, report.m_uiGcCycles, report.m_uiLiveInstances,
      uiIncompleteUnloadCount);
  }
  else if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("unload script generation", status);

    plLog::Error(
      "C# generation {} could not be unloaded. Incomplete unload count: {}.",
      uiGeneration, uiIncompleteUnloadCount);
  }

  if (uiIncompleteUnloadCount >= 3)
  {
    plLog::Error(
      "C# hot reload has leaked three collectible generations. Restart the editor engine "
      "before loading further builds.");
  }
}

const plCSharpManagedApiV1* plCSharpProjectRuntime::GetManagedApi() const
{
  plCSharpHost* pHost = plCSharpHost::GetSingleton();
  return pHost != nullptr ? pHost->GetManagedApi() : nullptr;
}
