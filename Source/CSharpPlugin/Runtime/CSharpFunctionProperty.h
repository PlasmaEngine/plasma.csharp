#pragma once

#include <CSharpPlugin/CSharpPluginDLL.h>
#include <Core/Scripting/ScriptRTTI.h>
#include <Foundation/Communication/Message.h>
#include <Foundation/Containers/DynamicArray.h>

/// Opaque synchronous envelope used to route user-defined C# messages through
/// the native world. The managed registry owns the actual message object for
/// the duration of SendMessage(), so reference-type mutations are visible to
/// the sender without serializing arbitrary managed object graphs.
struct PL_CSHARPPLUGIN_DLL plMsgDeliverCSharpMsg : public plMessage
{
  PL_DECLARE_MESSAGE_TYPE(plMsgDeliverCSharpMsg, plMessage);

  plUInt64 m_uiMessageId = 0;
  plUInt64 m_uiPayloadToken = 0;
};

/// A lifecycle method, or a [ScriptFunction] method that other scripts and visual scripts can call.
class PL_CSHARPPLUGIN_DLL plCSharpFunctionProperty : public plScriptFunctionProperty
{
public:
  /// A lifecycle method: Update takes the frame time, the others take nothing.
  plCSharpFunctionProperty(plStringView sName, plUInt64 uiMethodId);

  /// A [ScriptFunction]. Types are managed type names such as "System.Single" or "Plasma.Vec3";
  /// an empty return type means the function returns nothing.
  plCSharpFunctionProperty(plStringView sName, plUInt64 uiFunctionId, plStringView sReturnManagedType,
    plArrayPtr<const plString> parameterManagedTypes);

  /// The reflected type a [ScriptFunction] value of this managed type is passed as, or nullptr when it has none.
  static const plRTTI* GetReflectedType(plStringView sManagedType);

  virtual plFunctionType::Enum GetFunctionType() const override { return plFunctionType::Member; }
  virtual const plRTTI* GetReturnType() const override;
  virtual plBitflags<plPropertyFlags> GetReturnFlags() const override;
  virtual plUInt32 GetArgumentCount() const override;
  virtual const plRTTI* GetArgumentType(plUInt32 uiParamIndex) const override;
  virtual plBitflags<plPropertyFlags> GetArgumentFlags(plUInt32 uiParamIndex) const override;
  virtual void Execute(
    void* pInstance, plArrayPtr<plVariant> arguments, plVariant& out_returnValue) const override;

private:
  static plBitflags<plPropertyFlags> GetFlags(const plRTTI* pType);

  plUInt64 m_uiMethodId = 0;
  bool m_bScriptFunction = false;
  plString m_sReturnManagedType;
  const plRTTI* m_pReturnType = nullptr;
  plDynamicArray<const plRTTI*> m_ParameterTypes;
};

class PL_CSHARPPLUGIN_DLL plCSharpMessageHandler : public plScriptMessageHandler
{
public:
  plCSharpMessageHandler(const plScriptMessageDesc& desc, plUInt64 uiMessageHandlerId);

  static void Dispatch(
    plAbstractMessageHandler* pSelf, void* pInstance, plMessage& ref_msg);

private:
  plUInt64 m_uiMessageHandlerId = 0;
};
