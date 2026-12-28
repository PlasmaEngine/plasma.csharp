#include <CSharpPlugin/CSharpPluginPCH.h>
#include <CSharpPlugin/Runtime/CSharpObjectRegistry.h>
#include <Core/GameApplication/GameApplicationBase.h>
#include <Core/Scripting/ScriptComponent.h>
#include <Core/World/World.h>
#include <Foundation/Communication/GlobalEvent.h>
#include <Foundation/IO/JSONReader.h>
#include <Foundation/IO/JSONWriter.h>
#include <Foundation/Threading/AtomicInteger.h>
#include <Foundation/Threading/Lock.h>
#include <Foundation/Threading/Mutex.h>
#include <Foundation/Threading/ThreadUtils.h>
#include <Foundation/Utilities/ConversionUtils.h>
#include <GameEngine/GameApplication/GameApplication.h>
#include <GameEngine/GameState/GameState.h>
#include <GameEngine/SaveGame/Implementation/SaveGameWire.h>
#include <GameEngine/SaveGame/SaveGame.h>

namespace
{
  class ScriptSaveAdapter final : public plPersistenceAdapter
  {
  public:
    plString schema;
    plUInt32 version = 1;
    plDynamicArray<plString> fields;
    plStringView GetSchema() const override { return schema; }
    plUInt32 GetVersion() const override { return version; }
    plResult Capture(const plGameObject& object,
      plAbstractObjectNode& node) const override
    {
      plHybridArray<const plScriptComponent*, 2> scripts;
      object.TryGetComponentsOfBaseType(scripts);
      if (scripts.GetCount() != 1)
        return PL_FAILURE;
      for (const auto& field : fields)
      {
        plHashedString key;
        key.Assign(field);
        auto value = scripts[0]->GetScriptVariable(key);
        if (!value.IsValid())
          return PL_FAILURE;
        node.AddProperty(field, value);
      }
      return PL_SUCCESS;
    }
    plResult Validate(const plAbstractObjectNode& node) const override
    {
      for (const auto& field : fields)
        if (!node.FindProperty(field))
          return PL_FAILURE;
      return PL_SUCCESS;
    }
    plResult Restore(plGameObject& object,
      const plAbstractObjectNode& node) const override
    {
      plHybridArray<plScriptComponent*, 2> scripts;
      object.TryGetComponentsOfBaseType(scripts);
      if (scripts.GetCount() != 1 || !scripts[0]->GetScriptInstance())
        return PL_FAILURE;
      for (const auto& field : fields)
      {
        plHashedString key;
        key.Assign(field);
        const auto& value = node.FindProperty(field)->m_Value;
        scripts[0]->SetScriptVariable(key, value);
        if (scripts[0]->GetScriptVariable(key) != value)
          return PL_FAILURE;
      }
      return PL_SUCCESS;
    }
  };
  struct ManagedSaveJob
  {
    plSaveGame::Operation operation;
    plUniquePtr<plSaveGameRestore> restore;
    plString output;
    plWorld* queuedWorld = nullptr;
    plWorld* sourceWorld = nullptr;
    bool loadWorld = false;
    plString contentVersion;
  };
  struct ManagedSaveSession
  {
    plSharedPtr<plSaveGame> service;
    plGameState* owner = nullptr;
    plMap<plUInt64, plUniquePtr<ManagedSaveJob>> jobs;
  };
  // Only the main thread touches the sessions: the engine's save service has no locks and updates there.
  plMap<plUInt64, plUniquePtr<ManagedSaveSession>> s_SaveSessions;

  /// A call that a script made on another thread. A world updates in a job, so this is the usual case.
  struct QueuedCall
  {
    enum class Type
    {
      Open,
      Request,
      Cancel,
      Close
    };
    Type type = Type::Open;
    plUInt64 session = 0;
    plUInt64 job = 0;
    plWorld* world = nullptr;
    plString project;
    plDynamicArray<plUInt8> json;
  };
  struct FinishedJob
  {
    plUInt64 session = 0;
    plString output;
  };
  /// What the threads share.
  struct SharedState
  {
    plMutex mutex;
    plDynamicArray<QueuedCall> calls;
    plMap<plUInt64, FinishedJob> finished;
    plMap<plUInt64, plSaveGameError> failedSessions;
    plUInt64 nextSession = 1;
    plUInt64 nextJob = 1;
  };
  SharedState s_Shared;

  /// Whether the call can run right away. Calls for a session stay in order, so one that is queued holds back the rest.
  /// Expects the lock.
  bool CanRunNow(plUInt64 session)
  {
    if (!plThreadUtils::IsMainThread())
      return false;
    for (const auto& call : s_Shared.calls)
      if (call.session == session)
        return false;
    return true;
  }
  plGameState* ActiveGameState()
  {
    auto* app = plGameApplicationBase::GetGameApplicationBaseInstance();
    return app ? plDynamicCast<plGameState*>(app->GetActiveGameState())
               : nullptr;
  }
  ManagedSaveSession* Session(plUInt64 id)
  {
    auto it = s_SaveSessions.Find(id);
    if (!it.IsValid())
      return nullptr;
    auto* session = it.Value().Borrow();
    if (session->owner)
    {
      auto* active = ActiveGameState();
      if (active != session->owner ||
          &active->GetSaveGame() != session->service.Borrow())
        return nullptr;
    }
    return session;
  }
  plString Text(const plVariantDictionary& d, plStringView key)
  {
    const auto* p = d.GetValue(key);
    return p && p->IsA<plString>() ? p->Get<plString>() : plString();
  }
  bool Id(const plVariantDictionary& d, plStringView key, plUuid& id,
    bool optional = false)
  {
    const auto text = Text(d, key);
    if (optional && text.IsEmpty())
      return true;
    if (text.GetElementCount() != 36)
      return false;
    const char* chars = text.GetData();
    for (plUInt32 i = 0; i < 36; ++i)
    {
      if (i == 8 || i == 13 || i == 18 || i == 23)
      {
        if (chars[i] != '-')
          return false;
      }
      else if (!((chars[i] >= '0' && chars[i] <= '9') ||
                 (chars[i] >= 'a' && chars[i] <= 'f') ||
                 (chars[i] >= 'A' && chars[i] <= 'F')))
        return false;
    }
    plStringBuilder engineFormat("{ ", text, " }");
    return plConversionUtils::TryConvertStringToUuid(engineFormat, id);
  }
  void IdJson(plStandardJSONWriter& writer, plStringView name, const plUuid& id)
  {
    plStringBuilder s;
    plConversionUtils::ToString(id, s);
    writer.AddVariableString(name, s.GetView().GetSubString(2, 36));
  }
  void MetadataJson(plStandardJSONWriter& w, const plSaveGameMetadata& m)
  {
    w.BeginObject();
    IdJson(w, "profile", m.m_Profile);
    IdJson(w, "slot", m.m_Slot);
    IdJson(w, "revision", m.m_Revision);
    w.AddVariableString("name", m.m_sDisplayName);
    w.AddVariableString("scene", m.m_sScene);
    w.AddVariableString("project", m.m_sProject);
    w.AddVariableString("contentVersion", m.m_sContentVersion);
    w.AddVariableUInt32("kind", static_cast<plUInt32>(m.m_Kind));
    w.AddVariableInt64("utcMicroseconds", m.m_iUtcMicroseconds);
    w.AddVariableDouble("playTimeSeconds", m.m_fPlayTimeSeconds);
    w.EndObject();
  }
  /// Expects the lock.
  void ForgetSession(plUInt64 session)
  {
    s_Shared.failedSessions.Remove(session);
    for (auto it = s_Shared.finished.GetIterator(); it.IsValid();)
    {
      if (it.Value().session == session)
        it = s_Shared.finished.Remove(it);
      else
        ++it;
    }
  }
  plString ErrorJson(plSaveGameError error)
  {
    plStringBuilder s;
    s.SetFormat("{\"status\":{0}}", static_cast<plUInt32>(error));
    return s;
  }
  void StoreResult(plUInt64 session, plUInt64 job, plStringView output)
  {
    PL_LOCK(s_Shared.mutex);
    auto& finished = s_Shared.finished[job];
    finished.session = session;
    finished.output = output;
  }

  plSaveGameError OpenNow(plUInt64 id, plStringView project)
  {
    plUniquePtr<ManagedSaveSession> session = PL_DEFAULT_NEW(ManagedSaveSession);
    session->owner = ActiveGameState();
    if (session->owner)
      session->service = plSharedPtr<plSaveGame>(
        &session->owner->GetSaveGame(), plFoundation::GetDefaultAllocator());
    else
      session->service = PL_DEFAULT_NEW(plSaveGame);
    // The active game state's service belongs to the project of the game settings.
    plString settingsProject;
    if (project.IsEmpty() && session->owner)
    {
      if (auto* app = plGameApplication::GetGameApplicationInstance())
        settingsProject = app->GetGameSettings().GetProjectName();
      project = settingsProject;
    }
    auto result = plSaveGameError::Success;
    if (session->service->IsInitialized())
    {
      if (!project.IsEmpty() &&
          !session->service->GetProjectName().IsEqual_NoCase(project))
        result = plSaveGameError::Conflict;
    }
    else
      result = session->service->Initialize(project);
    if (result == plSaveGameError::Success)
      s_SaveSessions.Insert(id, std::move(session));
    return result;
  }
  void CloseNow(plUInt64 id)
  {
    auto it = s_SaveSessions.Find(id);
    if (!it.IsValid())
      return;
    for (auto job = it.Value()->jobs.GetIterator(); job.IsValid(); ++job)
    {
      job.Value()->operation->Cancel();
      if (job.Value()->restore)
        job.Value()->restore->Cancel();
    }
    s_SaveSessions.Remove(id);
  }
  /// Starts the job, or registers a script schema, which needs no job. 'world' is the world of the script that asked.
  plSaveGameError RequestNow(plUInt64 id, plUInt64 jobId, plArrayPtr<const plUInt8> json, plWorld* world)
  {
    auto* session = Session(id);
    if (!session)
      return plSaveGameError::InvalidArgument;
    plRawMemoryStreamReader stream(json.GetPtr(), json.GetCount());
    plJSONReader reader;
    if (reader.Parse(stream).Failed() ||
        reader.GetTopLevelElementType() != plJSONReader::ElementType::Dictionary)
      return plSaveGameError::InvalidArgument;
    const auto& d = reader.GetTopLevelObject();
    const auto command = Text(d, "command");
    if (command == "registerScript")
    {
      if (!session->jobs.IsEmpty())
        return plSaveGameError::Busy;
      plUniquePtr<ScriptSaveAdapter> adapter = PL_DEFAULT_NEW(ScriptSaveAdapter);
      adapter->schema = Text(d, "schema");
      const auto* version = d.GetValue("version");
      const auto* fields = d.GetValue("fields");
      if (!version || !version->CanConvertTo<plUInt32>() || !fields ||
          !fields->IsA<plVariantArray>())
        return plSaveGameError::InvalidArgument;
      adapter->version = version->ConvertTo<plUInt32>();
      for (const auto& field : fields->Get<plVariantArray>())
      {
        if (!field.IsA<plString>() || field.Get<plString>().IsEmpty() ||
            field.Get<plString>() == "Object")
          return plSaveGameError::InvalidArgument;
        adapter->fields.PushBack(field.Get<plString>());
      }
      if (session->service->RegisterOwnedAdapter(std::move(adapter)).Failed())
        return plSaveGameError::InvalidArgument;
      return plSaveGameError::Success;
    }
    if (session->jobs.GetCount() >= 32)
      return plSaveGameError::Busy;
    plUuid profile, slot, expected;
    if (!Id(d, "profile", profile, command == "profiles") ||
        !Id(d, "slot", slot, true) || !Id(d, "expectedRevision", expected, true))
      return plSaveGameError::InvalidArgument;
    plUniquePtr<ManagedSaveJob> job = PL_DEFAULT_NEW(ManagedSaveJob);
    if (command == "save" || command == "checkpoint")
    {
      if (!world)
        return plSaveGameError::InvalidArgument;
      plSaveGameMetadata m;
      m.m_Profile = profile;
      m.m_Slot = slot;
      m.m_sDisplayName = Text(d, "name");
      m.m_sScene = Text(d, "scene");
      m.m_sContentVersion = Text(d, "contentVersion");
      m.m_sCheckpoint = Text(d, "checkpoint");
      if (m.m_sScene.IsEmpty())
        return plSaveGameError::InvalidArgument;
      if (const auto* time = d.GetValue("playTimeSeconds"))
        m.m_fPlayTimeSeconds = time->ConvertTo<double>();
      if (command == "checkpoint")
      {
        const auto* index = d.GetValue("ringIndex");
        if (!index || !index->CanConvertTo<plUInt32>())
          return plSaveGameError::InvalidArgument;
        job->operation = session->service->RequestCheckpoint(
          *world, m, index->ConvertTo<plUInt32>(), expected);
      }
      else
      {
        plDynamicArray<plUInt8> thumbnail;
        const auto hex = Text(d, "thumbnailHex");
        if (hex.GetElementCount() > 2 * plSaveGameStorage::MaxThumbnailBytes ||
            hex.GetElementCount() % 2 != 0)
          return plSaveGameError::InvalidArgument;
        auto digit = [](char c) -> plInt32 {
          if (c >= '0' && c <= '9')
            return c - '0';
          if (c >= 'A' && c <= 'F')
            return c - 'A' + 10;
          if (c >= 'a' && c <= 'f')
            return c - 'a' + 10;
          return -1;
        };
        for (plUInt32 i = 0; i < hex.GetElementCount(); i += 2)
        {
          const auto a = digit(hex.GetData()[i]), b = digit(hex.GetData()[i + 1]);
          if (a < 0 || b < 0)
            return plSaveGameError::InvalidArgument;
          thumbnail.PushBack(static_cast<plUInt8>(a * 16 + b));
        }
        job->operation = session->service->Save(*world, m, expected, thumbnail);
      }
    }
    else if (command == "load")
    {
      job->operation = session->service->Load(profile, slot);
      job->loadWorld = slot.IsValid();
      job->sourceWorld = world;
      job->contentVersion = Text(d, "contentVersion");
    }
    else if (command == "metadata")
      job->operation = session->service->ReadMetadata(profile, slot);
    else if (command == "thumbnail")
      job->operation = session->service->ReadThumbnail(profile, slot);
    else if (command == "list")
      job->operation = session->service->EnumerateSlots(profile);
    else if (command == "profiles")
      job->operation = session->service->EnumerateProfiles();
    else if (command == "delete")
      job->operation = session->service->DeleteSlot(profile, slot, expected);
    else if (command == "saveProfile")
    {
      plAbstractObjectGraph graph;
      auto* node =
        graph.AddNode(plUuid::MakeStableUuidFromString("ManagedProfile"),
          "plSaveManagedProfile", 1, "Profile");
      node->AddProperty("Json", Text(d, "profileJson"));
      job->operation = session->service->SaveProfile(profile, Text(d, "name"),
        graph, expected);
    }
    else
      return plSaveGameError::InvalidArgument;
    session->jobs.Insert(jobId, std::move(job));
    return plSaveGameError::Success;
  }
  void CancelNow(plUInt64 id, plUInt64 operation)
  {
    if (auto* session = Session(id))
    {
      auto it = session->jobs.Find(operation);
      if (!it.IsValid())
        return;
      if (it.Value()->queuedWorld)
        return; // Publication has already been scheduled.
      it.Value()->operation->Cancel();
      if (it.Value()->restore)
        it.Value()->restore->Cancel();
    }
  }
  /// Advances the job. Returns false while it runs, and its result once it is done.
  bool PollNow(plUInt64 id, plUInt64 operation, plString& out_output)
  {
    auto* session = Session(id);
    if (!session)
    {
      out_output = ErrorJson(plSaveGameError::Cancelled);
      return true;
    }
    // Native callbacks may dispose a managed client or replace the game state.
    // Keep the service alive, then reacquire the session before borrowing its jobs.
    auto service = session->service;
    service->Update();
    session = Session(id);
    if (!session)
    {
      out_output = ErrorJson(plSaveGameError::Cancelled);
      return true;
    }
    auto it = session->jobs.Find(operation);
    if (!it.IsValid())
    {
      out_output = ErrorJson(plSaveGameError::NotFound);
      return true;
    }
    auto& job = *it.Value();
    if (!job.operation->IsFinished())
      return false;
    auto result = job.operation->GetResult();
    if (job.loadWorld && result == plSaveGameError::Success &&
        job.output.IsEmpty())
    {
      if (!job.restore)
        job.restore = PL_DEFAULT_NEW(plSaveGameRestore, *session->service,
          job.operation, job.contentVersion);
      job.restore->Tick();
      if (!job.restore->IsFinished())
        return false;
      result = job.restore->GetResult();
      if (result == plSaveGameError::Success)
      {
        auto* app = plGameApplicationBase::GetGameApplicationBaseInstance();
        auto* state =
          app ? plDynamicCast<plGameState*>(app->GetActiveGameState())
              : nullptr;
        if (!state)
          result = plSaveGameError::MissingContent;
        else if (!job.queuedWorld && state->GetMainWorld() != job.sourceWorld)
          result = plSaveGameError::Cancelled;
        else if (!job.queuedWorld)
        {
          auto world = job.restore->TakeWorld();
          job.queuedWorld = world.Borrow();
          if (state->QueueSavedWorld(std::move(world)).Succeeded())
            return false;
          job.queuedWorld = nullptr;
          result = plSaveGameError::Busy;
        }
        else if (state->GetMainWorld() != job.queuedWorld)
          return false;
      }
    }
    if (job.output.IsEmpty())
    {
      plSaveGameWire::Writer bytes;
      plStandardJSONWriter writer;
      writer.SetOutputStream(&bytes);
      writer.BeginObject();
      writer.AddVariableUInt32("status", static_cast<plUInt32>(result));
      // Only a save sets the revision of its operation; the other jobs read it with the metadata.
      const plUuid& revision = job.operation->GetRevision();
      IdJson(writer, "revision", revision.IsValid() ? revision : job.operation->GetDocument().m_Metadata.m_Revision);
      writer.BeginArray("entries");
      for (const auto& m : job.operation->GetEntries())
        MetadataJson(writer, m);
      writer.EndArray();
      writer.BeginArray("metadata");
      MetadataJson(writer, job.operation->GetDocument().m_Metadata);
      writer.EndArray();
      const auto* node =
        job.operation->GetDocument().m_State.GetNodeByName("Profile");
      if (node && node->FindProperty("Json") &&
          node->FindProperty("Json")->m_Value.IsA<plString>())
        writer.AddVariableString(
          "profileJson", node->FindProperty("Json")->m_Value.Get<plString>());
      writer.BeginArray("thumbnail");
      for (auto byte : job.operation->GetDocument().m_ThumbnailPng)
        writer.WriteUInt32(byte);
      writer.EndArray();
      writer.EndObject();
      job.output =
        plStringView(reinterpret_cast<const char*>(bytes.m_Data.GetData()),
          bytes.m_Data.GetCount());
    }
    out_output = job.output;
    session->jobs.Remove(it);
    return true;
  }

  /// Runs the calls that scripts made on other threads, then advances every job, because their scripts cannot do so there.
  void RunQueuedCalls()
  {
    plDynamicArray<QueuedCall> calls;
    {
      PL_LOCK(s_Shared.mutex);
      calls.Swap(s_Shared.calls);
    }
    for (const auto& call : calls)
    {
      switch (call.type)
      {
        case QueuedCall::Type::Open:
        {
          const auto result = OpenNow(call.session, call.project);
          if (result != plSaveGameError::Success)
          {
            plLog::Error("C# SaveGame: the save service of project '{0}' could not be opened: {1}.", call.project, plSaveGameStorage::GetErrorName(result));
            PL_LOCK(s_Shared.mutex);
            s_Shared.failedSessions[call.session] = result;
          }
          break;
        }
        case QueuedCall::Type::Request:
        {
          plSaveGameError result = plSaveGameError::Success;
          {
            PL_LOCK(s_Shared.mutex);
            s_Shared.failedSessions.TryGetValue(call.session, result);
          }
          // The world can be gone since the call.
          bool bWorldExists = call.world == nullptr;
          for (plUInt32 i = 0; i < plWorld::GetWorldCount() && !bWorldExists; ++i)
            bWorldExists = plWorld::GetWorld(i) == call.world;
          if (result == plSaveGameError::Success)
            result = bWorldExists ? RequestNow(call.session, call.job, call.json, call.world) : plSaveGameError::Cancelled;
          if (result != plSaveGameError::Success)
          {
            if (call.job != 0)
              StoreResult(call.session, call.job, ErrorJson(result));
            else
              plLog::Error("C# SaveGame: a script schema could not be registered: {0}.", plSaveGameStorage::GetErrorName(result));
          }
          break;
        }
        case QueuedCall::Type::Cancel:
          CancelNow(call.session, call.job);
          break;
        case QueuedCall::Type::Close:
        {
          CloseNow(call.session);
          PL_LOCK(s_Shared.mutex);
          ForgetSession(call.session);
          break;
        }
      }
    }

    struct Running
    {
      plUInt64 session;
      plUInt64 job;
    };
    plHybridArray<Running, 16> running;
    for (auto session = s_SaveSessions.GetIterator(); session.IsValid(); ++session)
      for (auto job = session.Value()->jobs.GetIterator(); job.IsValid(); ++job)
        running.PushBack({session.Key(), job.Key()});
    for (const auto& r : running)
    {
      // a callback of an earlier job can have closed the session
      if (!s_SaveSessions.Contains(r.session))
        continue;
      plString output;
      if (PollNow(r.session, r.job, output))
        StoreResult(r.session, r.job, output);
    }
  }
} // namespace

// The start of a frame on the main thread: no world updates, so a save sees each world as its last update left it.
PL_ON_GLOBAL_EVENT(GameApp_BeginAppTick)
{
  PL_IGNORE_UNUSED(param0);
  PL_IGNORE_UNUSED(param1);
  PL_IGNORE_UNUSED(param2);
  PL_IGNORE_UNUSED(param3);
  RunQueuedCalls();
}

void plCSharpSaveGame_Shutdown()
{
  while (!s_SaveSessions.IsEmpty())
    CloseNow(s_SaveSessions.GetIterator().Key());
  s_SaveSessions.Clear();
  PL_LOCK(s_Shared.mutex);
  s_Shared.calls.Clear();
  s_Shared.calls.Compact();
  s_Shared.finished.Clear();
  s_Shared.failedSessions.Clear();
}

// The functions below can be called on any thread. Outside the main thread, a call waits for the next frame, and what would
// be its error becomes the result of the job.

extern "C" PL_CSHARPPLUGIN_DLL plUInt32
plSaveGameManagedOpen(const char* project, plUInt64* output)
{
  if (!project || !output)
    return static_cast<plUInt32>(plSaveGameError::InvalidArgument);
  plUInt64 id = 0;
  {
    PL_LOCK(s_Shared.mutex);
    id = s_Shared.nextSession++;
    if (!plThreadUtils::IsMainThread())
    {
      auto& call = s_Shared.calls.ExpandAndGetRef();
      call.type = QueuedCall::Type::Open;
      call.session = id;
      call.project = project;
      *output = id;
      return 0;
    }
  }
  const auto result = OpenNow(id, project);
  if (result == plSaveGameError::Success)
    *output = id;
  return static_cast<plUInt32>(result);
}
extern "C" PL_CSHARPPLUGIN_DLL void plSaveGameManagedClose(plUInt64 id)
{
  {
    PL_LOCK(s_Shared.mutex);
    if (!CanRunNow(id))
    {
      auto& call = s_Shared.calls.ExpandAndGetRef();
      call.type = QueuedCall::Type::Close;
      call.session = id;
      return;
    }
  }
  CloseNow(id);
  PL_LOCK(s_Shared.mutex);
  ForgetSession(id);
}
extern "C" PL_CSHARPPLUGIN_DLL plUInt32 plSaveGameManagedRequest(
  plUInt64 id, const plUInt8* json, plUInt32 length, plUInt32 registersScript, plUInt64* output)
{
  if (!json || length > 3 * 1024 * 1024 || !output)
    return static_cast<plUInt32>(plSaveGameError::InvalidArgument);
  plWorld* world = plCSharpExecutionScope::GetCurrentWorld();
  plUInt64 job = 0;
  {
    PL_LOCK(s_Shared.mutex);
    if (registersScript == 0)
      job = s_Shared.nextJob++;
    *output = job;
    if (!CanRunNow(id))
    {
      auto& call = s_Shared.calls.ExpandAndGetRef();
      call.type = QueuedCall::Type::Request;
      call.session = id;
      call.job = job;
      call.world = world;
      call.json = plMakeArrayPtr(json, length);
      return 0;
    }
  }
  return static_cast<plUInt32>(RequestNow(id, job, plMakeArrayPtr(json, length), world));
}
extern "C" PL_CSHARPPLUGIN_DLL void
plSaveGameManagedCancel(plUInt64 id, plUInt64 operation)
{
  {
    PL_LOCK(s_Shared.mutex);
    if (!CanRunNow(id))
    {
      auto& call = s_Shared.calls.ExpandAndGetRef();
      call.type = QueuedCall::Type::Cancel;
      call.session = id;
      call.job = operation;
      return;
    }
  }
  CancelNow(id, operation);
}
/// Returns Busy while the job runs. Once it is done, a call with a buffer of the required size takes the result.
extern "C" PL_CSHARPPLUGIN_DLL plUInt32
plSaveGameManagedPoll(plUInt64 id, plUInt64 operation, char* output,
  plUInt32 capacity, plUInt32* required)
{
  if (!required)
    return static_cast<plUInt32>(plSaveGameError::InvalidArgument);
  bool bPollNow = false;
  {
    PL_LOCK(s_Shared.mutex);
    bPollNow = !s_Shared.finished.Contains(operation) && CanRunNow(id);
  }
  plString result;
  if (bPollNow && PollNow(id, operation, result))
    StoreResult(id, operation, result);

  PL_LOCK(s_Shared.mutex);
  auto it = s_Shared.finished.Find(operation);
  if (!it.IsValid() || it.Value().session != id)
    return static_cast<plUInt32>(plSaveGameError::Busy);
  *required = it.Value().output.GetElementCount() + 1;
  if (!output || capacity < *required)
    return 0;
  plMemoryUtils::Copy(output, it.Value().output.GetData(), *required);
  s_Shared.finished.Remove(it);
  return 0;
}
