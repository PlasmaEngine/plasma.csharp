#pragma once

#include <CSharpPlugin/CSharpPluginDLL.h>
#include <CSharpPlugin/Hosting/CSharpAbi.h>
#include <Foundation/Communication/Event.h>
#include <Foundation/Containers/HashSet.h>
#include <Foundation/Containers/HashTable.h>
#include <Foundation/Strings/String.h>
#include <Foundation/Threading/AtomicInteger.h>
#include <Foundation/Threading/Mutex.h>
#include <Foundation/Time/Time.h>

struct plGameApplicationExecutionEvent;
struct plProfilerLeakRow;

struct plCSharpGenerationLease
{
  /// Fingerprint of the assembly's contents, not its path. Two containers built from the same sources
  /// carry byte-identical IL and therefore share one generation.
  plString m_sGenerationKey;
  plUInt64 m_uiGeneration = 0;

  bool IsValid() const { return m_uiGeneration != 0; }
};

/// Shares one collectible AssemblyLoadContext across all script-class resources from a project build.
class PL_CSHARPPLUGIN_DLL plCSharpProjectRuntime
{
public:
  static plCSharpProjectRuntime& GetSingleton();

  /// Subscribes to engine execution events, Play-mode transitions, and leak-tracker callbacks.
  void StartupLifecycleSubscriptions();
  void ShutdownLifecycleSubscriptions();

  /// Loads, or reuses, the generation for the assembly at \a sAssemblyPath. Reuse is decided by the
  /// assembly's contents: a rebuild that produced identical IL keeps the live generation, and every
  /// script instance in the world keeps running.
  plResult AcquireGeneration(plStringView sAssemblyPath, plStringView sShadowCopyRoot,
    plCSharpGenerationLease& out_lease, plString& out_sDescriptorJson);
  void ReleaseGeneration(plCSharpGenerationLease& inout_lease);

  /// Runs queued [OnCodeInitializing] hooks on the main thread for newly loaded generations.
  void FlushPendingCodeInitializing();
  bool HasPendingCodeInitializing() const { return m_uiPendingCodeInitializingCount != 0; }

  /// Notifies all active generations of a Play-mode / Simulate enter or exit transition.
  void NotifyPlayModeEntering();
  void NotifyPlayModeExiting();

  /// Polls retired generation diagnostics and emits deduplicated C-LEAK-WARN reports for overdue ALCs.
  /// Returns the number of overdue retired contexts observed.
  plUInt32 PollLeakDiagnostics(bool bForceSweep = false, double fMinAgeSeconds = 30.0, plUInt32 uiMinSweeps = 2);

  /// Whether the runtime is receiving Play-mode transitions via plScriptPlayModeEvents rather than
  /// the plGlobalEvent fallback.
  bool IsUsingNativePlayModeEvents() const { return m_bUsingNativePlayModeEvents; }

  /// Why the last AcquireGeneration went the way it did: a reason code ("C-INPLACE", "C-FIELDS", ...) and a sentence,
  /// for the reload reports.
  void GetLastOutcome(plString& out_sCode, plString& out_sReason) const;

  const plCSharpManagedApiV1* GetManagedApi() const;

private:
  struct Generation
  {
    plUInt64 m_uiId = 0;
    plUInt32 m_uiRefCount = 0;
    plString m_sAssemblyName;
    plString m_sDescriptorJson;
    bool m_bPendingCodeInitializing = false;
    bool m_bCodeDeinitializingCalled = false;
  };

  void SetOutcome(plStringView sCodeAndReason);
  void EnsureExecutionEventSubscribed();
  void OnExecutionEvent(const plGameApplicationExecutionEvent& e);
  void ReportLifecycleErrors(plStringView sOperation, plStringView sErrorsJson);
  void CollectLeakTrackerRows(plDynamicArray<plProfilerLeakRow>& ref_rows);

  static void OnNativePlayModeEvent(plUInt8 uiType, plUInt8 uiMode, void* pWorld, void* pUserData);
  static void OnNativeCollectLeakRows(void* pRows, void* pUserData);

  mutable plMutex m_Mutex;
  plHashTable<plString, Generation> m_Generations;
  plHashSet<plUInt64, plHashHelper<plUInt64>, plStaticsAllocatorWrapper> m_ReportedLeakedGenerations;
  plUInt32 m_uiIncompleteUnloadCount = 0;
  plAtomicInteger32 m_uiPendingCodeInitializingCount = 0;
  plAtomicBool m_bSubscriptionsActive = false;
  plAtomicBool m_bUsingNativePlayModeEvents = false;
  plEventSubscriptionID m_ExecutionEventSubscription = 0;
  plUInt64 m_uiPlayModeEventSubscription = 0;
  plUInt64 m_uiLeakRowSubscription = 0;
  void* m_pRemovePlayModeHandlerFn = nullptr;
  void* m_pRemoveLeakRowHandlerFn = nullptr;
  plTime m_LastLeakPollTime;
  plHybridString<32, plStaticsAllocatorWrapper> m_sLastCode;    ///< statics allocator: the runtime outlives the leak check
  plHybridString<160, plStaticsAllocatorWrapper> m_sLastReason;
};
