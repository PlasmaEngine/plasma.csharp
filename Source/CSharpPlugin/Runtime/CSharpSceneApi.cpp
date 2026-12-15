#include <CSharpPlugin/CSharpPluginPCH.h>

#include <CSharpPlugin/Runtime/CSharpBindingRuntime.h>
#include <CSharpPlugin/Runtime/CSharpObjectRegistry.h>
#include <CSharpPlugin/Runtime/CSharpSceneApi.h>

#include <Core/Graphics/Camera.h>
#include <Core/Interfaces/PhysicsWorldModule.h>
#include <Core/Messages/DeleteObjectMessage.h>
#include <Core/Prefabs/PrefabResource.h>
#include <Core/ResourceManager/ResourceManager.h>
#include <Core/World/SpatialData.h>
#include <Core/World/SpatialSystem.h>
#include <Core/World/World.h>
#include <Foundation/Containers/Deque.h>
#include <Foundation/Profiling/Profiling.h>
#include <Foundation/Types/TagRegistry.h>
#include <RendererCore/Meshes/MeshComponentBase.h>
#include <RendererCore/Pipeline/View.h>
#include <RendererCore/RenderWorld/RenderWorld.h>

// The managed side reads these structs directly, so their sizes are part of the ABI.
static_assert(sizeof(plCSharpSceneObjectDesc) == 120);
static_assert(sizeof(plCSharpScenePhysicsQuery) == 176);
static_assert(sizeof(plCSharpSceneHit) == 80);
static_assert(sizeof(plCSharpSceneCameraInfo) == 80);

namespace
{
  constexpr plUInt32 SearchSelf = 0;
  constexpr plUInt32 SearchChildren = 1;
  constexpr plUInt32 SearchParents = 2;

  constexpr plUInt32 ComponentFlagExactType = PL_BIT(0);
  constexpr plUInt32 ComponentFlagIncludeInactive = PL_BIT(1);

  constexpr plUInt32 RoutingDirect = 0;
  constexpr plUInt32 RoutingRecursive = 1;
  constexpr plUInt32 RoutingEvent = 2;

  constexpr plUInt32 MaxProfileDepth = 32;

  /// Size of plCollisionFilterConfig's group tables.
  constexpr plUInt32 MaxCollisionLayers = 32;

#define PL_CSHARP_SUCCEED_OR_RETURN(expression)                  \
  do                                                              \
  {                                                               \
    const plCSharpStatus succeedOrReturnStatus = (expression);   \
    if (succeedOrReturnStatus != plCSharpStatus::Success)         \
      return succeedOrReturnStatus;                               \
  } while (false)

  PL_ALWAYS_INLINE plStringView ToStringView(plCSharpUtf8Span span)
  {
    if (span.m_pData == nullptr || span.m_uiLength == 0)
      return plStringView();

    return plStringView(span.m_pData, span.m_uiLength);
  }

  PL_ALWAYS_INLINE plVec3 ToVec3(const float* pValue)
  {
    return plVec3(pValue[0], pValue[1], pValue[2]);
  }

  PL_ALWAYS_INLINE void FromVec3(const plVec3& value, float* out_pValue)
  {
    out_pValue[0] = value.x;
    out_pValue[1] = value.y;
    out_pValue[2] = value.z;
  }

  /// A unit rotation from script input. default(Quat) is all zeros and a script can pass NaN; both mean
  /// "no rotation" rather than reaching the engine, whose normalize divides by the length.
  plQuat ToQuat(const float* pValue)
  {
    plQuat q(pValue[0], pValue[1], pValue[2], pValue[3]);
    if (q.IsValid(0.001f))
      return q;

    const float fLengthSquared = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
    if (!plMath::IsFinite(fLengthSquared) || fLengthSquared < 1e-12f)
      return plQuat::MakeIdentity();

    q.Normalize();
    return q;
  }

  PL_ALWAYS_INLINE bool IsEmpty(const plCSharpObjectHandle& handle)
  {
    return handle.m_uiValue == 0 && handle.m_uiGeneration == 0;
  }

  plWorld* GetWorld()
  {
    return plCSharpExecutionScope::GetCurrentWorld();
  }

  plCSharpStatus ResolveGameObject(plCSharpObjectHandle handle, plGameObject*& out_pObject)
  {
    void* pObject = nullptr;
    const plRTTI* pType = nullptr;
    const plCSharpStatus status = plCSharpBindingRuntime::ResolveInScope(handle, pObject, pType);
    if (status != plCSharpStatus::Success)
      return status;

    if (pType == nullptr || !pType->IsDerivedFrom<plGameObject>())
      return plCSharpStatus::InvalidArgument;

    out_pObject = static_cast<plGameObject*>(pObject);
    return plCSharpStatus::Success;
  }

  plCSharpStatus ResolveComponent(plCSharpObjectHandle handle, plComponent*& out_pComponent)
  {
    void* pObject = nullptr;
    const plRTTI* pType = nullptr;
    const plCSharpStatus status = plCSharpBindingRuntime::ResolveInScope(handle, pObject, pType);
    if (status != plCSharpStatus::Success)
      return status;

    if (pType == nullptr || !pType->IsDerivedFrom<plComponent>())
      return plCSharpStatus::InvalidArgument;

    out_pComponent = static_cast<plComponent*>(pObject);
    return plCSharpStatus::Success;
  }

  /// Fills a caller-owned handle buffer. Every item is counted, but only the ones that fit are exported,
  /// so the caller can size its buffer from the total and ask again.
  struct HandleWriter
  {
    plCSharpObjectHandle* m_pOut = nullptr;
    plUInt32 m_uiCapacity = 0;
    plUInt32 m_uiTotal = 0;
    plCSharpStatus m_Status = plCSharpStatus::Success;

    void Add(void* pObject, const plRTTI* pType)
    {
      // After one export fails (usually the script instance's handle limit) the rest would fail too, each
      // retrying the same work; the count still goes on so the caller learns how many there were.
      if (m_uiTotal < m_uiCapacity && m_pOut != nullptr && m_Status == plCSharpStatus::Success)
      {
        if (plCSharpBindingRuntime::ExportObject(pObject, pType, m_pOut[m_uiTotal]).Failed())
        {
          m_Status = plCSharpStatus::InvalidValue;
          plLog::Error("A C# scene query found more objects than the script can hold handles to; narrow the query.");
        }
      }

      ++m_uiTotal;
    }

    void Add(plGameObject* pObject) { Add(pObject, plGetStaticRTTI<plGameObject>()); }
    void Add(plComponent* pComponent) { Add(pComponent, pComponent->GetDynamicRTTI()); }

    plCSharpStatus Finish(plUInt32* out_pTotal) const
    {
      if (out_pTotal != nullptr)
        *out_pTotal = m_uiTotal;

      return m_Status;
    }
  };

  bool MatchesComponent(const plComponent* pComponent, const plRTTI* pType, plUInt32 uiFlags)
  {
    if ((uiFlags & ComponentFlagIncludeInactive) == 0 && !pComponent->IsActive())
      return false;

    if (pType == nullptr)
      return true;

    if ((uiFlags & ComponentFlagExactType) != 0)
      return pComponent->GetDynamicRTTI() == pType;

    return pComponent->GetDynamicRTTI()->IsDerivedFrom(pType);
  }

  void CollectComponents(plGameObject* pObject, const plRTTI* pType, plUInt32 uiFlags, HandleWriter& inout_writer)
  {
    for (plComponent* pComponent : pObject->GetComponents())
    {
      if (MatchesComponent(pComponent, pType, uiFlags))
        inout_writer.Add(pComponent);
    }
  }

  /// Depth-first, so the first match is the one closest to the start of the hierarchy.
  void CollectComponentsInChildren(plGameObject* pObject, const plRTTI* pType, plUInt32 uiFlags, HandleWriter& inout_writer)
  {
    CollectComponents(pObject, pType, uiFlags, inout_writer);

    for (auto it = pObject->GetChildren(); it.IsValid(); ++it)
      CollectComponentsInChildren(it, pType, uiFlags, inout_writer);
  }

  plCSharpStatus ResolveTypeId(plUInt64 uiTypeId, const plRTTI*& out_pType)
  {
    out_pType = nullptr;
    if (uiTypeId == 0)
      return plCSharpStatus::Success;

    out_pType = plRTTI::FindTypeByNameHash(uiTypeId);
    if (out_pType == nullptr || !out_pType->IsDerivedFrom<plComponent>())
      return plCSharpStatus::TypeNotFound;

    return plCSharpStatus::Success;
  }

  const plRTTI* FindResourceType(plCSharpUtf8Span typeName)
  {
    const plStringBuilder name(ToStringView(typeName));
    const plRTTI* pType = plRTTI::FindTypeByName(name);
    if (pType == nullptr || !pType->IsDerivedFrom<plResource>())
      return nullptr;

    return pType;
  }

  plUInt32 ToState(plResourceState state)
  {
    return static_cast<plUInt32>(state);
  }

  // ---------------------------------------------------------------- state kept by the table

  struct ProfileNames
  {
    plMutex m_Mutex;
    plDeque<plString> m_Names;
    plHashTable<plString, plUInt64> m_Lookup;
  };

  ProfileNames& GetProfileNames()
  {
    // Never destroyed: a profiling scope may still hold a view of a name while the process exits.
    static ProfileNames* s_pNames = new ProfileNames();
    return *s_pNames;
  }

  struct PreloadedAssets
  {
    plMutex m_Mutex;
    plHashTable<plString, plTypelessResourceHandle> m_Handles;
  };

  PreloadedAssets& GetPreloadedAssets()
  {
    static PreloadedAssets s_Assets;
    return s_Assets;
  }

  struct ProfileStack
  {
    alignas(plProfilingScope) plUInt8 m_Storage[MaxProfileDepth][sizeof(plProfilingScope)];
    plUInt32 m_uiDepth = 0;

    plProfilingScope* At(plUInt32 uiIndex) { return reinterpret_cast<plProfilingScope*>(m_Storage[uiIndex]); }
  };

  thread_local ProfileStack t_ProfileStack;

  /// The roots of the last prefab this thread spawned, for TakeInstantiatedRoots.
  thread_local plHybridArray<plGameObjectHandle, 16, plStaticsAllocatorWrapper> t_LastPrefabRoots;

  // ---------------------------------------------------------------- hierarchy

  plCSharpStatus PL_CSHARP_CALL GetChildren(plCSharpObjectHandle object, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plGameObject* pObject = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(object, pObject));

    HandleWriter writer{pOut, uiCapacity};
    for (auto it = pObject->GetChildren(); it.IsValid(); ++it)
      writer.Add(it);

    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL GetRoot(plCSharpObjectHandle object, plCSharpObjectHandle* out_pRoot)
  {
    if (out_pRoot == nullptr)
      return plCSharpStatus::InvalidArgument;

    plGameObject* pObject = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(object, pObject));

    while (pObject->GetParent() != nullptr)
      pObject = pObject->GetParent();

    return plCSharpBindingRuntime::ExportObject(pObject, plGetStaticRTTI<plGameObject>(), *out_pRoot).Succeeded() ? plCSharpStatus::Success : plCSharpStatus::InvalidValue;
  }

  plCSharpStatus PL_CSHARP_CALL IsDescendantOf(plCSharpObjectHandle object, plCSharpObjectHandle ancestor, plUInt32* out_pResult)
  {
    if (out_pResult == nullptr)
      return plCSharpStatus::InvalidArgument;

    plGameObject* pObject = nullptr;
    plGameObject* pAncestor = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(object, pObject));
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(ancestor, pAncestor));

    *out_pResult = 0;
    for (plGameObject* pParent = pObject->GetParent(); pParent != nullptr; pParent = pParent->GetParent())
    {
      if (pParent == pAncestor)
      {
        *out_pResult = 1;
        break;
      }
    }

    return plCSharpStatus::Success;
  }

  // ---------------------------------------------------------------- components

  plCSharpStatus PL_CSHARP_CALL ResolveType(plCSharpUtf8Span typeName, plUInt64* out_pTypeId)
  {
    if (out_pTypeId == nullptr)
      return plCSharpStatus::InvalidArgument;

    const plStringBuilder name(ToStringView(typeName));
    const plRTTI* pType = plRTTI::FindTypeByName(name);
    if (pType == nullptr || !pType->IsDerivedFrom<plComponent>())
      return plCSharpStatus::TypeNotFound;

    *out_pTypeId = pType->GetTypeNameHash();
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL GetComponents(plCSharpObjectHandle object, plUInt64 uiTypeId, plUInt32 uiSearch, plUInt32 uiFlags,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plGameObject* pObject = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(object, pObject));

    const plRTTI* pType = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveTypeId(uiTypeId, pType));

    HandleWriter writer{pOut, uiCapacity};
    switch (uiSearch)
    {
      case SearchSelf:
        CollectComponents(pObject, pType, uiFlags, writer);
        break;

      case SearchChildren:
        CollectComponentsInChildren(pObject, pType, uiFlags, writer);
        break;

      case SearchParents:
        for (plGameObject* pCurrent = pObject; pCurrent != nullptr; pCurrent = pCurrent->GetParent())
          CollectComponents(pCurrent, pType, uiFlags, writer);
        break;

      default:
        return plCSharpStatus::InvalidArgument;
    }

    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL GetWorldComponents(plUInt64 uiTypeId, plUInt32 uiFlags,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plRTTI* pType = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveTypeId(uiTypeId, pType));

    HandleWriter writer{pOut, uiCapacity};
    for (auto it = pWorld->GetObjects(); it.IsValid(); ++it)
      CollectComponents(&(*it), pType, uiFlags, writer);

    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL GetComponentActiveFlag(plCSharpObjectHandle component, plUInt32* out_pActive)
  {
    if (out_pActive == nullptr)
      return plCSharpStatus::InvalidArgument;

    plComponent* pComponent = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveComponent(component, pComponent));

    *out_pActive = pComponent->GetActiveFlag() ? 1u : 0u;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL SetComponentActiveFlag(plCSharpObjectHandle component, plUInt32 uiActive)
  {
    plComponent* pComponent = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveComponent(component, pComponent));

    pComponent->SetActiveFlag(uiActive != 0);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL DeleteComponent(plCSharpObjectHandle component)
  {
    plComponent* pComponent = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveComponent(component, pComponent));

    pComponent->GetOwningManager()->DeleteComponent(pComponent->GetHandle());
    return plCSharpStatus::Success;
  }

  // ---------------------------------------------------------------- objects

  plCSharpStatus PL_CSHARP_CALL CreateObject(const plCSharpSceneObjectDesc* pDesc, plCSharpObjectHandle* out_pObject)
  {
    if (pDesc == nullptr || out_pObject == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    plGameObjectDesc desc;
    desc.m_bActiveFlag = pDesc->m_bActive != 0;
    desc.m_bDynamic = pDesc->m_bDynamic != 0;
    desc.m_LocalPosition = ToVec3(pDesc->m_LocalPosition);
    desc.m_LocalRotation = ToQuat(pDesc->m_LocalRotation);
    desc.m_LocalScaling = ToVec3(pDesc->m_LocalScale);

    const plStringView sName = ToStringView(pDesc->m_Name);
    if (!sName.IsEmpty())
      desc.m_sName.Assign(sName);

    if (!IsEmpty(pDesc->m_Parent))
    {
      plGameObject* pParent = nullptr;
      PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(pDesc->m_Parent, pParent));
      desc.m_hParent = pParent->GetHandle();
    }

    const plStringView sTags = ToStringView(pDesc->m_Tags);
    if (!sTags.IsEmpty())
    {
      plHybridArray<plStringView, 8> tags;
      sTags.Split(false, tags, ";");
      for (plStringView sTag : tags)
      {
        sTag.Trim(" \t");
        if (!sTag.IsEmpty())
          desc.m_Tags.Set(plTagRegistry::GetGlobalRegistry().RegisterTag(sTag));
      }
    }

    plGameObject* pObject = nullptr;
    pWorld->CreateObject(desc, pObject);
    if (pObject == nullptr)
      return plCSharpStatus::InvalidValue;

    const plStringView sGlobalKey = ToStringView(pDesc->m_GlobalKey);
    if (!sGlobalKey.IsEmpty())
      pObject->SetGlobalKey(sGlobalKey);

    return plCSharpBindingRuntime::ExportObject(pObject, plGetStaticRTTI<plGameObject>(), *out_pObject).Succeeded() ? plCSharpStatus::Success : plCSharpStatus::InvalidValue;
  }

  plCSharpStatus PL_CSHARP_CALL DeleteObject(plCSharpObjectHandle object, plUInt32 uiDeleteEmptyParents, double fDelaySeconds)
  {
    plGameObject* pObject = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(object, pObject));

    if (fDelaySeconds <= 0.0)
    {
      // Delayed to the end of the frame, so a script can destroy the object it runs on.
      pObject->GetWorld()->DeleteObjectDelayed(pObject->GetHandle(), uiDeleteEmptyParents != 0);
      return plCSharpStatus::Success;
    }

    plMsgDeleteGameObject msg;
    msg.m_bDeleteEmptyParents = uiDeleteEmptyParents != 0;
    pObject->PostMessage(msg, plTime::MakeFromSeconds(fDelaySeconds), plObjectMsgQueueType::NextFrame);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL FindObjectsByName(plCSharpUtf8Span name, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plStringView sName = ToStringView(name);
    HandleWriter writer{pOut, uiCapacity};
    if (!sName.IsEmpty())
    {
      for (auto it = pWorld->GetObjects(); it.IsValid(); ++it)
      {
        if (it->GetName() == sName)
          writer.Add(&(*it));
      }
    }

    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL FindObjectsWithTag(plCSharpUtf8Span tag, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    HandleWriter writer{pOut, uiCapacity};

    // A tag nobody registered cannot be on any object.
    const plTag* pTag = plTagRegistry::GetGlobalRegistry().GetTagByName(plTempHashedString(ToStringView(tag)));
    if (pTag != nullptr)
    {
      for (auto it = pWorld->GetObjects(); it.IsValid(); ++it)
      {
        if (it->GetTags().IsSet(*pTag))
          writer.Add(&(*it));
      }
    }

    return writer.Finish(out_pTotal);
  }

  // ---------------------------------------------------------------- spatial

  plCSharpStatus PL_CSHARP_CALL ResolveSpatialCategory(plCSharpUtf8Span name, plUInt32* out_pBitmask)
  {
    if (out_pBitmask == nullptr)
      return plCSharpStatus::InvalidArgument;

    *out_pBitmask = plSpatialData::FindCategory(ToStringView(name)).GetBitmask();
    return *out_pBitmask != 0 ? plCSharpStatus::Success : plCSharpStatus::TypeNotFound;
  }

  plCSharpStatus PL_CSHARP_CALL QuerySpatial(plCSharpSceneShape shape, const float* pCenter, const float* pExtents, plUInt32 uiCategoryBitmask,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    if (pCenter == nullptr || pExtents == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    plSpatialSystem* pSpatial = pWorld->GetSpatialSystem();
    if (pSpatial == nullptr)
      return plCSharpStatus::Unsupported;

    plSpatialSystem::QueryParams params;
    params.m_uiCategoryBitmask = uiCategoryBitmask;

    plHybridArray<plGameObject*, 64> objects;
    switch (shape)
    {
      case plCSharpSceneShape::Sphere:
        pSpatial->FindObjectsInSphere(plBoundingSphere::MakeFromCenterAndRadius(ToVec3(pCenter), pExtents[0]), params, objects);
        break;

      case plCSharpSceneShape::Box:
        pSpatial->FindObjectsInBox(plBoundingBox::MakeFromCenterAndHalfExtents(ToVec3(pCenter), ToVec3(pExtents)), params, objects);
        break;

      default:
        return plCSharpStatus::InvalidArgument;
    }

    HandleWriter writer{pOut, uiCapacity};
    for (plGameObject* pObject : objects)
      writer.Add(pObject);

    return writer.Finish(out_pTotal);
  }

  // ---------------------------------------------------------------- physics

  const plPhysicsWorldModuleInterface* GetPhysics(plWorld* pWorld)
  {
    return pWorld != nullptr ? pWorld->GetModuleReadOnly<plPhysicsWorldModuleInterface>() : nullptr;
  }

  plCSharpStatus PL_CSHARP_CALL GetCollisionLayer(plCSharpUtf8Span name, plUInt32* out_pLayer)
  {
    if (out_pLayer == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plPhysicsWorldModuleInterface* pPhysics = GetPhysics(pWorld);
    if (pPhysics == nullptr)
      return plCSharpStatus::Unsupported;

    const plUInt32 uiLayer = pPhysics->GetCollisionLayerByName(ToStringView(name));
    if (uiLayer == plInvalidIndex)
      return plCSharpStatus::TypeNotFound;

    *out_pLayer = uiLayer;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL GetGravity(float* out_pGravity)
  {
    if (out_pGravity == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plPhysicsWorldModuleInterface* pPhysics = GetPhysics(pWorld);
    if (pPhysics == nullptr)
      return plCSharpStatus::Unsupported;

    FromVec3(pPhysics->GetGravity(), out_pGravity);
    return plCSharpStatus::Success;
  }

  /// Objects the query skips. Physics only filters by one shape id, so a hit is dropped afterwards when its actor
  /// is one of these objects or below one of them.
  struct IgnoreList
  {
    plHybridArray<const plGameObject*, 4> m_Objects;

    plCSharpStatus Init(const plCSharpScenePhysicsQuery& query)
    {
      if (query.m_uiIgnoreCount > PL_ARRAY_SIZE(query.m_Ignore))
        return plCSharpStatus::InvalidArgument;

      // The collision filter indexes a fixed table by layer without a bounds check.
      if (query.m_uiCollisionLayer >= MaxCollisionLayers)
        return plCSharpStatus::InvalidArgument;

      for (plUInt32 i = 0; i < query.m_uiIgnoreCount; ++i)
      {
        plGameObject* pObject = nullptr;
        PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(query.m_Ignore[i], pObject));
        m_Objects.PushBack(pObject);
      }

      return plCSharpStatus::Success;
    }

    bool Skips(const plWorld* pWorld, plGameObjectHandle hObject) const
    {
      if (m_Objects.IsEmpty())
        return false;

      const plGameObject* pObject = nullptr;
      if (!pWorld->TryGetObject(hObject, pObject))
        return false;

      for (; pObject != nullptr; pObject = pObject->GetParent())
      {
        if (m_Objects.Contains(pObject))
          return true;
      }

      return false;
    }
  };

  plPhysicsQueryParameters ToQueryParameters(const plCSharpScenePhysicsQuery& query)
  {
    plPhysicsQueryParameters params(query.m_uiCollisionLayer);
    params.m_ShapeTypes.SetValue(query.m_uiShapeTypes);
    params.m_bIgnoreInitialOverlap = (static_cast<plUInt32>(query.m_Flags) & static_cast<plUInt32>(plCSharpSceneQueryFlags::IgnoreInitialOverlap)) != 0;
    return params;
  }

  plTransform ToShapeTransform(const plCSharpScenePhysicsQuery& query)
  {
    return plTransform(ToVec3(query.m_Start), ToQuat(query.m_Rotation));
  }

  plCSharpStatus WriteHit(const plWorld* pWorld, const plPhysicsCastResult& result, plCSharpSceneHit& out_hit)
  {
    FromVec3(result.m_vPosition, out_hit.m_Position);
    FromVec3(result.m_vNormal, out_hit.m_Normal);
    out_hit.m_fDistance = result.m_fDistance;
    out_hit.m_uiShapeId = result.m_uiObjectFilterID;
    out_hit.m_Object = {};
    out_hit.m_ShapeObject = {};

    const plGameObject* pActor = nullptr;
    if (pWorld->TryGetObject(result.m_hActorObject, pActor) &&
        plCSharpBindingRuntime::ExportObject(const_cast<plGameObject*>(pActor), plGetStaticRTTI<plGameObject>(), out_hit.m_Object).Failed())
      return plCSharpStatus::InvalidValue;

    const plGameObject* pShape = nullptr;
    if (pWorld->TryGetObject(result.m_hShapeObject, pShape) &&
        plCSharpBindingRuntime::ExportObject(const_cast<plGameObject*>(pShape), plGetStaticRTTI<plGameObject>(), out_hit.m_ShapeObject).Failed())
      return plCSharpStatus::InvalidValue;

    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL PhysicsCast(const plCSharpScenePhysicsQuery* pQuery, plCSharpSceneHit* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    if (pQuery == nullptr || out_pTotal == nullptr)
      return plCSharpStatus::InvalidArgument;

    *out_pTotal = 0;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plPhysicsWorldModuleInterface* pPhysics = GetPhysics(pWorld);
    if (pPhysics == nullptr)
      return plCSharpStatus::Unsupported;

    const plCSharpScenePhysicsQuery& query = *pQuery;
    IgnoreList ignore;
    PL_CSHARP_SUCCEED_OR_RETURN(ignore.Init(query));

    plVec3 vDir = ToVec3(query.m_Direction);
    if (vDir.NormalizeIfNotZero(plVec3::MakeZero()).Failed() || query.m_fDistance <= 0.0f)
      return plCSharpStatus::InvalidArgument;

    const plPhysicsQueryParameters params = ToQueryParameters(query);
    const bool bAllHits = (static_cast<plUInt32>(query.m_Flags) & static_cast<plUInt32>(plCSharpSceneQueryFlags::AllHits)) != 0;

    plPhysicsCastResultArray results;

    if (query.m_Shape == plCSharpSceneShape::Ray)
    {
      // With objects to ignore, all hits are needed: the closest one may be ignored and the next one is the answer.
      if (bAllHits || !ignore.m_Objects.IsEmpty())
      {
        pPhysics->RaycastAll(results, ToVec3(query.m_Start), vDir, query.m_fDistance, params);
        results.m_Results.Sort([](const plPhysicsCastResult& a, const plPhysicsCastResult& b)
          { return a.m_fDistance < b.m_fDistance; });
      }
      else
      {
        plPhysicsCastResult& result = results.m_Results.ExpandAndGetRef();
        if (!pPhysics->Raycast(result, ToVec3(query.m_Start), vDir, query.m_fDistance, params))
          results.m_Results.Clear();
      }
    }
    else
    {
      // Sweeps only report the closest hit, which is dropped when it belongs to an ignored object.
      plPhysicsCastResult& result = results.m_Results.ExpandAndGetRef();
      bool bHit = false;
      switch (query.m_Shape)
      {
        case plCSharpSceneShape::Sphere:
          bHit = pPhysics->SweepTestSphere(result, query.m_ShapeParams[0], ToVec3(query.m_Start), vDir, query.m_fDistance, params);
          break;

        case plCSharpSceneShape::Box:
          // The engine takes the full box size; the ABI carries half extents.
          bHit = pPhysics->SweepTestBox(result, ToVec3(query.m_ShapeParams) * 2.0f, ToShapeTransform(query), vDir, query.m_fDistance, params);
          break;

        case plCSharpSceneShape::Capsule:
          bHit = pPhysics->SweepTestCapsule(result, query.m_ShapeParams[0], query.m_ShapeParams[1], ToShapeTransform(query), vDir, query.m_fDistance, params);
          break;

        default:
          return plCSharpStatus::InvalidArgument;
      }

      if (!bHit)
        results.m_Results.Clear();
    }

    plUInt32 uiTotal = 0;
    for (const plPhysicsCastResult& result : results.m_Results)
    {
      if (ignore.Skips(pWorld, result.m_hActorObject) || ignore.Skips(pWorld, result.m_hShapeObject))
        continue;

      if (uiTotal < uiCapacity && pOut != nullptr)
        PL_CSHARP_SUCCEED_OR_RETURN(WriteHit(pWorld, result, pOut[uiTotal]));

      ++uiTotal;

      if (!bAllHits)
        break;
    }

    *out_pTotal = uiTotal;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL PhysicsOverlap(const plCSharpScenePhysicsQuery* pQuery, plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    if (pQuery == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plPhysicsWorldModuleInterface* pPhysics = GetPhysics(pWorld);
    if (pPhysics == nullptr)
      return plCSharpStatus::Unsupported;

    const plCSharpScenePhysicsQuery& query = *pQuery;
    IgnoreList ignore;
    PL_CSHARP_SUCCEED_OR_RETURN(ignore.Init(query));

    const plPhysicsQueryParameters params = ToQueryParameters(query);

    plPhysicsOverlapResultArray results;
    switch (query.m_Shape)
    {
      case plCSharpSceneShape::Sphere:
        pPhysics->QueryShapesInSphere(results, query.m_ShapeParams[0], ToVec3(query.m_Start), params);
        break;

      case plCSharpSceneShape::Box:
        pPhysics->QueryShapesInBox(results, ToVec3(query.m_ShapeParams) * 2.0f, ToShapeTransform(query), params);
        break;

      case plCSharpSceneShape::Capsule:
        pPhysics->QueryShapesInCapsule(results, query.m_ShapeParams[0], query.m_ShapeParams[1], ToShapeTransform(query), params);
        break;

      default:
        return plCSharpStatus::InvalidArgument;
    }

    // One entry per actor: a body made of several shapes is one object to the script.
    plHybridArray<plGameObject*, 16> objects;
    for (const plPhysicsOverlapResult& result : results.m_Results)
    {
      if (ignore.Skips(pWorld, result.m_hActorObject) || ignore.Skips(pWorld, result.m_hShapeObject))
        continue;

      plGameObject* pObject = nullptr;
      if (!pWorld->TryGetObject(result.m_hActorObject, pObject) && !pWorld->TryGetObject(result.m_hShapeObject, pObject))
        continue;

      if (!objects.Contains(pObject))
        objects.PushBack(pObject);
    }

    HandleWriter writer{pOut, uiCapacity};
    for (plGameObject* pObject : objects)
      writer.Add(pObject);

    return writer.Finish(out_pTotal);
  }

  // ---------------------------------------------------------------- messages

  plCSharpStatus PL_CSHARP_CALL SendTypedMessage(plCSharpObjectHandle target, plCSharpObjectHandle sender, plCSharpUtf8Span typeName,
    const plUInt64* pPropertyIds, const plCSharpValue* pValues, plUInt32 uiValueCount, plUInt32 uiRouting, double fDelaySeconds, plUInt32 uiQueue)
  {
    if (uiValueCount > 0 && (pPropertyIds == nullptr || pValues == nullptr))
      return plCSharpStatus::InvalidArgument;

    if (uiQueue >= plObjectMsgQueueType::COUNT || uiRouting > RoutingEvent)
      return plCSharpStatus::InvalidArgument;

    void* pTarget = nullptr;
    const plRTTI* pTargetType = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(plCSharpBindingRuntime::ResolveInScope(target, pTarget, pTargetType));
    if (pTargetType == nullptr)
      return plCSharpStatus::InvalidArgument;

    const bool bTargetIsObject = pTargetType->IsDerivedFrom<plGameObject>();
    const bool bTargetIsComponent = pTargetType->IsDerivedFrom<plComponent>();
    if (!bTargetIsObject && !bTargetIsComponent)
      return plCSharpStatus::InvalidArgument;

    // Components receive messages directly; recursion and event bubbling are defined on the object graph.
    if (bTargetIsComponent && uiRouting != RoutingDirect)
      return plCSharpStatus::InvalidArgument;

    plComponent* pSender = nullptr;
    if (uiRouting == RoutingEvent)
      PL_CSHARP_SUCCEED_OR_RETURN(ResolveComponent(sender, pSender));

    const plStringBuilder sTypeName(ToStringView(typeName));
    const plRTTI* pMessageType = plRTTI::FindTypeByName(sTypeName);
    if (pMessageType == nullptr || !pMessageType->IsDerivedFrom<plMessage>() ||
        pMessageType->GetAllocator() == nullptr || !pMessageType->GetAllocator()->CanAllocate())
      return plCSharpStatus::TypeNotFound;

    plUniquePtr<plMessage> pMessage = pMessageType->GetAllocator()->Allocate<plMessage>();
    if (pMessage == nullptr)
      return plCSharpStatus::InvalidValue;

    PL_CSHARP_SUCCEED_OR_RETURN(plCSharpBindingRuntime::GetSingleton().SetPropertiesById(pMessage.Borrow(), pMessageType, pPropertyIds, pValues, uiValueCount));

    const bool bPost = fDelaySeconds >= 0.0;
    const plTime delay = bPost ? plTime::MakeFromSeconds(fDelaySeconds) : plTime::MakeZero();
    const auto queue = static_cast<plObjectMsgQueueType::Enum>(uiQueue);

    if (bTargetIsComponent)
    {
      auto* pComponent = static_cast<plComponent*>(pTarget);
      if (bPost)
        pComponent->PostMessage(*pMessage, delay, queue);
      else
        pComponent->SendMessage(*pMessage);

      return plCSharpStatus::Success;
    }

    auto* pObject = static_cast<plGameObject*>(pTarget);
    switch (uiRouting)
    {
      case RoutingDirect:
        if (bPost)
          pObject->PostMessage(*pMessage, delay, queue);
        else
          pObject->SendMessage(*pMessage);
        break;

      case RoutingRecursive:
        if (bPost)
          pObject->PostMessageRecursive(*pMessage, delay, queue);
        else
          pObject->SendMessageRecursive(*pMessage);
        break;

      case RoutingEvent:
        if (bPost)
          pObject->PostEventMessage(*pMessage, pSender, delay, queue);
        else
          pObject->SendEventMessage(*pMessage, pSender);
        break;
    }

    return plCSharpStatus::Success;
  }

  // ---------------------------------------------------------------- assets

  plCSharpStatus PL_CSHARP_CALL PreloadAsset(plCSharpUtf8Span resourceType, plCSharpUtf8Span asset, plUInt32* out_pState)
  {
    const plRTTI* pType = FindResourceType(resourceType);
    if (pType == nullptr)
      return plCSharpStatus::TypeNotFound;

    const plStringView sAsset = ToStringView(asset);
    if (sAsset.IsEmpty())
      return plCSharpStatus::InvalidArgument;

    plTypelessResourceHandle hResource;
    {
      PreloadedAssets& preloaded = GetPreloadedAssets();
      PL_LOCK(preloaded.m_Mutex);

      plStringBuilder sKey(pType->GetTypeName(), "|", sAsset);
      if (!preloaded.m_Handles.TryGetValue(sKey, hResource))
      {
        hResource = plResourceManager::LoadResourceByType(pType, sAsset);
        if (!hResource.IsValid())
          return plCSharpStatus::InstanceNotFound;

        preloaded.m_Handles.Insert(sKey, hResource);
      }
    }

    plResourceManager::PreloadResource(hResource);

    if (out_pState != nullptr)
      *out_pState = ToState(plResourceManager::GetLoadingState(hResource));

    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL GetAssetState(plCSharpUtf8Span resourceType, plCSharpUtf8Span asset, plUInt32* out_pState)
  {
    if (out_pState == nullptr)
      return plCSharpStatus::InvalidArgument;

    const plRTTI* pType = FindResourceType(resourceType);
    if (pType == nullptr)
      return plCSharpStatus::TypeNotFound;

    const plStringView sAsset = ToStringView(asset);
    if (sAsset.IsEmpty())
      return plCSharpStatus::InvalidArgument;

    // An asset nobody asked for yet has no resource, which reads as unloaded.
    const plTypelessResourceHandle hResource = plResourceManager::GetExistingResourceByType(pType, sAsset);
    *out_pState = hResource.IsValid() ? ToState(plResourceManager::GetLoadingState(hResource)) : ToState(plResourceState::Unloaded);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL InstantiatePrefab(plCSharpUtf8Span prefab, const plCSharpDebugTransform* pTransform, plCSharpObjectHandle parent,
    plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plStringView sPrefab = ToStringView(prefab);
    if (sPrefab.IsEmpty())
      return plCSharpStatus::InvalidArgument;

    plPrefabInstantiationOptions options;
    if (!IsEmpty(parent))
    {
      plGameObject* pParent = nullptr;
      PL_CSHARP_SUCCEED_OR_RETURN(ResolveGameObject(parent, pParent));
      options.m_hParent = pParent->GetHandle();
    }

    const plTransform transform = pTransform != nullptr ? *reinterpret_cast<const plTransform*>(pTransform) : plTransform::MakeIdentity();

    plPrefabResourceHandle hPrefab = plResourceManager::LoadResource<plPrefabResource>(sPrefab);
    plResourceLock<plPrefabResource> pPrefab(hPrefab, plResourceAcquireMode::BlockTillLoaded_NeverFail);
    if (pPrefab.GetAcquireResult() != plResourceAcquireResult::Final)
      return plCSharpStatus::InstanceNotFound;

    plHybridArray<plGameObject*, 8> roots;
    options.m_pCreatedRootObjectsOut = &roots;
    pPrefab->InstantiatePrefab(*pWorld, transform, options);

    // Spawning cannot be repeated to fetch roots that did not fit, so they are kept for TakeInstantiatedRoots.
    t_LastPrefabRoots.Clear();
    HandleWriter writer{pOut, uiCapacity};
    for (plGameObject* pRoot : roots)
    {
      t_LastPrefabRoots.PushBack(pRoot->GetHandle());
      writer.Add(pRoot);
    }

    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL TakeInstantiatedRoots(plCSharpObjectHandle* pOut, plUInt32 uiCapacity, plUInt32* out_pTotal)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    HandleWriter writer{pOut, uiCapacity};
    for (const plGameObjectHandle& hRoot : t_LastPrefabRoots)
    {
      plGameObject* pRoot = nullptr;
      if (pWorld->TryGetObject(hRoot, pRoot))
        writer.Add(pRoot);
    }

    t_LastPrefabRoots.Clear();
    return writer.Finish(out_pTotal);
  }

  plCSharpStatus PL_CSHARP_CALL SetMeshMaterial(plCSharpObjectHandle target, plUInt32 uiSlot, plCSharpUtf8Span material)
  {
    void* pTarget = nullptr;
    const plRTTI* pTargetType = nullptr;
    PL_CSHARP_SUCCEED_OR_RETURN(plCSharpBindingRuntime::ResolveInScope(target, pTarget, pTargetType));
    if (pTargetType == nullptr)
      return plCSharpStatus::InvalidArgument;

    plMsgSetMeshMaterial msg;
    msg.m_uiMaterialSlot = uiSlot;
    msg.SetMaterialFile(ToStringView(material));

    if (pTargetType->IsDerivedFrom<plGameObject>())
    {
      static_cast<plGameObject*>(pTarget)->SendMessage(msg);
      return plCSharpStatus::Success;
    }

    if (pTargetType->IsDerivedFrom<plComponent>())
    {
      static_cast<plComponent*>(pTarget)->SendMessage(msg);
      return plCSharpStatus::Success;
    }

    return plCSharpStatus::InvalidArgument;
  }

  // ---------------------------------------------------------------- camera

  const plView* GetMainView(plWorld* pWorld)
  {
    // The editor renders through its own view while simulating, so that is the fallback.
    return plRenderWorld::GetViewByUsageHint(plCameraUsageHint::MainView, plCameraUsageHint::EditorView, pWorld);
  }

  plCSharpStatus PL_CSHARP_CALL GetMainCamera(plCSharpSceneCameraInfo* out_pInfo)
  {
    if (out_pInfo == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plView* pView = GetMainView(pWorld);
    if (pView == nullptr || pView->GetCamera() == nullptr)
      return plCSharpStatus::Unsupported;

    const plCamera& camera = *pView->GetCamera();
    // The shown image, which ScreenToRay and WorldToScreen measure in pixels (the upscaler's output when upscaled).
    const plRectFloat& viewport = pView->GetData().GetOutputViewportRect();

    plCSharpSceneCameraInfo info;
    FromVec3(camera.GetCenterPosition(), info.m_Position);
    FromVec3(camera.GetCenterDirForwards(), info.m_Forward);
    FromVec3(camera.GetCenterDirUp(), info.m_Up);
    FromVec3(camera.GetCenterDirRight(), info.m_Right);
    info.m_uiOrthographic = camera.IsOrthographic() ? 1u : 0u;
    info.m_fFovY = (camera.IsOrthographic() || viewport.height <= 0.0f) ? 0.0f : camera.GetFovY(viewport.width / viewport.height).GetRadian();
    info.m_fNearPlane = camera.GetNearPlane();
    info.m_fFarPlane = camera.GetFarPlane();
    info.m_Viewport[0] = viewport.x;
    info.m_Viewport[1] = viewport.y;
    info.m_Viewport[2] = viewport.width;
    info.m_Viewport[3] = viewport.height;

    *out_pInfo = info;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL ScreenToRay(float fScreenX, float fScreenY, float* out_pStart, float* out_pDirection)
  {
    if (out_pStart == nullptr || out_pDirection == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plView* pView = GetMainView(pWorld);
    if (pView == nullptr || pView->GetCamera() == nullptr)
      return plCSharpStatus::Unsupported;

    // Scripts pass pixels of the shown image, the same space WorldToScreen returns; the engine wants 0..1.
    const plRectFloat& rect = pView->GetData().GetOutputViewportRect();
    if (rect.width <= 0.0f || rect.height <= 0.0f)
      return plCSharpStatus::Unsupported;

    plVec3 vStart, vDir;
    if (pView->ComputePickingRay((fScreenX - rect.x) / rect.width, fScreenY / rect.height, vStart, vDir).Failed())
      return plCSharpStatus::Unsupported;

    FromVec3(vStart, out_pStart);
    FromVec3(vDir, out_pDirection);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL WorldToScreen(const float* pPosition, float* out_pScreen)
  {
    if (pPosition == nullptr || out_pScreen == nullptr)
      return plCSharpStatus::InvalidArgument;

    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plView* pView = GetMainView(pWorld);
    if (pView == nullptr || pView->GetCamera() == nullptr)
      return plCSharpStatus::Unsupported;

    // The projection also "succeeds" for points behind the camera, mirrored onto the screen.
    const plCamera& camera = *pView->GetCamera();
    const plVec3 vPoint = ToVec3(pPosition);
    if (!camera.IsOrthographic() && (vPoint - camera.GetCenterPosition()).Dot(camera.GetCenterDirForwards()) <= camera.GetNearPlane())
      return plCSharpStatus::InvalidValue;

    plVec3 vScreen;
    if (pView->ComputeScreenSpacePos(vPoint, vScreen).Failed())
      return plCSharpStatus::InvalidValue;

    FromVec3(vScreen, out_pScreen);
    return plCSharpStatus::Success;
  }

  // ---------------------------------------------------------------- random and clock

  plCSharpStatus PL_CSHARP_CALL RandomDouble(double fMin, double fMax, double* out_pValue)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    if (out_pValue == nullptr || !plMath::IsFinite(fMin) || !plMath::IsFinite(fMax) || fMax < fMin)
      return plCSharpStatus::InvalidArgument;

    // Divided by 2^32 rather than plRandom's 2^32 - 1, so the result stays below fMax as documented.
    const double fUnit = static_cast<double>(pWorld->GetRandomNumberGenerator().UInt()) / 4294967296.0;
    const double fValue = fMin + (fMax - fMin) * fUnit;
    *out_pValue = fValue < fMax ? fValue : fMin;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL RandomInt(plInt32 iMin, plInt32 iMax, plInt32* out_pValue)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    if (out_pValue == nullptr || iMax < iMin)
      return plCSharpStatus::InvalidArgument;

    // plRandom::IntMinMax computes the width in 32 bits, which overflows for wide ranges.
    plRandom& random = pWorld->GetRandomNumberGenerator();
    const plUInt64 uiWidth = static_cast<plUInt64>(static_cast<plInt64>(iMax) - static_cast<plInt64>(iMin)) + 1;
    if (uiWidth > 0xFFFFFFFFull)
      *out_pValue = static_cast<plInt32>(random.UInt());
    else
      *out_pValue = static_cast<plInt32>(static_cast<plInt64>(iMin) + random.UIntInRange(static_cast<plUInt32>(uiWidth)));
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL RandomSeed(plUInt64 uiSeed)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    pWorld->GetRandomNumberGenerator().Initialize(uiSeed);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL GetClock(double* out_pSpeed, plUInt32* out_pPaused, double* out_pAccumulatedSeconds, double* out_pDeltaSeconds)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    const plClock& clock = pWorld->GetClock();
    if (out_pSpeed != nullptr)
      *out_pSpeed = clock.GetSpeed();
    if (out_pPaused != nullptr)
      *out_pPaused = clock.GetPaused() ? 1u : 0u;
    if (out_pAccumulatedSeconds != nullptr)
      *out_pAccumulatedSeconds = clock.GetAccumulatedTime().GetSeconds();
    if (out_pDeltaSeconds != nullptr)
      *out_pDeltaSeconds = clock.GetTimeDiff().GetSeconds();

    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL SetClockSpeed(double fSpeed)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    if (!(fSpeed >= 0.0))
      return plCSharpStatus::InvalidArgument;

    pWorld->GetClock().SetSpeed(fSpeed);
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL SetClockPaused(plUInt32 uiPaused)
  {
    plWorld* pWorld = GetWorld();
    if (pWorld == nullptr)
      return plCSharpStatus::NotInitialized;

    pWorld->GetClock().SetPaused(uiPaused != 0);
    return plCSharpStatus::Success;
  }

  // ---------------------------------------------------------------- profiling

  plCSharpStatus PL_CSHARP_CALL InternProfileName(plCSharpUtf8Span name, plUInt64* out_pNameId)
  {
    if (out_pNameId == nullptr)
      return plCSharpStatus::InvalidArgument;

    const plStringView sName = ToStringView(name);
    if (sName.IsEmpty())
      return plCSharpStatus::InvalidArgument;

    ProfileNames& names = GetProfileNames();
    PL_LOCK(names.m_Mutex);

    const plString sKey = sName;
    plUInt64 uiId = 0;
    if (!names.m_Lookup.TryGetValue(sKey, uiId))
    {
      names.m_Names.PushBack(sKey);
      uiId = names.m_Names.GetCount();
      names.m_Lookup.Insert(sKey, uiId);
    }

    *out_pNameId = uiId;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL BeginProfileScope(plUInt64 uiNameId, plUInt32* out_pDepth)
  {
    if (out_pDepth == nullptr)
      return plCSharpStatus::InvalidArgument;

    plStringView sName;
    {
      ProfileNames& names = GetProfileNames();
      PL_LOCK(names.m_Mutex);
      if (uiNameId == 0 || uiNameId > names.m_Names.GetCount())
        return plCSharpStatus::InvalidArgument;

      // Deque elements never move, so the view stays valid after the lock is released.
      sName = names.m_Names[static_cast<plUInt32>(uiNameId - 1)];
    }

    ProfileStack& stack = t_ProfileStack;
    if (stack.m_uiDepth >= MaxProfileDepth)
      return plCSharpStatus::BufferTooSmall;

    *out_pDepth = stack.m_uiDepth;
    new (stack.At(stack.m_uiDepth)) plProfilingScope(sName, "C#", plTime::MakeZero());
    ++stack.m_uiDepth;
    return plCSharpStatus::Success;
  }

  plCSharpStatus PL_CSHARP_CALL EndProfileScope(plUInt32 uiDepth)
  {
    ProfileStack& stack = t_ProfileStack;
    if (uiDepth >= stack.m_uiDepth)
      return plCSharpStatus::InvalidArgument;

    // A scope left open by an exception is closed together with its parent, innermost first.
    while (stack.m_uiDepth > uiDepth)
    {
      --stack.m_uiDepth;
      stack.At(stack.m_uiDepth)->~plProfilingScope();
    }

    return plCSharpStatus::Success;
  }

  plCSharpSceneApiV1 BuildApi()
  {
    plCSharpSceneApiV1 api;
    api.m_GetChildren = &GetChildren;
    api.m_GetRoot = &GetRoot;
    api.m_IsDescendantOf = &IsDescendantOf;
    api.m_ResolveType = &ResolveType;
    api.m_GetComponents = &GetComponents;
    api.m_GetWorldComponents = &GetWorldComponents;
    api.m_GetComponentActiveFlag = &GetComponentActiveFlag;
    api.m_SetComponentActiveFlag = &SetComponentActiveFlag;
    api.m_DeleteComponent = &DeleteComponent;
    api.m_CreateObject = &CreateObject;
    api.m_DeleteObject = &DeleteObject;
    api.m_FindObjectsByName = &FindObjectsByName;
    api.m_FindObjectsWithTag = &FindObjectsWithTag;
    api.m_ResolveSpatialCategory = &ResolveSpatialCategory;
    api.m_QuerySpatial = &QuerySpatial;
    api.m_GetCollisionLayer = &GetCollisionLayer;
    api.m_GetGravity = &GetGravity;
    api.m_PhysicsCast = &PhysicsCast;
    api.m_PhysicsOverlap = &PhysicsOverlap;
    api.m_SendTypedMessage = &SendTypedMessage;
    api.m_PreloadAsset = &PreloadAsset;
    api.m_GetAssetState = &GetAssetState;
    api.m_InstantiatePrefab = &InstantiatePrefab;
    api.m_TakeInstantiatedRoots = &TakeInstantiatedRoots;
    api.m_SetMeshMaterial = &SetMeshMaterial;
    api.m_GetMainCamera = &GetMainCamera;
    api.m_ScreenToRay = &ScreenToRay;
    api.m_WorldToScreen = &WorldToScreen;
    api.m_RandomDouble = &RandomDouble;
    api.m_RandomInt = &RandomInt;
    api.m_RandomSeed = &RandomSeed;
    api.m_GetClock = &GetClock;
    api.m_SetClockSpeed = &SetClockSpeed;
    api.m_SetClockPaused = &SetClockPaused;
    api.m_InternProfileName = &InternProfileName;
    api.m_BeginProfileScope = &BeginProfileScope;
    api.m_EndProfileScope = &EndProfileScope;
    return api;
  }
} // namespace

const plCSharpSceneApiV1* plCSharpSceneApi::GetApi()
{
  static const plCSharpSceneApiV1 s_Api = BuildApi();
  return &s_Api;
}

void plCSharpSceneApi::Shutdown()
{
  PreloadedAssets& preloaded = GetPreloadedAssets();
  PL_LOCK(preloaded.m_Mutex);
  preloaded.m_Handles.Clear();
}
