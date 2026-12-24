#include <CSharpPlugin/CSharpPluginPCH.h>

#include <CSharpPlugin/Hosting/CSharpHost.h>
#include <CSharpPlugin/Runtime/CSharpInstance.h>
#include <CSharpPlugin/Runtime/CSharpObjectRegistry.h>
#include <Core/Scripting/ScriptComponent.h>
#include <Core/World/GameObject.h>
#include <Core/World/World.h>
#include <Foundation/Types/TypedPointer.h>

namespace
{
  static plStringView GetLifecycleName(plUInt64 uiMethodId)
  {
    switch (uiMethodId)
    {
      case plComponent_ScriptBaseClassFunctions::Initialize:
        return "Initialize";
      case plComponent_ScriptBaseClassFunctions::Deinitialize:
        return "Deinitialize";
      case plComponent_ScriptBaseClassFunctions::OnActivated:
        return "OnActivated";
      case plComponent_ScriptBaseClassFunctions::OnDeactivated:
        return "OnDeactivated";
      case plComponent_ScriptBaseClassFunctions::OnSimulationStarted:
        return "OnSimulationStarted";
      case plComponent_ScriptBaseClassFunctions::Update:
        return "Update";
      default:
        return "Unknown lifecycle method";
    }
  }

  static plCSharpValue MakeDoubleValue(double value)
  {
    plCSharpValue result;
    result.m_Kind = plCSharpValueKind::Double;
    plMemoryUtils::RawByteCopy(&result.m_uiPayload0, &value, sizeof(value));
    return result;
  }

  /// Registers an object with the script instance of the current execution scope.
  /// Returns an empty handle when that is not possible.
  static plCSharpObjectHandle RegisterBorrowedObject(const plTypedPointer& pointer)
  {
    plCSharpNativeObjectKind kind = plCSharpNativeObjectKind::ReflectedObject;
    if (pointer.m_pType->IsDerivedFrom<plWorld>())
      kind = plCSharpNativeObjectKind::World;
    else if (pointer.m_pType->IsDerivedFrom<plGameObject>())
      kind = plCSharpNativeObjectKind::GameObject;
    else if (pointer.m_pType->IsDerivedFrom<plComponent>())
      kind = plCSharpNativeObjectKind::Component;

    auto& registry = plCSharpObjectRegistry::GetSingleton();
    const plCSharpObjectHandle handle = registry.RegisterObject(pointer.m_pObject, pointer.m_pType, kind);
    if (handle.m_uiValue == 0 || plCSharpExecutionScope::TrackBorrowedHandle(handle))
      return handle;

    registry.UnregisterObject(handle);
    return {};
  }

  /// The object that a game object or component handle names, or an empty value when it no longer exists.
  /// Every other value is returned unchanged.
  static plVariant ResolveObjectHandle(plWorld* pWorld, const plVariant& value)
  {
    if (value.IsA<plGameObjectHandle>())
    {
      plGameObject* pObject = nullptr;
      if (pWorld == nullptr || !pWorld->TryGetObject(value.Get<plGameObjectHandle>(), pObject))
        return {};

      return plTypedPointer(pObject, plGetStaticRTTI<plGameObject>());
    }

    if (value.IsA<plComponentHandle>())
    {
      plComponent* pComponent = nullptr;
      if (pWorld == nullptr || !pWorld->TryGetComponent(value.Get<plComponentHandle>(), pComponent))
        return {};

      return plTypedPointer(pComponent, pComponent->GetDynamicRTTI());
    }

    return value;
  }

  static plResult VariantToManagedValue(const plVariant& value, plCSharpValue& out_value)
  {
    out_value = {};
    if (!value.IsValid())
      return PL_SUCCESS;

    switch (value.GetType())
    {
      case plVariantType::Bool:
        out_value.m_Kind = plCSharpValueKind::Boolean;
        out_value.m_uiPayload0 = value.Get<bool>() ? 1 : 0;
        return PL_SUCCESS;
      case plVariantType::Int8:
        out_value.m_Kind = plCSharpValueKind::Int64;
        out_value.m_uiPayload0 = static_cast<plUInt64>(value.Get<plInt8>());
        return PL_SUCCESS;
      case plVariantType::UInt8:
        out_value.m_Kind = plCSharpValueKind::UInt64;
        out_value.m_uiPayload0 = value.Get<plUInt8>();
        return PL_SUCCESS;
      case plVariantType::Int16:
        out_value.m_Kind = plCSharpValueKind::Int64;
        out_value.m_uiPayload0 = static_cast<plUInt64>(value.Get<plInt16>());
        return PL_SUCCESS;
      case plVariantType::UInt16:
        out_value.m_Kind = plCSharpValueKind::UInt64;
        out_value.m_uiPayload0 = value.Get<plUInt16>();
        return PL_SUCCESS;
      case plVariantType::Int32:
        out_value.m_Kind = plCSharpValueKind::Int64;
        out_value.m_uiPayload0 = static_cast<plUInt64>(value.Get<plInt32>());
        return PL_SUCCESS;
      case plVariantType::UInt32:
        out_value.m_Kind = plCSharpValueKind::UInt64;
        out_value.m_uiPayload0 = value.Get<plUInt32>();
        return PL_SUCCESS;
      case plVariantType::Int64:
        out_value.m_Kind = plCSharpValueKind::Int64;
        out_value.m_uiPayload0 = static_cast<plUInt64>(value.Get<plInt64>());
        return PL_SUCCESS;
      case plVariantType::UInt64:
        out_value.m_Kind = plCSharpValueKind::UInt64;
        out_value.m_uiPayload0 = value.Get<plUInt64>();
        return PL_SUCCESS;
      case plVariantType::Float:
      case plVariantType::Double:
        out_value = MakeDoubleValue(value.ConvertTo<double>());
        return PL_SUCCESS;
      case plVariantType::String:
      {
        const plString& text = value.Get<plString>();
        out_value.m_Kind = plCSharpValueKind::Utf8String;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(text.GetData());
        out_value.m_uiPayload1 = text.GetElementCount();
        return PL_SUCCESS;
      }
      case plVariantType::StringView:
      {
        const plStringView text = value.Get<plStringView>();
        out_value.m_Kind = plCSharpValueKind::Utf8String;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(text.GetStartPointer());
        out_value.m_uiPayload1 = text.GetElementCount();
        return PL_SUCCESS;
      }
      case plVariantType::Time:
      {
        const plTime& data = value.Get<plTime>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Angle:
      {
        const plAngle& data = value.Get<plAngle>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Vector2:
      {
        const plVec2& data = value.Get<plVec2>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Vector2U:
      {
        const plVec2U32& data = value.Get<plVec2U32>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Vector3:
      {
        const plVec3& data = value.Get<plVec3>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Vector4:
      {
        const plVec4& data = value.Get<plVec4>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Quaternion:
      {
        const plQuat& data = value.Get<plQuat>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Color:
      {
        const plColor& data = value.Get<plColor>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::Transform:
      {
        const plTransform& data = value.Get<plTransform>();
        out_value.m_Kind = plCSharpValueKind::ByteSpan;
        out_value.m_uiPayload0 = reinterpret_cast<plUInt64>(&data);
        out_value.m_uiPayload1 = sizeof(data);
        return PL_SUCCESS;
      }
      case plVariantType::TypedPointer:
      {
        const plTypedPointer pointer = value.Get<plTypedPointer>();
        if (pointer.m_pObject == nullptr)
          return PL_SUCCESS;
        if (pointer.m_pType == nullptr)
          return PL_FAILURE;

        const plCSharpObjectHandle handle = RegisterBorrowedObject(pointer);
        if (handle.m_uiValue == 0)
          return PL_FAILURE;

        out_value.m_Kind = plCSharpValueKind::ObjectHandle;
        out_value.m_Flags = plCSharpEncodeObjectKind(static_cast<plCSharpNativeObjectKind>(handle.m_uiKind));
        out_value.m_uiPayload0 = handle.m_uiValue;
        out_value.m_uiPayload1 = handle.m_uiGeneration;
        return PL_SUCCESS;
      }
      default:
        return PL_FAILURE;
    }
  }

  template <typename T>
  static plVariant ReadByteSpan(const plCSharpValue& value)
  {
    if (value.m_Kind != plCSharpValueKind::ByteSpan || value.m_uiPayload0 == 0 ||
        value.m_uiPayload1 != sizeof(T))
    {
      return {};
    }

    return *reinterpret_cast<const T*>(value.m_uiPayload0);
  }

  static plVariant ManagedValueToVariant(
    const plCSharpValue& value, plStringView sManagedType)
  {
    switch (value.m_Kind)
    {
      case plCSharpValueKind::Null:
        return {};
      case plCSharpValueKind::Boolean:
        return value.m_uiPayload0 != 0;
      case plCSharpValueKind::Int64:
        return static_cast<plInt64>(value.m_uiPayload0);
      case plCSharpValueKind::UInt64:
        return value.m_uiPayload0;
      case plCSharpValueKind::Double:
      {
        double number = 0.0;
        plMemoryUtils::RawByteCopy(&number, &value.m_uiPayload0, sizeof(number));
        return number;
      }
      case plCSharpValueKind::Utf8String:
        if (value.m_uiPayload0 == 0 && value.m_uiPayload1 != 0)
          return {};
        return plString(plStringView(
          reinterpret_cast<const char*>(value.m_uiPayload0),
          static_cast<plUInt32>(value.m_uiPayload1)));
      case plCSharpValueKind::ByteSpan:
        if (sManagedType == "Plasma.Time")
          return ReadByteSpan<plTime>(value);
        if (sManagedType == "Plasma.Angle")
          return ReadByteSpan<plAngle>(value);
        if (sManagedType == "Plasma.Vec2")
          return ReadByteSpan<plVec2>(value);
        if (sManagedType == "Plasma.Vec2U32")
          return ReadByteSpan<plVec2U32>(value);
        if (sManagedType == "Plasma.Vec3")
          return ReadByteSpan<plVec3>(value);
        if (sManagedType == "Plasma.Vec4")
          return ReadByteSpan<plVec4>(value);
        if (sManagedType == "Plasma.Quat")
          return ReadByteSpan<plQuat>(value);
        if (sManagedType == "Plasma.Color")
          return ReadByteSpan<plColor>(value);
        if (sManagedType == "Plasma.Transform")
          return ReadByteSpan<plTransform>(value);
        return {};
      case plCSharpValueKind::ObjectHandle:
      {
        plCSharpObjectHandle handle;
        handle.m_uiValue = value.m_uiPayload0;
        handle.m_uiGeneration = value.m_uiPayload1;
        handle.m_uiKind = static_cast<plUInt32>(plCSharpDecodeObjectKind(value.m_Flags));

        if (handle.m_uiKind == 0 && sManagedType == "Plasma.World")
          handle.m_uiKind = static_cast<plUInt32>(plCSharpNativeObjectKind::World);
        else if (handle.m_uiKind == 0 && sManagedType == "Plasma.GameObject")
          handle.m_uiKind = static_cast<plUInt32>(plCSharpNativeObjectKind::GameObject);
        else if (handle.m_uiKind == 0 && sManagedType == "Plasma.Component")
          handle.m_uiKind = static_cast<plUInt32>(plCSharpNativeObjectKind::Component);

        void* pObject = nullptr;
        const plRTTI* pType = nullptr;
        auto& registry = plCSharpObjectRegistry::GetSingleton();
        if (handle.m_uiKind != 0)
        {
          if (registry.ResolveObject(handle, pObject, pType) !=
              plCSharpStatus::Success)
          {
            return {};
          }
        }
        else
        {
          plCSharpNativeObjectKind kind = plCSharpNativeObjectKind::Invalid;
          if (registry.ResolveObject(handle.m_uiValue, handle.m_uiGeneration,
                pObject, pType, kind) != plCSharpStatus::Success)
          {
            return {};
          }
        }

        return plTypedPointer(pObject, pType);
      }
      default:
        return {};
    }
  }
} // namespace

plCSharpGenerationContext::plCSharpGenerationContext(plCSharpGenerationLease&& lease)
  : m_Lease(std::move(lease))
{
}

plCSharpGenerationContext::~plCSharpGenerationContext()
{
  plCSharpProjectRuntime::GetSingleton().ReleaseGeneration(m_Lease);
}

plCSharpInstance::plCSharpInstance(plReflectedClass& inout_owner, plWorld* pWorld,
  const plSharedPtr<const plCSharpClassData>& pClassData)
  : plScriptInstance(inout_owner, pWorld)
  , m_pClassData(pClassData)
{
  if (pWorld == nullptr || m_pClassData == nullptr || m_pClassData->m_pGeneration == nullptr)
    return;

  auto* pComponent = plDynamicCast<plScriptComponent*>(&inout_owner);
  if (pComponent == nullptr || pComponent->GetOwner() == nullptr)
    return;

  m_sOwnerName = pComponent->GetOwner()->GetName();
  if (m_sOwnerName.IsEmpty())
    m_sOwnerName = "<unnamed>";

  auto& registry = plCSharpObjectRegistry::GetSingleton();
  m_OwnerHandle = registry.RegisterObject(
    pComponent->GetOwner(), plGetStaticRTTI<plGameObject>(),
    plCSharpNativeObjectKind::GameObject);
  m_WorldHandle = registry.RegisterObject(
    pWorld, plGetStaticRTTI<plWorld>(), plCSharpNativeObjectKind::World);
  m_ComponentHandle = registry.RegisterObject(
    pComponent, pComponent->GetDynamicRTTI(), plCSharpNativeObjectKind::Component);

  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr)
    return;

  plCSharpInstanceCreateDesc desc;
  desc.m_uiGeneration = m_pClassData->m_pGeneration->GetGeneration();
  desc.m_uiTypeId = m_pClassData->m_uiTypeId;
  desc.m_Owner = m_OwnerHandle;
  desc.m_World = m_WorldHandle;
  desc.m_OwnerComponent = m_ComponentHandle;

  const plCSharpStatus status = pApi->m_CreateInstance(&desc, &m_uiInstance);
  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("create C# script instance", status);
    m_uiInstance = 0;
    return;
  }

  plLog::Info("C# script instance '{}' created on game object '{}'.",
    m_pClassData->m_sManagedName, m_sOwnerName);
}

plCSharpInstance::~plCSharpInstance()
{
  for (CallFrame* pFrame = m_pCallFrame; pFrame != nullptr; pFrame = pFrame->m_pOuter)
    pFrame->m_bDestroyed = true;

  plCSharpExecutionScope::ForgetBorrowedHandles(&m_BorrowedHandles);

  if (m_uiInstance != 0)
  {
    if (const plCSharpManagedApiV1* pApi =
          plCSharpProjectRuntime::GetSingleton().GetManagedApi())
    {
      const plCSharpStatus status = pApi->m_DestroyInstance(m_uiInstance);
      if (status != plCSharpStatus::Success)
      {
        if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
          pHost->LogManagedError("destroy C# script instance", status);
      }
    }
  }

  auto& registry = plCSharpObjectRegistry::GetSingleton();
  for (const plCSharpObjectHandle& handle : m_BorrowedHandles)
    registry.UnregisterObject(handle);
  registry.UnregisterObject(m_ComponentHandle);
  registry.UnregisterObject(m_WorldHandle);
  registry.UnregisterObject(m_OwnerHandle);
}

void plCSharpInstance::EnterCall(CallFrame& frame)
{
  frame.m_pOuter = m_pCallFrame;
  m_pCallFrame = &frame;
}

void plCSharpInstance::LeaveCall(CallFrame& frame)
{
  m_pCallFrame = frame.m_pOuter;
}

plResult plCSharpInstance::InvokeLifecycle(plUInt64 uiMethodId, plTime deltaTime)
{
  plCSharpProjectRuntime& runtime = plCSharpProjectRuntime::GetSingleton();
  if ((uiMethodId == plComponent_ScriptBaseClassFunctions::Update ||
        uiMethodId == plComponent_ScriptBaseClassFunctions::OnSimulationStarted) &&
      runtime.HasPendingCodeInitializing())
  {
    runtime.FlushPendingCodeInitializing();
  }

  const plCSharpManagedApiV1* pApi = runtime.GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return PL_FAILURE;

  plCSharpValue argument;
  const plCSharpValue* pArguments = nullptr;
  plUInt32 uiArgumentCount = 0;
  if (uiMethodId == plComponent_ScriptBaseClassFunctions::Update)
  {
    argument = MakeDoubleValue(deltaTime.GetSeconds());
    pArguments = &argument;
    uiArgumentCount = 1;
  }

  plCSharpValue result;
  CallFrame frame;
  plCSharpStatus status = plCSharpStatus::Success;
  {
    plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
    EnterCall(frame);
    status = pApi->m_InvokeMethod(m_uiInstance, uiMethodId, pArguments, uiArgumentCount, &result);
  }

  // Lifecycle methods return nothing; only call back into managed code when there is something to free.
  if ((static_cast<plUInt32>(result.m_Flags) & static_cast<plUInt32>(plCSharpValueFlags::ManagedOwned)) != 0)
    pApi->m_ReleaseValue(&result);

  // The script deleted its own component: this instance no longer exists.
  if (frame.m_bDestroyed)
    return PL_SUCCESS;

  LeaveCall(frame);

  // Lifecycle overrides are optional. Full-reload preparation must also work for scripts
  // that have no Initialize override, matching normal ScriptRTTI dispatch.
  if (status == plCSharpStatus::MemberNotFound && uiMethodId < plComponent_ScriptBaseClassFunctions::Count)
    return PL_SUCCESS;

  if (status != plCSharpStatus::Success)
  {
    const plUInt8 uiFailureBit = uiMethodId < plComponent_ScriptBaseClassFunctions::Count
                                   ? static_cast<plUInt8>(PL_BIT(uiMethodId))
                                   : 0;
    if (uiFailureBit == 0 || (m_uiLoggedLifecycleFailures & uiFailureBit) == 0)
    {
      m_uiLoggedLifecycleFailures |= uiFailureBit;
      if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      {
        plStringBuilder operation;
        operation.SetFormat("script '{}', {} on game object '{}'",
          m_pClassData->m_sManagedName, GetLifecycleName(uiMethodId), m_sOwnerName);
        pHost->LogManagedError(operation, status);
      }
    }
    return PL_FAILURE;
  }

  if (uiMethodId < plComponent_ScriptBaseClassFunctions::Count)
    m_uiLoggedLifecycleFailures &= ~static_cast<plUInt8>(PL_BIT(uiMethodId));

  if (uiMethodId == plComponent_ScriptBaseClassFunctions::OnSimulationStarted &&
      !m_bSimulationStartLogged)
  {
    m_bSimulationStartLogged = true;
    plLog::Success("C# script '{}' started simulation on game object '{}'.",
      m_pClassData->m_sManagedName, m_sOwnerName);
  }

  return PL_SUCCESS;
}

plResult plCSharpInstance::InvokeFunction(plUInt64 uiFunctionId, plStringView sFunctionName,
  plArrayPtr<const plVariant> arguments, plStringView sReturnManagedType, plVariant& out_returnValue)
{
  out_returnValue = plVariant();
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return PL_FAILURE;

  CallFrame frame;
  plCSharpStatus status = plCSharpStatus::Success;
  {
    plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);

    // Managed values point into these variants, so they stay alive until the call returns.
    plHybridArray<plVariant, 8> resolved;
    plHybridArray<plCSharpValue, 8> managedArguments;
    resolved.SetCount(arguments.GetCount());
    managedArguments.SetCount(arguments.GetCount());
    for (plUInt32 i = 0; i < arguments.GetCount(); ++i)
    {
      resolved[i] = ResolveObjectHandle(GetWorld(), arguments[i]);
      if (VariantToManagedValue(resolved[i], managedArguments[i]).Failed())
      {
        plLog::Error("C# script function '{}' argument {} has unsupported native value type '{}'.",
          sFunctionName, i, arguments[i].GetType());
        return PL_FAILURE;
      }
    }

    plCSharpValue result;
    EnterCall(frame);
    status = pApi->m_InvokeMethod(m_uiInstance, uiFunctionId, managedArguments.GetData(), managedArguments.GetCount(), &result);

    // Returned objects are borrowed handles of this scope, so they are resolved before it closes.
    if (status == plCSharpStatus::Success && !sReturnManagedType.IsEmpty() && sReturnManagedType != "System.Void")
      out_returnValue = ManagedValueToVariant(result, sReturnManagedType);
    if ((static_cast<plUInt32>(result.m_Flags) & static_cast<plUInt32>(plCSharpValueFlags::ManagedOwned)) != 0)
      pApi->m_ReleaseValue(&result);
  }

  // The script deleted its own component: this instance no longer exists.
  if (frame.m_bDestroyed)
    return status == plCSharpStatus::Success ? PL_SUCCESS : PL_FAILURE;

  LeaveCall(frame);

  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
    {
      plStringBuilder operation;
      operation.SetFormat("script '{}', function '{}' on game object '{}'",
        m_pClassData->m_sManagedName, sFunctionName, m_sOwnerName);
      pHost->LogManagedError(operation, status);
    }
    return PL_FAILURE;
  }

  return PL_SUCCESS;
}

plCSharpObjectHandle plCSharpInstance::BorrowObject(const plVariant& objectHandle)
{
  const plVariant object = ResolveObjectHandle(GetWorld(), objectHandle);
  if (!object.IsA<plTypedPointer>())
    return {};

  plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
  return RegisterBorrowedObject(object.Get<plTypedPointer>());
}

plResult plCSharpInstance::DispatchMessage(
  plUInt64 uiMessageHandlerId, plStringView sPayloadJson)
{
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return PL_FAILURE;

  plCSharpValue payload;
  payload.m_Kind = plCSharpValueKind::Utf8String;
  payload.m_uiPayload0 = reinterpret_cast<plUInt64>(sPayloadJson.GetStartPointer());
  payload.m_uiPayload1 = sPayloadJson.GetElementCount();

  CallFrame frame;
  plCSharpStatus status = plCSharpStatus::Success;
  {
    plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
    EnterCall(frame);
    status = pApi->m_DispatchMessage(m_uiInstance, uiMessageHandlerId, &payload);
  }

  if (frame.m_bDestroyed)
    return PL_SUCCESS;

  LeaveCall(frame);

  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("dispatch native message to C#", status);
    return PL_FAILURE;
  }

  return PL_SUCCESS;
}

plResult plCSharpInstance::DispatchManagedMessage(
  plUInt64 uiMessageId, plUInt64 uiPayloadToken)
{
  const plCSharpManagedApiV1* pApi =
    plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return PL_FAILURE;

  plCSharpValue payload;
  payload.m_Kind = plCSharpValueKind::UInt64;
  payload.m_uiPayload0 = uiPayloadToken;

  CallFrame frame;
  plCSharpStatus status = plCSharpStatus::Success;
  {
    plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
    EnterCall(frame);
    status = pApi->m_DispatchMessage(m_uiInstance, uiMessageId, &payload);
  }

  if (frame.m_bDestroyed)
    return PL_SUCCESS;

  LeaveCall(frame);

  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("dispatch custom C# message", status);
    return PL_FAILURE;
  }

  return PL_SUCCESS;
}

const plCSharpFieldInfo* plCSharpInstance::FindField(const plHashedString& sName) const
{
  if (m_pClassData == nullptr)
    return nullptr;

  for (const plCSharpFieldInfo& field : m_pClassData->m_Fields)
  {
    if (field.m_sName == sName)
      return &field;
  }

  for (const plCSharpFieldInfo& field : m_pClassData->m_Fields)
  {
    if (field.m_FormerNames.Contains(sName))
      return &field;
  }

  return nullptr;
}

plResult plCSharpInstance::SetField(
  const plCSharpFieldInfo& field, const plVariant& value)
{
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return PL_FAILURE;

  // Object fields arrive as the handle the script component resolved, or as the editor's
  // unresolved reference string when nothing is picked.
  plVariant resolved = value;
  if (value.IsA<plGameObjectHandle>())
  {
    plGameObject* pObject = nullptr;
    if (GetWorld() != nullptr && GetWorld()->TryGetObject(value.Get<plGameObjectHandle>(), pObject))
    {
      resolved = plTypedPointer(pObject, plGetStaticRTTI<plGameObject>());

      // A typed component field receives the picked object's component of that type, or nothing.
      if (field.m_pComponentType != nullptr)
      {
        plComponent* pComponent = nullptr;
        resolved = pObject->TryGetComponentOfBaseType(field.m_pComponentType, pComponent)
                     ? plVariant(plTypedPointer(pComponent, pComponent->GetDynamicRTTI()))
                     : plVariant();
      }
    }
    else
    {
      resolved = plVariant();
    }
  }
  else if ((field.m_sManagedType == "Plasma.GameObject" || field.m_pComponentType != nullptr) && value.IsA<plString>())
  {
    resolved = plVariant();
  }

  plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
  plCSharpValue managedValue;
  if (VariantToManagedValue(resolved, managedValue).Failed())
  {
    plLog::Error("C# exposed field '{}' does not support native value type '{}'.",
      field.m_sName, value.GetType());
    return PL_FAILURE;
  }

  const plCSharpStatus status =
    pApi->m_SetField(m_uiInstance, field.m_uiId, &managedValue);
  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("set C# exposed field", status);
    return PL_FAILURE;
  }

  return PL_SUCCESS;
}

plVariant plCSharpInstance::GetField(const plCSharpFieldInfo& field) const
{
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  if (pApi == nullptr || m_uiInstance == 0)
    return {};

  plCSharpValue managedValue;
  plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
  const plCSharpStatus status =
    pApi->m_GetField(m_uiInstance, field.m_uiId, &managedValue);
  if (status != plCSharpStatus::Success)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("get C# exposed field", status);
    return {};
  }

  plVariant result = ManagedValueToVariant(managedValue, field.m_sManagedType);
  pApi->m_ReleaseValue(&managedValue);
  return result;
}

void plCSharpInstance::SetInstanceVariable(
  const plHashedString& sName, const plVariant& value)
{
  if (const plCSharpFieldInfo* pField = FindField(sName))
    SetField(*pField, value).IgnoreResult();
}

plResult plCSharpInstance::PrepareForReload(
  const plArrayMap<plHashedString, plVariant>& parameters,
  const plArrayMap<plHashedString, plVariant>& reloadState)
{
  auto applyValues = [this](const plArrayMap<plHashedString, plVariant>& values) -> plResult
  {
    for (const auto& entry : values)
    {
      const plCSharpFieldInfo* pField = FindField(entry.key);
      if (pField != nullptr && entry.key != pField->m_sName && values.Find(pField->m_sName) != plInvalidIndex)
        continue; // An explicit current-name value wins over an older serialized alias.
      if (pField != nullptr && SetField(*pField, entry.value).Failed())
        return PL_FAILURE;
    }
    return PL_SUCCESS;
  };

  PL_SUCCEED_OR_RETURN(applyValues(parameters));
  PL_SUCCEED_OR_RETURN(applyValues(reloadState));
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  for (const auto& entry : reloadState)
  {
    if (entry.key.GetView() == "__PlasmaReloadCaptureFailed")
      return PL_FAILURE;
    if (entry.key.GetView() != "__PlasmaReloadStateJson")
      continue;
    void* pExtension = nullptr;
    const char* szName = "Plasma.ReloadState";
    plCSharpUtf8Span extensionName{szName, static_cast<plUInt32>(strlen(szName))};
    if (pApi == nullptr || pApi->m_QueryExtension(extensionName, 1, &pExtension) != plCSharpStatus::Success || pExtension == nullptr)
      return PL_FAILURE;
    const auto* pState = static_cast<const plCSharpManagedReloadStateApiV1*>(pExtension);
    const plString& json = entry.value.Get<plString>();
    plCSharpUtf8Span state{json.GetData(), json.GetElementCount()};
    plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
    const plCSharpStatus status = pState->m_Restore(m_uiInstance, state);
    if (status != plCSharpStatus::Success)
    {
      if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
        pHost->LogManagedError("restore private reload state", status);
      return PL_FAILURE;
    }
  }
  return InvokeLifecycle(plComponent_ScriptBaseClassFunctions::Initialize);
}

void plCSharpInstance::SetInstanceVariables(const plArrayMap<plHashedString, plVariant>& parameters)
{
  for (const auto& entry : parameters)
  {
    const plCSharpFieldInfo* pField = FindField(entry.key);
    if (pField == nullptr || (entry.key != pField->m_sName && parameters.Find(pField->m_sName) != plInvalidIndex))
      continue;
    SetField(*pField, entry.value).IgnoreResult();
  }
}

void plCSharpInstance::CancelReloadPreparation()
{
  // Initialize may have completed part of the script's setup before managed
  // code reported an exception. Give the candidate its matching lifecycle
  // cleanup while the component still redirects self-access to this instance.
  InvokeLifecycle(plComponent_ScriptBaseClassFunctions::Deinitialize).IgnoreResult();
}

plVariant plCSharpInstance::GetInstanceVariable(const plHashedString& sName)
{
  if (const plCSharpFieldInfo* pField = FindField(sName))
    return GetField(*pField);

  return {};
}

void plCSharpInstance::GetInstanceVariables(
  plArrayMap<plHashedString, plVariant>& out_parameters) const
{
  out_parameters.Clear();
  if (m_pClassData == nullptr)
    return;

  for (const plCSharpFieldInfo& field : m_pClassData->m_Fields)
  {
    const plVariant value = GetField(field);
    if (value.IsValid())
      out_parameters.Insert(field.m_sName, value);
  }
  const plCSharpManagedApiV1* pApi = plCSharpProjectRuntime::GetSingleton().GetManagedApi();
  void* pExtension = nullptr;
  const char* szName = "Plasma.ReloadState";
  plCSharpUtf8Span extensionName{szName, static_cast<plUInt32>(strlen(szName))};
  if (pApi == nullptr || pApi->m_QueryExtension(extensionName, 1, &pExtension) != plCSharpStatus::Success || pExtension == nullptr)
    return;
  const auto* pState = static_cast<const plCSharpManagedReloadStateApiV1*>(pExtension);
  plCSharpBuffer buffer;
  plCSharpExecutionScope scope(GetWorld(), &m_BorrowedHandles);
  const plCSharpStatus status = pState->m_Capture(m_uiInstance, &buffer);
  if (status == plCSharpStatus::Success)
  {
    plHashedString key;
    key.Assign("__PlasmaReloadStateJson");
    out_parameters.Insert(key, plString(plStringView(static_cast<const char*>(buffer.m_pData), buffer.m_uiSize)));
    pApi->m_FreeBuffer(&buffer);
  }
  else if (status != plCSharpStatus::Unsupported)
  {
    if (plCSharpHost* pHost = plCSharpHost::GetSingleton())
      pHost->LogManagedError("capture private reload state", status);
    plHashedString key;
    key.Assign("__PlasmaReloadCaptureFailed");
    out_parameters.Insert(key, true);
  }
}
