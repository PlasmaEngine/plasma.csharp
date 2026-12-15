#pragma once

#include <CSharpPlugin/CSharpPluginDLL.h>
#include <CSharpPlugin/Hosting/CSharpAbi.h>
#include <Core/Scripting/Bindings/ScriptBindingRegistry.h>
#include <Foundation/Configuration/Plugin.h>
#include <Foundation/Containers/HashTable.h>
#include <Foundation/Threading/Mutex.h>
#include <Foundation/Types/RefCounted.h>
#include <Foundation/Types/SharedPtr.h>

/// Runtime projection of the shared reflection-driven binding schema.
class PL_CSHARPPLUGIN_DLL plCSharpBindingRuntime
{
public:
  static plCSharpBindingRuntime& GetSingleton();

  plResult Startup();
  void Shutdown();
  plResult Refresh();
  plResult GetSchemaHash(plUInt64& out_uiSchemaHash);

  plCSharpStatus ValidateObject(
    plCSharpObjectHandle object, plUInt32 uiExpectedKind) const;
  plCSharpStatus InvokeReflected(plUInt64 uiBindingId, plCSharpObjectHandle target,
    const plCSharpValue* pArguments, plUInt32 uiArgumentCount, plCSharpValue* out_pResult);
  plCSharpStatus ReleaseValue(plCSharpValue* pValue) const;

  /// Hands a native object to managed code: registers it and tracks it on the calling script's borrowed handles.
  /// A null object gives an empty handle. Fails outside a script call and for objects of another world.
  static plResult ExportObject(void* pObject, const plRTTI* pType, plCSharpObjectHandle& out_handle);

  /// Resolves a handle to an object of the calling script's world: InstanceNotFound for a deleted object,
  /// InvalidArgument for an empty handle or an object of another world.
  static plCSharpStatus ResolveInScope(plCSharpObjectHandle handle, void*& out_pObject, const plRTTI*& out_pType);

  /// Sets member properties of a reflected object from (binding property id, value) pairs, converting each value
  /// like a property setter call does. Ids of properties the object's type does not have fail with MemberNotFound.
  plCSharpStatus SetPropertiesById(void* pObject, const plRTTI* pType, const plUInt64* pPropertyIds,
    const plCSharpValue* pValues, plUInt32 uiCount);

private:
  /// What a binding id calls, resolved once per snapshot so a call is one hash lookup.
  struct CallPlan
  {
    const plScriptBindingFunctionDesc* m_pFunction = nullptr;
    const plScriptBindingPropertyDesc* m_pProperty = nullptr;
    const plRTTI* m_pDeclaringType = nullptr;
  };

  /// A snapshot and its call plans. Calls hold a reference while they run, so a plugin change can
  /// replace the current snapshot without waiting for them and without invalidating their plan.
  struct SnapshotData : public plRefCounted
  {
    plScriptBindingSnapshot m_Snapshot;
    plHashTable<plUInt64, CallPlan> m_Plans;
  };

  void PluginEventHandler(const plPluginEvent& eventData);
  bool EnsureSnapshotLocked();

  plCSharpStatus InvokeFunction(const plScriptBindingFunctionDesc& function, const plRTTI* pDeclaringType,
    plCSharpObjectHandle target, const plCSharpValue* pArguments,
    plUInt32 uiArgumentCount, plCSharpValue* out_pResult);
  plCSharpStatus InvokeProperty(const plScriptBindingPropertyDesc& property, const plRTTI* pDeclaringType,
    plCSharpObjectHandle target, const plCSharpValue* pArguments,
    plUInt32 uiArgumentCount, plCSharpValue* out_pResult);

  mutable plMutex m_Mutex;
  plSharedPtr<SnapshotData> m_pSnapshot;
  plUInt64 m_uiSchemaHash = 0;
  bool m_bSnapshotValid = false;
  bool m_bPluginChangesInProgress = false;
  bool m_bSubscribedToPluginEvents = false;
};
