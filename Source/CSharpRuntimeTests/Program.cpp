#include <CSharpPlugin/Hosting/CSharpHost.h>
#include <CSharpPlugin/Runtime/CSharpProjectRuntime.h>
#include <CSharpPlugin/Runtime/CSharpInstance.h>
#include <CSharpPlugin/Runtime/CSharpBindingRuntime.h>
#include <CSharpPlugin/Runtime/CSharpObjectRegistry.h>
#include <CSharpPlugin/Runtime/CSharpSceneApi.h>
#include <Core/Scripting/ScriptWorldModule.h>
#include <Core/Scripting/ScriptComponent.h>
#include <Core/Scripting/ScriptReloadReport.h>
#include <Core/World/World.h>
#include <Core/Scripting/ScriptAttributes.h>
#include <Core/World/Component.h>
#include <Foundation/Application/Application.h>
#include <Foundation/Basics/Platform/Win/IncludeWindows.h>
#include <Foundation/Communication/GlobalEvent.h>
#include <Foundation/Configuration/Startup.h>
#include <Foundation/Logging/ConsoleWriter.h>
#include <Foundation/IO/FileSystem/DataDirTypeFolder.h>
#include <Foundation/IO/FileSystem/FileSystem.h>
#include <Foundation/IO/JSONReader.h>
#include <Foundation/IO/MemoryStream.h>
#include <Foundation/IO/OSFile.h>
#include <Foundation/Threading/ThreadUtils.h>
#include <Foundation/Utilities/CommandLineUtils.h>
#include <GameEngine/SaveGame/Persistence.h>

#include <thread>

extern "C"
{
  PL_CSHARPPLUGIN_DLL plUInt32 plSaveGameManagedOpen(const char* project, plUInt64* output);
  PL_CSHARPPLUGIN_DLL void plSaveGameManagedClose(plUInt64 id);
  PL_CSHARPPLUGIN_DLL plUInt32 plSaveGameManagedRequest(plUInt64 id, const plUInt8* json, plUInt32 length, plUInt32 registersScript, plUInt64* output);
  PL_CSHARPPLUGIN_DLL plUInt32 plSaveGameManagedPoll(plUInt64 id, plUInt64 operation, char* output, plUInt32 capacity, plUInt32* required);
}

/// Takes text the way engine code does: as views.
struct plScriptExtensionClass_CSharpTextTest
{
  static plString Join(plStringView sFirst, plStringView sSecond, plStringView sThird)
  {
    return plStringBuilder(sFirst, "|", sSecond, "|", sThird);
  }

  plStringView GetText() const { return m_sText; }
  void SetText(plStringView sText) { m_sText = sText; }

  plString m_sText;
};

PL_DECLARE_REFLECTABLE_TYPE(PL_NO_LINKAGE, plScriptExtensionClass_CSharpTextTest);

// clang-format off
PL_BEGIN_STATIC_REFLECTED_TYPE(plScriptExtensionClass_CSharpTextTest, plNoBase, 1, plRTTINoAllocator)
{
  PL_BEGIN_PROPERTIES
  {
    PL_ACCESSOR_PROPERTY("Text", GetText, SetText),
  }
  PL_END_PROPERTIES;
  PL_BEGIN_FUNCTIONS
  {
    PL_SCRIPT_FUNCTION_PROPERTY(Join, In, "First", In, "Second", In, "Third"),
  }
  PL_END_FUNCTIONS;
  PL_BEGIN_ATTRIBUTES
  {
    new plScriptExtensionAttribute("CSharpTextTest"),
  }
  PL_END_ATTRIBUTES;
}
PL_END_STATIC_REFLECTED_TYPE;
// clang-format on

namespace
{
  plCSharpUtf8Span Span(plStringView text) { return {text.GetStartPointer(), text.GetElementCount()}; }
  plResult Require(bool condition, plStringView message)
  {
    if (condition) return PL_SUCCESS;
    plLog::Error("C# integration test failed: {}", message);
    return PL_FAILURE;
  }
  plResult Capture(const plCSharpManagedApiV1* api, const plCSharpManagedReloadStateApiV1* stateApi, plUInt64 instance, plString& json)
  {
    plCSharpBuffer buffer;
    PL_SUCCEED_OR_RETURN(Require(stateApi->m_Capture(instance, &buffer) == plCSharpStatus::Success, "Capture private state"));
    json = plStringView(static_cast<const char*>(buffer.m_pData), buffer.m_uiSize);
    api->m_FreeBuffer(&buffer);
    return PL_SUCCESS;
  }
  plResult CheckAccumulator(plStringView json, double expected)
  {
    plRawMemoryStreamReader stream(json.GetStartPointer(), json.GetElementCount());
    plJSONReader reader;
    PL_SUCCEED_OR_RETURN(reader.Parse(stream));
    const plVariant* value = reader.GetTopLevelObject().GetValue("Accumulator");
    return Require(value != nullptr && value->ConvertTo<double>() == expected, "Updated lifecycle dispatch and retained accumulator");
  }

  /// A full borrowed-handle list releases handles of deleted objects before refusing a new one.
  plResult TestFullHandleListPrunesDeletedObjects(plWorld& ref_world, plDynamicArray<plCSharpObjectHandle>& ref_borrowed)
  {
    auto& registry = plCSharpObjectRegistry::GetSingleton();

    plDynamicArray<plGameObjectHandle> objects;
    for (plUInt32 i = 0; i < 4096; ++i)
    {
      plGameObject* pObject = nullptr;
      objects.PushBack(ref_world.CreateObject(plGameObjectDesc(), pObject));
      const plCSharpObjectHandle handle = registry.RegisterObject(pObject, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject);
      PL_SUCCEED_OR_RETURN(Require(plCSharpExecutionScope::TrackBorrowedHandle(handle), "Track a handle below the limit"));
    }

    for (const plGameObjectHandle& hObject : objects)
      ref_world.DeleteObjectNow(hObject);

    plGameObject* pLate = nullptr;
    ref_world.CreateObject(plGameObjectDesc(), pLate);
    const plCSharpObjectHandle late = registry.RegisterObject(pLate, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject);
    PL_SUCCEED_OR_RETURN(Require(plCSharpExecutionScope::TrackBorrowedHandle(late), "A full list made room by releasing deleted objects"));
    return Require(ref_borrowed.GetCount() == 1, "Only the live object's handle remains");
  }

  /// Scripts run in the job that updates their world, but the engine's save service only works on the main thread.
  plResult TestSaveFromWorkerThread()
  {
    const plStringBuilder folder(plOSFile::GetTempDataFolder("CSharpRuntimeTests"), "/Saves");
    plOSFile::DeleteFolder(folder).IgnoreResult();
    PL_SUCCEED_OR_RETURN(plOSFile::CreateDirectoryStructure(folder));
    plFileSystem::RegisterDataDirectoryFactory(plDataDirectory::FolderType::Factory);
    PL_SUCCEED_OR_RETURN(plFileSystem::AddDataDirectory(folder, "SaveTest", "appdata", plDataDirUsage::AllowWrites));
    PL_SCOPE_EXIT(plFileSystem::RemoveDataDirectoryGroup("SaveTest"));

    constexpr plUInt32 uiBusy = 3;      // plSaveGameError::Busy
    constexpr plUInt32 uiCancelled = 4; // plSaveGameError::Cancelled
    const auto onWorker = [](auto function) { std::thread(function).join(); };
    const auto request = [](plUInt64 session, plStringView json, plUInt64& out_job) {
      return plSaveGameManagedRequest(session, reinterpret_cast<const plUInt8*>(json.GetStartPointer()), json.GetElementCount(), 0, &out_job);
    };
    // Runs the start of a frame and then the script's poll on another thread, until the job is done.
    const auto finish = [&](plUInt64 session, plUInt64 job, plJSONReader& out_result) -> plResult {
      plUInt32 uiStatus = uiBusy;
      plDynamicArray<char> text;
      const plTime start = plTime::Now();
      while (uiStatus == uiBusy && plTime::Now() - start < plTime::MakeFromSeconds(20))
      {
        PL_BROADCAST_EVENT(GameApp_BeginAppTick);
        onWorker([&]() {
          plUInt32 uiSize = 0;
          uiStatus = plSaveGameManagedPoll(session, job, nullptr, 0, &uiSize);
          if (uiStatus != 0) return;
          text.SetCount(uiSize);
          uiStatus = plSaveGameManagedPoll(session, job, text.GetData(), uiSize, &uiSize);
        });
        plThreadUtils::Sleep(plTime::MakeFromMilliseconds(1));
      }
      PL_SUCCEED_OR_RETURN(Require(uiStatus == 0 && !text.IsEmpty(), "A job of a worker thread finishes"));
      plRawMemoryStreamReader stream(text.GetData(), text.GetCount() - 1);
      return out_result.Parse(stream);
    };
    const auto status = [](const plJSONReader& result) { return result.GetTopLevelObject().GetValue("status")->ConvertTo<plUInt32>(); };
    const auto revision = [](const plJSONReader& result) { return result.GetTopLevelObject().GetValue("revision")->ConvertTo<plString>(); };

    plWorldDesc worldDesc("CSharp save test");
    plWorld world(worldDesc);
    // The game state does this when it switches to a loaded scene.
    {
      PL_LOCK(world.GetWriteMarker());
      PL_SUCCEED_OR_RETURN(Require(world.GetOrCreateModule<plSaveGameWorldModule>()->BeginTracking() == plSaveGameError::Success, "The world tracks its content"));
    }
    const plStringView ids = R"("profile":"11111111-2222-3333-4444-555555555555","slot":"66666666-7777-8888-9999-aaaaaaaaaaaa"})"_plsv;
    const plStringBuilder save(R"({"command":"save","name":"Slot","scene":"Scene","contentVersion":"1",)", ids);
    const plStringBuilder readMetadata(R"({"command":"metadata",)", ids);

    plUInt64 session = 0, job = 0;
    plUInt32 uiOpen = 1, uiRequest = 1;
    onWorker([&]() {
      plCSharpExecutionScope scope(&world);
      uiOpen = plSaveGameManagedOpen("CSharpRuntimeTests", &session);
      uiRequest = request(session, save, job);
    });
    PL_SUCCEED_OR_RETURN(Require(uiOpen == 0 && uiRequest == 0 && session != 0 && job != 0, "A worker thread can ask for a save"));

    plJSONReader saved;
    PL_SUCCEED_OR_RETURN(finish(session, job, saved));
    plStringBuilder saveStatus;
    saveStatus.SetFormat("The save succeeded (plSaveGameError {})", status(saved));
    PL_SUCCEED_OR_RETURN(Require(status(saved) == 0, saveStatus));

    PL_SUCCEED_OR_RETURN(Require(request(session, readMetadata, job) == 0, "The main thread can use the same session"));
    plJSONReader metadata;
    PL_SUCCEED_OR_RETURN(finish(session, job, metadata));
    PL_SUCCEED_OR_RETURN(Require(status(metadata) == 0 && revision(metadata) == revision(saved), "Metadata reports the revision that the save wrote"));

    // The world of the script is deleted before the next frame.
    {
      plWorldDesc shortDesc("CSharp short-lived world");
      plUniquePtr<plWorld> pShort = PL_DEFAULT_NEW(plWorld, shortDesc);
      onWorker([&]() {
        plCSharpExecutionScope scope(pShort.Borrow());
        uiRequest = request(session, save, job);
      });
    }
    plJSONReader gone;
    PL_SUCCEED_OR_RETURN(finish(session, job, gone));
    PL_SUCCEED_OR_RETURN(Require(status(gone) == uiCancelled, "Saving a deleted world is cancelled"));

    onWorker([&]() { plSaveGameManagedClose(session); });
    PL_BROADCAST_EVENT(GameApp_BeginAppTick);

    // The error of opening the service arrives with the request.
    onWorker([&]() {
      uiOpen = plSaveGameManagedOpen("not/a/name", &session);
      uiRequest = request(session, R"({"command":"profiles"})", job);
    });
    plJSONReader failed;
    PL_SUCCEED_OR_RETURN(finish(session, job, failed));
    PL_SUCCEED_OR_RETURN(Require(uiOpen == 0 && status(failed) != 0, "A service that cannot open fails its requests"));
    onWorker([&]() { plSaveGameManagedClose(session); });
    PL_BROADCAST_EVENT(GameApp_BeginAppTick);

    plLog::Success("PASS: saving from a worker thread.");
    return PL_SUCCESS;
  }

  /// The "Plasma.Scene" table against a real world: hierarchy, components, object creation and lookup,
  /// typed messages, random numbers, the clock and profiling scopes.
  plResult TestSceneApi()
  {
    const plCSharpSceneApiV1* api = plCSharpSceneApi::GetApi();
    PL_SUCCEED_OR_RETURN(Require(api != nullptr && api->m_uiSize == sizeof(plCSharpSceneApiV1), "Scene table"));

    auto& bindings = plCSharpBindingRuntime::GetSingleton();
    PL_SUCCEED_OR_RETURN(bindings.Startup());
    PL_SCOPE_EXIT(bindings.Shutdown());

    plWorldDesc worldDesc("CSharp scene API");
    plWorld world(worldDesc);
    PL_LOCK(world.GetWriteMarker());

    plDynamicArray<plCSharpObjectHandle> borrowed;
    plCSharpExecutionScope scope(&world, &borrowed);
    auto& registry = plCSharpObjectRegistry::GetSingleton();

    plGameObject* pParent = nullptr;
    plGameObjectDesc parentDesc;
    parentDesc.m_sName.Assign("SceneParent");
    world.CreateObject(parentDesc, pParent);
    const plCSharpObjectHandle hParent = registry.RegisterObject(pParent, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject);
    PL_SCOPE_EXIT(registry.UnregisterObject(hParent));

    // Create through the table: name, tags and parent are applied.
    const plStringView sChildName = "SceneChild";
    const plStringView sTags = "CSharpSceneTag;Second";
    plCSharpSceneObjectDesc desc;
    desc.m_Name = Span(sChildName);
    desc.m_Tags = Span(sTags);
    desc.m_Parent = hParent;
    desc.m_LocalPosition[0] = 2.0f;
    plCSharpObjectHandle hChild;
    PL_SUCCEED_OR_RETURN(Require(api->m_CreateObject(&desc, &hChild) == plCSharpStatus::Success, "Create a child object"));

    plCSharpObjectHandle children[4];
    plUInt32 uiTotal = 0;
    PL_SUCCEED_OR_RETURN(Require(api->m_GetChildren(hParent, children, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1 &&
                                   children[0].m_uiValue == hChild.m_uiValue,
      "The created object is the parent's only child"));
    PL_SUCCEED_OR_RETURN(Require(api->m_GetChildren(hParent, nullptr, 0, &uiTotal) == plCSharpStatus::Success && uiTotal == 1,
      "Counting children without a buffer"));

    plCSharpObjectHandle hRoot;
    plUInt32 uiIsDescendant = 0;
    PL_SUCCEED_OR_RETURN(Require(api->m_GetRoot(hChild, &hRoot) == plCSharpStatus::Success && hRoot.m_uiValue == hParent.m_uiValue, "Root of the child"));
    PL_SUCCEED_OR_RETURN(Require(api->m_IsDescendantOf(hChild, hParent, &uiIsDescendant) == plCSharpStatus::Success && uiIsDescendant == 1,
      "The child descends from the parent"));

    plCSharpObjectHandle found[4];
    PL_SUCCEED_OR_RETURN(Require(api->m_FindObjectsByName(Span(sChildName), found, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1 &&
                                   found[0].m_uiValue == hChild.m_uiValue,
      "Find the child by name"));
    PL_SUCCEED_OR_RETURN(Require(api->m_FindObjectsWithTag(Span("CSharpSceneTag"), found, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1,
      "Find the child by tag"));
    PL_SUCCEED_OR_RETURN(Require(api->m_FindObjectsWithTag(Span("NoSuchSceneTag"), found, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 0,
      "An unknown tag finds nothing"));

    // Components: found on the child by type and from the parent through its children; the active flag round-trips.
    plScriptComponent* pComponent = nullptr;
    plGameObject* pChild = nullptr;
    void* pResolved = nullptr;
    const plRTTI* pResolvedType = nullptr;
    PL_SUCCEED_OR_RETURN(Require(plCSharpBindingRuntime::ResolveInScope(hChild, pResolved, pResolvedType) == plCSharpStatus::Success, "Resolve the child"));
    pChild = static_cast<plGameObject*>(pResolved);
    plScriptComponent::CreateComponent(pChild, pComponent);

    plUInt64 uiScriptType = 0;
    PL_SUCCEED_OR_RETURN(Require(api->m_ResolveType(Span("plScriptComponent"), &uiScriptType) == plCSharpStatus::Success && uiScriptType != 0,
      "Resolve a component type"));
    plCSharpObjectHandle components[4];
    PL_SUCCEED_OR_RETURN(Require(api->m_GetComponents(hChild, uiScriptType, 0, 0, components, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1,
      "Component on the object itself"));
    PL_SUCCEED_OR_RETURN(Require(api->m_GetComponents(hParent, uiScriptType, 0, 0, components, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 0,
      "No component on the parent itself"));
    PL_SUCCEED_OR_RETURN(Require(api->m_GetComponents(hParent, uiScriptType, 1, 0, components, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1,
      "Component in the parent's children"));

    plUInt32 uiActive = 0;
    PL_SUCCEED_OR_RETURN(Require(api->m_SetComponentActiveFlag(components[0], 0) == plCSharpStatus::Success &&
                                   api->m_GetComponentActiveFlag(components[0], &uiActive) == plCSharpStatus::Success && uiActive == 0,
      "Disable a component"));
    PL_SUCCEED_OR_RETURN(Require(api->m_GetComponents(hChild, uiScriptType, 0, 0, components, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 0,
      "Inactive components are skipped unless asked for"));
    PL_SUCCEED_OR_RETURN(Require(api->m_GetComponents(hChild, uiScriptType, 0, 2, components, 4, &uiTotal) == plCSharpStatus::Success && uiTotal == 1,
      "Inactive components are found when asked for"));

    // A typed message with one property, sent now.
    {
      plScriptBindingSnapshot snapshot;
      PL_SUCCEED_OR_RETURN(plScriptBindingRegistry::CreateSnapshot(snapshot));
      plUInt64 uiColorProperty = 0;
      for (const plScriptBindingPropertyDesc& property : snapshot.m_Properties)
      {
        if (property.m_sDeclaringTypeName == "plMsgSetColor" && property.m_sNativeName == "Color")
          uiColorProperty = property.m_uiStableId;
      }

      if (uiColorProperty != 0)
      {
        const plColor color(1, 0, 0, 1);
        plCSharpValue value;
        value.m_Kind = plCSharpValueKind::ByteSpan;
        value.m_Flags = plCSharpEncodeByteSpanType(plCSharpValueFlags::None, plCSharpByteSpanType::Color);
        value.m_uiPayload0 = reinterpret_cast<plUInt64>(&color);
        value.m_uiPayload1 = sizeof(color);
        PL_SUCCEED_OR_RETURN(Require(api->m_SendTypedMessage(hChild, {}, Span("plMsgSetColor"), &uiColorProperty, &value, 1, 1, -1.0, 0) ==
                                       plCSharpStatus::Success,
          "Send a typed message with a property"));
      }
      else
      {
        plLog::Warning("plMsgSetColor.Color is not in the binding snapshot; typed message check skipped.");
      }

      PL_SUCCEED_OR_RETURN(Require(api->m_SendTypedMessage(hChild, {}, Span("plNoSuchMessage"), nullptr, nullptr, 0, 0, -1.0, 0) !=
                                     plCSharpStatus::Success,
        "An unknown message type is refused"));
    }

    // Random numbers stay in range and repeat after reseeding.
    {
      plInt32 first[8];
      PL_SUCCEED_OR_RETURN(Require(api->m_RandomSeed(1234) == plCSharpStatus::Success, "Seed"));
      for (plInt32& value : first)
      {
        PL_SUCCEED_OR_RETURN(Require(api->m_RandomInt(1, 6, &value) == plCSharpStatus::Success && value >= 1 && value <= 6, "Random int in range"));
      }
      PL_SUCCEED_OR_RETURN(Require(api->m_RandomSeed(1234) == plCSharpStatus::Success, "Reseed"));
      for (plInt32 expected : first)
      {
        plInt32 value = 0;
        api->m_RandomInt(1, 6, &value);
        PL_SUCCEED_OR_RETURN(Require(value == expected, "Same seed, same sequence"));
      }

      double fValue = 0.0;
      PL_SUCCEED_OR_RETURN(Require(api->m_RandomDouble(2.0, 3.0, &fValue) == plCSharpStatus::Success && fValue >= 2.0 && fValue < 3.0,
        "Random double in range"));

      // The widest range must not overflow the width computation.
      for (plUInt32 i = 0; i < 64; ++i)
      {
        plInt32 iWide = 0;
        PL_SUCCEED_OR_RETURN(Require(api->m_RandomInt(plMath::MinValue<plInt32>(), plMath::MaxValue<plInt32>(), &iWide) == plCSharpStatus::Success, "Full-range random int"));
        PL_SUCCEED_OR_RETURN(Require(api->m_RandomInt(-5, -5, &iWide) == plCSharpStatus::Success && iWide == -5, "Single-value random int"));
      }
    }

    // The clock reports what was set.
    {
      double fSpeed = 0.0;
      double fAccumulated = 0.0;
      double fDelta = 0.0;
      plUInt32 uiPaused = 0;
      PL_SUCCEED_OR_RETURN(Require(api->m_SetClockSpeed(0.5) == plCSharpStatus::Success && api->m_SetClockPaused(1) == plCSharpStatus::Success,
        "Set clock speed and pause"));
      PL_SUCCEED_OR_RETURN(Require(api->m_GetClock(&fSpeed, &uiPaused, &fAccumulated, &fDelta) == plCSharpStatus::Success && fSpeed == 0.5 && uiPaused == 1,
        "Read the clock back"));
      api->m_SetClockPaused(0);
      api->m_SetClockSpeed(1.0);
    }

    // Profile names intern to the same id; closing an outer scope closes the inner one too.
    {
      plUInt64 uiName = 0;
      plUInt64 uiSameName = 0;
      plUInt32 uiOuter = 0;
      plUInt32 uiInner = 0;
      PL_SUCCEED_OR_RETURN(Require(api->m_InternProfileName(Span("CSharpSceneTest"), &uiName) == plCSharpStatus::Success &&
                                     api->m_InternProfileName(Span("CSharpSceneTest"), &uiSameName) == plCSharpStatus::Success && uiName == uiSameName && uiName != 0,
        "Intern a profile name once"));
      PL_SUCCEED_OR_RETURN(Require(api->m_BeginProfileScope(uiName, &uiOuter) == plCSharpStatus::Success &&
                                     api->m_BeginProfileScope(uiName, &uiInner) == plCSharpStatus::Success && uiInner == uiOuter + 1,
        "Nested profile scopes"));
      PL_SUCCEED_OR_RETURN(Require(api->m_EndProfileScope(uiOuter) == plCSharpStatus::Success, "Close the outer scope"));
      plUInt32 uiAgain = 0;
      PL_SUCCEED_OR_RETURN(Require(api->m_BeginProfileScope(uiName, &uiAgain) == plCSharpStatus::Success && uiAgain == uiOuter,
        "The inner scope was closed with the outer one"));
      api->m_EndProfileScope(uiAgain);
    }

    // Deleting with no delay removes the object at the end of the frame.
    PL_SUCCEED_OR_RETURN(Require(api->m_DeleteObject(hChild, 0, 0.0) == plCSharpStatus::Success, "Delete the child"));
    world.Update();
    PL_SUCCEED_OR_RETURN(Require(api->m_GetChildren(hParent, nullptr, 0, &uiTotal) == plCSharpStatus::Success && uiTotal == 0,
      "The child is gone after the frame"));

    return PL_SUCCESS;
  }

  /// Native cost of one engine call from C#, through the same entry point managed code uses.
  /// Reported, not asserted: timings depend on whatever else the machine is doing.
  plResult MeasureEngineCalls()
  {
    plScriptBindingSnapshot snapshot;
    PL_SUCCEED_OR_RETURN(plScriptBindingRegistry::CreateSnapshot(snapshot));

    plUInt64 uiIsActive = 0;
    for (const plScriptBindingFunctionDesc& function : snapshot.m_Functions)
    {
      if (function.m_sDeclaringTypeName == "plComponent" && function.m_sNativeName == "IsActive")
        uiIsActive = function.m_uiStableId;
    }

    plUInt64 uiLocalPosition = 0;
    for (const plScriptBindingPropertyDesc& property : snapshot.m_Properties)
    {
      if (property.m_sDeclaringTypeName == "plGameObject" && property.m_sNativeName == "LocalPosition")
        uiLocalPosition = property.m_uiStableId;
    }

    PL_SUCCEED_OR_RETURN(Require(uiIsActive != 0 && uiLocalPosition != 0, "Find benchmark bindings"));

    plWorldDesc worldDesc("CSharp engine call cost");
    plWorld world(worldDesc);
    PL_LOCK(world.GetWriteMarker());

    // Dynamic, because the benchmark moves it.
    plGameObjectDesc objectDesc;
    objectDesc.m_bDynamic = true;
    plGameObject* pObject = nullptr;
    world.CreateObject(objectDesc, pObject);
    plScriptComponent* pComponent = nullptr;
    plScriptComponent::CreateComponent(pObject, pComponent);

    auto& registry = plCSharpObjectRegistry::GetSingleton();
    plDynamicArray<plCSharpObjectHandle> borrowed;
    plCSharpExecutionScope scope(&world, &borrowed);
    const plCSharpObjectHandle hObject = registry.RegisterObject(pObject, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject);
    const plCSharpObjectHandle hComponent = registry.RegisterObject(pComponent, pComponent->GetDynamicRTTI(), plCSharpNativeObjectKind::Component);
    PL_SCOPE_EXIT(registry.UnregisterObject(hObject); registry.UnregisterObject(hComponent););

    auto& bindings = plCSharpBindingRuntime::GetSingleton();
    PL_SUCCEED_OR_RETURN(bindings.Startup());
    PL_SCOPE_EXIT(bindings.Shutdown());

    const plVec3 position(1, 2, 3);
    plCSharpValue positionValue;
    positionValue.m_Kind = plCSharpValueKind::ByteSpan;
    positionValue.m_Flags = plCSharpEncodeByteSpanType(plCSharpValueFlags::None, plCSharpByteSpanType::Vec3);
    positionValue.m_uiPayload0 = reinterpret_cast<plUInt64>(&position);
    positionValue.m_uiPayload1 = sizeof(position);

    auto measure = [&](plStringView sName, plUInt64 uiId, plCSharpObjectHandle target, const plCSharpValue* pArguments, plUInt32 uiCount) -> plResult
    {
      constexpr plUInt32 uiCalls = 100000;
      plCSharpValue result;
      PL_SUCCEED_OR_RETURN(Require(bindings.InvokeReflected(uiId, target, pArguments, uiCount, &result) == plCSharpStatus::Success, sName));
      bindings.ReleaseValue(&result);

      const plTime start = plTime::Now();
      for (plUInt32 i = 0; i < uiCalls; ++i)
      {
        bindings.InvokeReflected(uiId, target, pArguments, uiCount, &result);
        bindings.ReleaseValue(&result);
      }

      const double fNanoseconds = (plTime::Now() - start).GetNanoseconds() / uiCalls;
      plLog::Info("Engine call cost, native side: {} {} ns per call", sName, plArgF(fNanoseconds, 1));
      return PL_SUCCESS;
    };

    // Registering an object must not get slower as more objects are registered.
    {
      plDynamicArray<plGameObject*> objects;
      for (plUInt32 i = 0; i < 20000; ++i)
      {
        plGameObject* pExtra = nullptr;
        world.CreateObject(plGameObjectDesc(), pExtra);
        objects.PushBack(pExtra);
      }

      plDynamicArray<plCSharpObjectHandle> handles;
      handles.Reserve(objects.GetCount());
      const plTime start = plTime::Now();
      for (plGameObject* pExtra : objects)
        handles.PushBack(registry.RegisterObject(pExtra, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject));
      const double fFirst = (plTime::Now() - start).GetNanoseconds() / objects.GetCount();

      const plTime repeatStart = plTime::Now();
      for (plGameObject* pExtra : objects)
        registry.UnregisterObject(registry.RegisterObject(pExtra, plGetStaticRTTI<plGameObject>(), plCSharpNativeObjectKind::GameObject));
      const double fRepeat = (plTime::Now() - repeatStart).GetNanoseconds() / objects.GetCount();

      for (const plCSharpObjectHandle& handle : handles)
        registry.UnregisterObject(handle);

      plLog::Info("Handle registry with 20000 objects: {} ns to register a new object, {} ns to find an existing one",
        plArgF(fFirst, 1), plArgF(fRepeat, 1));
    }

    // A list argument (plVariantArray) converts element by element.
    {
      plUInt64 uiLogInfo = 0;
      for (const plScriptBindingFunctionDesc& function : snapshot.m_Functions)
      {
        if (function.m_sDeclaringTypeName == "plScriptExtensionClass_Log" && function.m_sNativeName == "Info")
          uiLogInfo = function.m_uiStableId;
      }

      if (uiLogInfo != 0)
      {
        const plStringView sFormat = "C# list argument: {0} and {1}";
        const plStringView sElement = "two";
        plCSharpValue elements[2];
        elements[0].m_Kind = plCSharpValueKind::Int64;
        elements[0].m_uiPayload0 = 1;
        elements[1].m_Kind = plCSharpValueKind::Utf8String;
        elements[1].m_uiPayload0 = reinterpret_cast<plUInt64>(sElement.GetStartPointer());
        elements[1].m_uiPayload1 = sElement.GetElementCount();

        plCSharpValue arguments[2];
        arguments[0].m_Kind = plCSharpValueKind::Utf8String;
        arguments[0].m_uiPayload0 = reinterpret_cast<plUInt64>(sFormat.GetStartPointer());
        arguments[0].m_uiPayload1 = sFormat.GetElementCount();
        arguments[1].m_Kind = plCSharpValueKind::ValueArray;
        arguments[1].m_uiPayload0 = reinterpret_cast<plUInt64>(elements);
        arguments[1].m_uiPayload1 = 2;

        plCSharpValue result;
        PL_SUCCEED_OR_RETURN(Require(bindings.InvokeReflected(uiLogInfo, {}, arguments, 2, &result) == plCSharpStatus::Success, "Pass a list to Log.Info"));
        bindings.ReleaseValue(&result);
      }
    }

    PL_SUCCEED_OR_RETURN(measure("Component.IsActive()", uiIsActive, hComponent, nullptr, 0));
    PL_SUCCEED_OR_RETURN(measure("GameObject.LocalPosition get", uiLocalPosition, hObject, nullptr, 0));
    PL_SUCCEED_OR_RETURN(measure("GameObject.LocalPosition set", uiLocalPosition, hObject, &positionValue, 1));
    return PL_SUCCESS;
  }

  plCSharpValue TextValue(plStringView sText)
  {
    plCSharpValue value;
    value.m_Kind = plCSharpValueKind::Utf8String;
    value.m_uiPayload0 = reinterpret_cast<plUInt64>(sText.GetStartPointer());
    value.m_uiPayload1 = sText.GetElementCount();
    return value;
  }

  /// Engine functions and properties that take views get every text of a call unchanged.
  plResult TestTextArguments()
  {
    const plRTTI* pType = plGetStaticRTTI<plScriptExtensionClass_CSharpTextTest>();

    plScriptBindingSnapshot snapshot;
    PL_SUCCEED_OR_RETURN(plScriptBindingRegistry::CreateSnapshot(snapshot));

    plUInt64 uiJoin = 0;
    for (const plScriptBindingFunctionDesc& function : snapshot.m_Functions)
    {
      if (function.m_sDeclaringTypeName == pType->GetTypeName() && function.m_sNativeName == "Join")
        uiJoin = function.m_uiStableId;
    }

    plUInt64 uiText = 0;
    for (const plScriptBindingPropertyDesc& property : snapshot.m_Properties)
    {
      if (property.m_sDeclaringTypeName == pType->GetTypeName() && property.m_sNativeName == "Text")
        uiText = property.m_uiStableId;
    }

    PL_SUCCEED_OR_RETURN(Require(uiJoin != 0 && uiText != 0, "Find the text bindings"));

    plWorldDesc worldDesc("CSharp text arguments");
    plWorld world(worldDesc);
    PL_LOCK(world.GetWriteMarker());
    plDynamicArray<plCSharpObjectHandle> borrowed;
    plCSharpExecutionScope scope(&world, &borrowed);

    auto& bindings = plCSharpBindingRuntime::GetSingleton();
    PL_SUCCEED_OR_RETURN(bindings.Startup());
    PL_SCOPE_EXIT(bindings.Shutdown());

    // Freed text can still be read until its memory is used again, so one call proves nothing.
    for (plUInt32 i = 0; i < 100; ++i)
    {
      plStringBuilder sFirst, sSecond, sThird, sExpected;
      sFirst.SetFormat("Table {}", i);
      sSecond.SetFormat("Row {} with a name that is longer than the text a string holds in place", i);
      sThird.SetFormat("Column {}", i);
      sExpected.Set(sFirst, "|", sSecond, "|", sThird);

      const plCSharpValue texts[] = {TextValue(sFirst), TextValue(sSecond), TextValue(sThird)};
      plCSharpValue result;
      PL_SUCCEED_OR_RETURN(Require(bindings.InvokeReflected(uiJoin, {}, texts, 3, &result) == plCSharpStatus::Success, "Pass three texts"));

      const plString sJoined = plStringView(reinterpret_cast<const char*>(result.m_uiPayload0), static_cast<plUInt32>(result.m_uiPayload1));
      bindings.ReleaseValue(&result);
      PL_SUCCEED_OR_RETURN(Require(sJoined == sExpected, "Every text reaches its own parameter"));
    }

    plScriptExtensionClass_CSharpTextTest object;
    auto& registry = plCSharpObjectRegistry::GetSingleton();
    const plCSharpObjectHandle hObject = registry.RegisterObject(&object, pType, plCSharpNativeObjectKind::ReflectedObject);
    PL_SCOPE_EXIT(registry.UnregisterObject(hObject));

    const plStringView sText = "A property whose setter takes a view";
    const plCSharpValue text = TextValue(sText);
    plCSharpValue result;
    PL_SUCCEED_OR_RETURN(Require(bindings.InvokeReflected(uiText, hObject, &text, 1, &result) == plCSharpStatus::Success, "Set a text property"));
    return Require(object.m_sText == sText, "The property holds the text");
  }

  /// Handle-registry and execution-scope behaviour that needs no managed code or fixture.
  plResult TestHandleRegistry()
  {
    auto& registry = plCSharpObjectRegistry::GetSingleton();
    plDynamicArray<plCSharpObjectHandle> borrowed;
    plCSharpObjectHandle reflected;

    {
      plWorldDesc worldDesc("CSharp handle registry");
      plWorld world(worldDesc);
      PL_LOCK(world.GetWriteMarker());
      plCSharpExecutionScope scope(&world, &borrowed);

      PL_SUCCEED_OR_RETURN(TestFullHandleListPrunesDeletedObjects(world, borrowed));

      plScriptWorldModule* pModule = world.GetOrCreateModule<plScriptWorldModule>();
      reflected = registry.RegisterObject(pModule, pModule->GetDynamicRTTI(), plCSharpNativeObjectKind::ReflectedObject);
      void* pObject = nullptr;
      const plRTTI* pType = nullptr;
      PL_SUCCEED_OR_RETURN(Require(registry.ResolveObject(reflected, pObject, pType) == plCSharpStatus::Success, "A world module resolves while its world exists"));
    }

    // A raw-pointer handle must not outlive the world it was obtained in.
    {
      void* pObject = nullptr;
      const plRTTI* pType = nullptr;
      PL_SUCCEED_OR_RETURN(Require(registry.ResolveObject(reflected, pObject, pType) != plCSharpStatus::Success, "A world module handle stops resolving after its world is destroyed"));
    }

    registry.UnregisterObject(reflected);
    for (const plCSharpObjectHandle& handle : borrowed)
      registry.UnregisterObject(handle);

    // A script instance destroyed during its own call must not be restored as the current handle list
    // by any scope that ends afterwards, including a re-entrant one into the same instance.
    {
      plDynamicArray<plCSharpObjectHandle> destroyed;
      plDynamicArray<plCSharpObjectHandle> other;
      plCSharpObjectHandle probe;
      probe.m_uiValue = 1;
      probe.m_uiGeneration = 1;
      probe.m_uiKind = static_cast<plUInt32>(plCSharpNativeObjectKind::GameObject);

      plCSharpExecutionScope outer(nullptr, &destroyed);
      {
        plCSharpExecutionScope inner(nullptr, &other);
        plCSharpExecutionScope reentrant(nullptr, &destroyed);
        plCSharpExecutionScope::ForgetBorrowedHandles(&destroyed);
        PL_SUCCEED_OR_RETURN(Require(!plCSharpExecutionScope::TrackBorrowedHandle(probe), "A forgotten list is not the current one"));
      }

      PL_SUCCEED_OR_RETURN(Require(!plCSharpExecutionScope::TrackBorrowedHandle(probe), "Ending later scopes does not restore a forgotten list"));
      PL_SUCCEED_OR_RETURN(Require(destroyed.IsEmpty(), "Nothing was written into the forgotten list"));
    }

    plLog::Success("PASS: handle registry pruning, world-bound reflected handles and forgotten handle lists.");
    return PL_SUCCESS;
  }

  /// End-to-end native test of CoreCLR lifecycle hooks, D4 OnCodeLoaded rollback,
  /// 100 Play-mode static-cleanup cycles, and C-LEAK-WARN diagnostics via plScriptReloadReports.
  plResult TestCoreClrLifecycle(plCSharpProjectRuntime& runtime)
  {
    plStringBuilder m0Dir = plOSFile::GetApplicationDirectory();
    m0Dir.AppendPath("CSharp/M0Game");
    m0Dir.MakeCleanPath();
    plStringBuilder m0Dll = m0Dir;
    m0Dll.AppendPath("Plasma.ManagedM0Game.dll");
    PL_SUCCEED_OR_RETURN(Require(plOSFile::ExistsFile(m0Dll), "Locate Plasma.ManagedM0Game.dll for lifecycle tests"));

    plStringBuilder tempRoot = plOSFile::GetTempDataFolder("PlasmaEngine/CSharp/LifecycleRuntimeTests");
    tempRoot.AppendFormat("/run_{}", plTime::Now().GetNanoseconds());
    tempRoot.MakeCleanPath();
    PL_SCOPE_EXIT(plOSFile::DeleteFolder(tempRoot).IgnoreResult(););

    auto makeVariantDir = [&](plStringView sName, plStringView sStamp, plStringBuilder& out_dll) -> plResult
    {
      plStringBuilder dir = tempRoot;
      dir.AppendPath(sName);
      PL_SUCCEED_OR_RETURN(plOSFile::CopyFolder(m0Dir, dir));
      plStringBuilder stampFile = dir;
      stampFile.AppendPath("variant.json");
      plOSFile f;
      PL_SUCCEED_OR_RETURN(f.Open(stampFile, plFileOpenMode::Write));
      PL_SUCCEED_OR_RETURN(f.Write(sStamp.GetStartPointer(), sStamp.GetElementCount()));
      f.Close();
      out_dll = dir;
      out_dll.AppendPath("Plasma.ManagedM0Game.dll");
      return PL_SUCCESS;
    };

    plStringBuilder dllA, dllB, dllBad, dllLeak;
    PL_SUCCEED_OR_RETURN(makeVariantDir("genA", "{\"v\":1}", dllA));
    PL_SUCCEED_OR_RETURN(makeVariantDir("genB", "{\"v\":2}", dllB));
    PL_SUCCEED_OR_RETURN(makeVariantDir("genBad", "{\"v\":3}", dllBad));
    PL_SUCCEED_OR_RETURN(makeVariantDir("genLeak", "{\"v\":4}", dllLeak));

    struct TraceCapture
    {
      plDynamicArray<plString> m_Traces;
      void OnLog(const plLoggingEventData& e)
      {
        if (const char* szPos = e.m_sText.FindSubString("LIFECYCLE:"))
        {
          m_Traces.PushBack(plStringView(szPos + 10, e.m_sText.GetEndPointer()));
        }
      }
    };

    TraceCapture traceCapture;
    plDynamicArray<plString>& traces = traceCapture.m_Traces;
    plEventSubscriptionID logSub = plGlobalLog::AddLogWriter(plMakeDelegate(&TraceCapture::OnLog, &traceCapture));
    PL_SCOPE_EXIT(plGlobalLog::RemoveLogWriter(logSub););

    plDynamicArray<plScriptReloadReport> reports;
    plEventSubscriptionID reportSub = plScriptReloadReports::s_Events.AddEventHandler(
      [&](const plScriptReloadReport& r)
      {
        reports.PushBack(r);
      });
    PL_SCOPE_EXIT(plScriptReloadReports::s_Events.RemoveEventHandler(reportSub););

    SetEnvironmentVariableA("PLASMA_LIFECYCLE_TRACE", "1");
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_THROW_LOAD", nullptr);
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_PIN_LEAK", nullptr);
    PL_SCOPE_EXIT(
      SetEnvironmentVariableA("PLASMA_LIFECYCLE_TRACE", nullptr);
      SetEnvironmentVariableA("PLASMA_LIFECYCLE_THROW_LOAD", nullptr);
      SetEnvironmentVariableA("PLASMA_LIFECYCLE_PIN_LEAK", nullptr););

    plCSharpGenerationLease leaseA, leaseB, leaseBad, leaseLeak;
    PL_SCOPE_EXIT(
      runtime.ReleaseGeneration(leaseA);
      runtime.ReleaseGeneration(leaseB);
      runtime.ReleaseGeneration(leaseBad);
      runtime.ReleaseGeneration(leaseLeak););

    plString descriptor;
    // 1. Initial load: [OnCodeLoaded] -> FlushPendingCodeInitializing -> [OnCodeInitializing].
    traces.Clear();
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(dllA, {}, leaseA, descriptor));
    PL_SUCCEED_OR_RETURN(Require(traces.GetCount() == 1 && traces[0] == "Loaded", "genA fired [OnCodeLoaded]"));
    runtime.FlushPendingCodeInitializing();
    PL_SUCCEED_OR_RETURN(Require(traces.GetCount() == 2 && traces[1] == "Initializing", "genA fired [OnCodeInitializing]"));

    // 2. D4: Throwing [OnCodeLoaded] aborts genBad, reports C-HOOK-LOAD, and keeps genA running untouched.
    traces.Clear();
    reports.Clear();
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_THROW_LOAD", "1");
    const plResult badResult = runtime.AcquireGeneration(dllBad, {}, leaseBad, descriptor);
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_THROW_LOAD", nullptr);
    PL_SUCCEED_OR_RETURN(Require(badResult.Failed(), "Throwing [OnCodeLoaded] aborted new generation"));
    bool bSawHookLoadReport = false;
    for (const plScriptReloadReport& r : reports)
    {
      if (r.m_sCode == "C-HOOK-LOAD")
        bSawHookLoadReport = true;
    }
    PL_SUCCEED_OR_RETURN(Require(bSawHookLoadReport, "C-HOOK-LOAD reported via plScriptReloadReports"));
    PL_SUCCEED_OR_RETURN(Require(traces.IsEmpty(), "Previous generation genA was NOT deinitialized when genBad aborted"));

    // 3. Replacement load: genB [OnCodeLoaded] -> genA [OnCodeDeinitializing] -> genB [OnCodeInitializing] -> genA [OnCodeUnloading].
    traces.Clear();
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(dllB, {}, leaseB, descriptor));
    runtime.FlushPendingCodeInitializing();
    runtime.ReleaseGeneration(leaseA);
    PL_SUCCEED_OR_RETURN(Require(traces.GetCount() == 4 &&
      traces[0] == "Loaded" &&
      traces[1] == "Deinitializing" &&
      traces[2] == "Initializing" &&
      traces[3] == "Unloading",
      "Exact reload lifecycle ordering: Loaded -> Deinitializing -> Initializing -> Unloading"));

    // 4. 100 Play Enter/Exit cycles verify [AutoStaticsCleanup] every cycle and measure latency.
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_TRACE", nullptr);
    reports.Clear();
    // Warm up JIT once.
    runtime.NotifyPlayModeEntering();
    runtime.NotifyPlayModeExiting();
    const plTime playStart = plTime::Now();
    for (plUInt32 i = 0; i < 100; ++i)
    {
      runtime.NotifyPlayModeEntering();
      runtime.NotifyPlayModeExiting();
    }
    const double fAvgMs = (plTime::Now() - playStart).GetMilliseconds() / 200.0;
    plLog::Info("Play-mode static cleanup + hooks average: {} ms/transition (native events: {})",
      plArgF(fAvgMs, 4), runtime.IsUsingNativePlayModeEvents() ? "plScriptPlayModeEvents" : "plGlobalEvent fallback");
    PL_SUCCEED_OR_RETURN(Require(reports.IsEmpty(), "100 Play Enter/Exit cycles produced zero static-reset or hook errors"));

    runtime.ReleaseGeneration(leaseB);
    PL_SUCCEED_OR_RETURN(Require(runtime.PollLeakDiagnostics(true, 0.0, 1) == 0, "Clean generations unloaded with 0 overdue ALCs"));

    // 5. Intentional GCHandle leak triggers C-LEAK-WARN through plScriptReloadReports.
    reports.Clear();
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_PIN_LEAK", "1");
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(dllLeak, {}, leaseLeak, descriptor));
    SetEnvironmentVariableA("PLASMA_LIFECYCLE_PIN_LEAK", nullptr);
    runtime.ReleaseGeneration(leaseLeak);
    runtime.PollLeakDiagnostics(true, 0.0, 2);
    const plUInt32 uiOverdue = runtime.PollLeakDiagnostics(true, 0.0, 2);
    PL_SUCCEED_OR_RETURN(Require(uiOverdue >= 1, "Intentional GCHandle leak detected after 2 sweeps"));
    bool bSawLeakWarn = false;
    for (const plScriptReloadReport& r : reports)
    {
      if (r.m_sCode == "C-LEAK-WARN")
        bSawLeakWarn = true;
    }
    PL_SUCCEED_OR_RETURN(Require(bSawLeakWarn, "C-LEAK-WARN emitted through plScriptReloadReports::s_Events"));

    plLog::Success("PASS: CoreCLR lifecycle ordering, C-HOOK-LOAD rollback, 100 Play-mode static-cleanup cycles, and C-LEAK-WARN diagnostics.");
    return PL_SUCCESS;
  }
}

class plCSharpRuntimeTests : public plApplication
{
public:
  plCSharpRuntimeTests() : plApplication("CSharpRuntimeTests") {}
  plResult BeforeCoreSystemsStartup() override
  {
    plStartup::AddApplicationTag("testframework");
    plStartup::AddApplicationTag("editorengineprocess");
    plGlobalLog::AddLogWriter(plLogWriter::Console::LogMessageHandler);
    return plApplication::BeforeCoreSystemsStartup();
  }
  Execution Run() override
  {
    SetReturnCode(Test().Succeeded() ? 0 : 1);
    return Execution::Quit;
  }
  plResult Test()
  {
    PL_SUCCEED_OR_RETURN(TestHandleRegistry());
    PL_SUCCEED_OR_RETURN(MeasureEngineCalls());
    PL_SUCCEED_OR_RETURN(TestTextArguments());
    PL_SUCCEED_OR_RETURN(TestSceneApi());
    PL_SUCCEED_OR_RETURN(TestSaveFromWorkerThread());

    // The fixture-free checks above can run alone with -registryOnly.
    if (plCommandLineUtils::GetGlobalInstance()->GetBoolOption("-registryOnly"))
      return PL_SUCCESS;

    if (plCommandLineUtils::GetGlobalInstance()->GetBoolOption("-lifecycleOnly"))
    {
      plCSharpHost host;
      auto& runtime = plCSharpProjectRuntime::GetSingleton();
      runtime.StartupLifecycleSubscriptions();
      PL_SCOPE_EXIT(runtime.ShutdownLifecycleSubscriptions(););
      return TestCoreClrLifecycle(runtime);
    }

    const plString root = plCommandLineUtils::GetGlobalInstance()->GetStringOption("-fixture");
    PL_SUCCEED_OR_RETURN(Require(!root.IsEmpty(), "Specify the managed BrickBreaker fixture with -fixture"));
    plCSharpHost host;
    PL_SUCCEED_OR_RETURN(Require(!host.IsInitialized(), "Host starts lazily"));
    PL_SUCCEED_OR_RETURN(host.RunM0StressTest(10));
    const plCSharpManagedApiV1* api = host.GetManagedApi();
    auto& runtime = plCSharpProjectRuntime::GetSingleton();
    runtime.StartupLifecycleSubscriptions();
    PL_SCOPE_EXIT(runtime.ShutdownLifecycleSubscriptions(););
    plCSharpGenerationLease original, second, skipped, replacement;
    plUInt64 oldInstance = 0, newInstance = 0;
    PL_SCOPE_EXIT(
      if (oldInstance != 0) api->m_DestroyInstance(oldInstance);
      if (newInstance != 0) api->m_DestroyInstance(newInstance);
      runtime.ReleaseGeneration(original); runtime.ReleaseGeneration(second);
      runtime.ReleaseGeneration(skipped); runtime.ReleaseGeneration(replacement););
    plString descriptor;
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(root, "/r0/BrickBreaker.dll"), {}, original, descriptor));
    plCSharpInstanceCreateDesc create;
    create.m_uiGeneration = original.m_uiGeneration;
    create.m_uiTypeId = 0xE542A7983BCDBEEBULL;
    PL_SUCCEED_OR_RETURN(Require(api->m_CreateInstance(&create, &oldInstance) == plCSharpStatus::Success, "Create BrickBreaker native-host instance"));
    void* statePointer = nullptr;
    PL_SUCCEED_OR_RETURN(Require(api->m_QueryExtension(Span("Plasma.ReloadState"), 1, &statePointer) == plCSharpStatus::Success, "Reload-state extension"));
    const auto* stateApi = static_cast<const plCSharpManagedReloadStateApiV1*>(statePointer);
    auto activate = [api](plUInt64 instance) -> plResult {
      plCSharpValue result;
      const auto status = api->m_InvokeMethod(instance, plComponent_ScriptBaseClassFunctions::OnActivated, nullptr, 0, &result);
      api->m_ReleaseValue(&result);
      return Require(status == plCSharpStatus::Success, "Invoke generated lifecycle delegate");
    };
    plString state;
    PL_SUCCEED_OR_RETURN(activate(oldInstance));
    PL_SUCCEED_OR_RETURN(Capture(api, stateApi, oldInstance, state));
    PL_SUCCEED_OR_RETURN(CheckAccumulator(state, 1));
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(root, "/r2/BrickBreaker.dll"), {}, second, descriptor));
    PL_SUCCEED_OR_RETURN(Require(second.m_uiGeneration == original.m_uiGeneration, "Native runtime retained the live generation"));
    PL_SUCCEED_OR_RETURN(activate(oldInstance));
    PL_SUCCEED_OR_RETURN(Capture(api, stateApi, oldInstance, state));
    PL_SUCCEED_OR_RETURN(CheckAccumulator(state, 3));
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(root, "/r13/BrickBreaker.dll"), {}, skipped, descriptor));
    PL_SUCCEED_OR_RETURN(Require(skipped.m_uiGeneration == original.m_uiGeneration, "Skipped imports apply ordered deltas"));
    PL_SUCCEED_OR_RETURN(activate(oldInstance));
    PL_SUCCEED_OR_RETURN(Capture(api, stateApi, oldInstance, state));
    PL_SUCCEED_OR_RETURN(CheckAccumulator(state, 16));
    PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(root, "/r23/BrickBreaker.dll"), {}, replacement, descriptor));
    PL_SUCCEED_OR_RETURN(Require(replacement.m_uiGeneration != original.m_uiGeneration, "Structural edit loaded a full replacement"));
    create.m_uiGeneration = replacement.m_uiGeneration;
    PL_SUCCEED_OR_RETURN(Require(api->m_CreateInstance(&create, &newInstance) == plCSharpStatus::Success, "Create replacement"));
    PL_SUCCEED_OR_RETURN(Require(stateApi->m_Restore(newInstance, Span(state)) == plCSharpStatus::Success, "Restore full-reload private state"));
    plString restored;
    PL_SUCCEED_OR_RETURN(Capture(api, stateApi, newInstance, restored));
    PL_SUCCEED_OR_RETURN(Require(restored == state, "Full replacement retained gameplay state"));
    {
      // Exercise the real native script-instance adapter, including an optional Initialize
      // override and a serialized parameter still using its previous name.
      plWorldDesc worldDesc("CSharp reload migration");
      plWorld world(worldDesc);
      PL_LOCK(world.GetWriteMarker());
      plGameObject* owner = nullptr;
      plGameObjectDesc objectDesc;
      objectDesc.m_sName.Assign("Reload owner");
      world.CreateObject(objectDesc, owner);
      plScriptComponent* component = nullptr;
      plScriptComponent::CreateComponent(owner, component);
      plCSharpGenerationLease adapterLease;
      PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(root, "/r23/BrickBreaker.dll"), {}, adapterLease, descriptor));
      plSharedPtr<plCSharpClassData> classData = PL_DEFAULT_NEW(plCSharpClassData);
      classData->m_pGeneration = PL_DEFAULT_NEW(plCSharpGenerationContext, std::move(adapterLease));
      classData->m_uiTypeId = create.m_uiTypeId;
      classData->m_sManagedName = "Game.Scripts.BrickBreaker";
      auto& field = classData->m_Fields.ExpandAndGetRef();
      field.m_sName.Assign("RunMechanicsChecks");
      field.m_sManagedType = "System.Boolean";
      const char* identity = "pl-csharp/field/v1:Game.Scripts.BrickBreaker|RunMechanicsChecks";
      field.m_uiId = 14695981039346656037ULL;
      for (const char* ch = identity; *ch; ++ch) { field.m_uiId ^= static_cast<plUInt8>(*ch); field.m_uiId *= 1099511628211ULL; }
      field.m_FormerNames.ExpandAndGetRef().Assign("OldRunChecks");
      plCSharpInstance adapter(*component, &world, classData);
      PL_SUCCEED_OR_RETURN(Require(adapter.IsValid(), "Create native script adapter"));
      plArrayMap<plHashedString, plVariant> parameters, reloadState;
      plHashedString oldName; oldName.Assign("OldRunChecks");
      parameters.Insert(oldName, true);
      plHashedString stateName; stateName.Assign("__PlasmaReloadStateJson");
      reloadState.Insert(stateName, state);
      PL_SUCCEED_OR_RETURN(adapter.PrepareForReload(parameters, reloadState));
      PL_SUCCEED_OR_RETURN(Require(adapter.GetInstanceVariable(field.m_sName).Get<bool>(), "Former inspector name restored its current field"));
      parameters.Insert(field.m_sName, false);
      PL_SUCCEED_OR_RETURN(adapter.PrepareForReload(parameters, reloadState));
      PL_SUCCEED_OR_RETURN(Require(!adapter.GetInstanceVariable(field.m_sName).Get<bool>(), "Explicit current-name override wins over a former name"));
      plArrayMap<plHashedString, plVariant> captured;
      adapter.GetInstanceVariables(captured);
      const plUInt32 stateIndex = captured.Find(stateName);
      PL_SUCCEED_OR_RETURN(Require(stateIndex != plInvalidIndex && captured.GetValue(stateIndex).Get<plString>() == state, "Native adapter migrated exact private gameplay state"));
    }
    {
      // Identical gameplay PE/MVID must never allow an update to reuse stale dependencies.
      const plStringBuilder sourceRoot(root, "/r23");
      const plStringBuilder changedRoot(root, "/dependency-change");
      PL_SUCCEED_OR_RETURN(plOSFile::CopyFolder(sourceRoot, changedRoot));
      const plStringBuilder bindingFile(changedRoot, "/Plasma.ProjectBindings.dll");
      plOSFile changedBinding;
      PL_SUCCEED_OR_RETURN(changedBinding.Open(bindingFile, plFileOpenMode::Append));
      const plUInt8 padding = 0; // Valid PE overlay; only dependency bytes change.
      PL_SUCCEED_OR_RETURN(changedBinding.Write(&padding, sizeof(padding)));
      changedBinding.Close();
      plCSharpGenerationLease dependencyLease;
      PL_SCOPE_EXIT(runtime.ReleaseGeneration(dependencyLease));
      PL_SUCCEED_OR_RETURN(runtime.AcquireGeneration(plStringBuilder(changedRoot, "/BrickBreaker.dll"), {}, dependencyLease, descriptor));
      PL_SUCCEED_OR_RETURN(Require(dependencyLease.m_uiGeneration != replacement.m_uiGeneration, "Dependency-only edit required a full generation"));
    }
    const plUInt64 previousGeneration = original.m_uiGeneration;
    api->m_DestroyInstance(oldInstance); oldInstance = 0;
    runtime.ReleaseGeneration(original); runtime.ReleaseGeneration(second);
    plCSharpBuffer manifest;
    PL_SUCCEED_OR_RETURN(Require(api->m_GetGenerationDescriptor(previousGeneration, &manifest) == plCSharpStatus::Success, "Previous-key leases retain ownership"));
    api->m_FreeBuffer(&manifest);
    runtime.ReleaseGeneration(skipped);
    PL_SUCCEED_OR_RETURN(Require(api->m_GetGenerationDescriptor(previousGeneration, &manifest) == plCSharpStatus::GenerationNotFound, "Last lease retired its context"));
    api->m_DestroyInstance(newInstance); newInstance = 0;
    runtime.ReleaseGeneration(replacement);
    PL_SUCCEED_OR_RETURN(TestCoreClrLifecycle(runtime));
    plLog::Success("PASS: native .NET host, 10 M0 cycles, in-place updates, skipped imports, full reload state migration, generation lease retirement, and CoreCLR lifecycle.");
    return PL_SUCCESS;
  }
};

PL_CONSOLEAPP_ENTRY_POINT(plCSharpRuntimeTests);
