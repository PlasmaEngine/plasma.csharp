using System.Reflection;
using System.Text.Json;

namespace Plasma;

/// <summary>Sends and posts messages to game objects and components.</summary>
/// <remarks>
/// Generated engine messages go to the engine directly and allocate nothing. A message type the generator
/// could not make typed, and a C# <see cref="PlasmaMessageAttribute"/> message, is sent as before; those
/// can be sent but not posted.
/// </remarks>
public static class WorldMessages
{
    /// <summary>Delivers the message to the object's components now.</summary>
    public static void SendMessage<T>(this GameObject target, in T message)
        =>
        Send(target.Native, default, message, NativeMessageSender.RoutingDirect);

    /// <summary>Delivers the message to the object's components and to all of its children, now.</summary>
    public static void SendMessageRecursive<T>(this GameObject target, in T message)
        =>
        Send(target.Native, default, message, NativeMessageSender.RoutingRecursive);

    /// <summary>Delivers an event message to the nearest handler at or above the object, now.</summary>
    public static void SendEventMessage<T>(
        this GameObject target,
        in T message,
        Component sender)
        =>
        Send(target.Native, sender.Native, message, NativeMessageSender.RoutingEvent);

    /// <summary>Delivers the message to one component now.</summary>
    public static void SendMessage<T>(this Component target, in T message)
        =>
        Send(target.Native, default, message, NativeMessageSender.RoutingDirect);

    /// <summary>Queues the message for the object's components, after <paramref name="delay"/>.</summary>
    public static void PostMessage<T>(this GameObject target, in T message, Time delay = default, MessageQueue queue = MessageQueue.NextFrame)
        =>
        Post(target.Native, default, message, NativeMessageSender.RoutingDirect, delay, queue);

    /// <summary>Queues the message for the object, its components and all of its children.</summary>
    public static void PostMessageRecursive<T>(this GameObject target, in T message, Time delay = default, MessageQueue queue = MessageQueue.NextFrame)
        =>
        Post(target.Native, default, message, NativeMessageSender.RoutingRecursive, delay, queue);

    /// <summary>Queues an event message for the nearest handler at or above the object.</summary>
    public static void PostEventMessage<T>(this GameObject target, in T message, Component sender, Time delay = default, MessageQueue queue = MessageQueue.NextFrame)
        =>
        Post(target.Native, sender.Native, message, NativeMessageSender.RoutingEvent, delay, queue);

    /// <summary>Queues the message for one component, after <paramref name="delay"/>.</summary>
    public static void PostMessage<T>(this Component target, in T message, Time delay = default, MessageQueue queue = MessageQueue.NextFrame)
        =>
        Post(target.Native, default, message, NativeMessageSender.RoutingDirect, delay, queue);

    private static void Post<T>(NativeObject target, NativeObject sender, in T message, uint routing, Time delay, MessageQueue queue)
    {
        if (message is null)
            throw new ArgumentNullException(nameof(message));

        if (!NativeMessageSender.IsTyped<T>())
        {
            throw new NotSupportedException(
                $"'{typeof(T)}' can be sent but not posted: only generated engine messages with typed properties can be queued.");
        }

        NativeMessageSender.Send(message, target, sender, routing, Math.Max(delay.Seconds, 0.0), queue);
    }

    private static void Send<T>(
        NativeObject target,
        NativeObject sender,
        in T message,
        uint routing)
    {
        Type messageType = typeof(T);
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        // A host without the scene table (an older plugin build) still has the JSON path for objects.
        if (NativeMessageSender.IsTyped<T>() && (target.Kind != NativeObjectKind.GameObject || SceneApi.IsAvailable))
        {
            NativeMessageSender.Send(message, target, sender, routing, NativeMessageSender.SendNow, MessageQueue.NextFrame);
            return;
        }

        if (target.Kind != NativeObjectKind.GameObject)
        {
            throw new NotSupportedException(
                $"'{messageType}' can only be sent to game objects: only generated engine messages with typed properties reach a single component.");
        }

        if (messageType.GetCustomAttribute<GeneratedMessageAttribute>() is
            GeneratedMessageAttribute generated)
        {
            // Per-call options + resolver: JsonSerializerOptions.Default caches JsonTypeInfo for the life of the
            // process in the default ALC, which would pin a collectible script generation carrying T.
            string payload = JsonSerializer.Serialize(
                message,
                new JsonSerializerOptions
                {
                    TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
                });
            ThrowIfFailed(
                NativeBridge.SendMessage(
                    target,
                    sender,
                    generated.NativeTypeName,
                    payload,
                    routing),
                generated.NativeTypeName);
            return;
        }

        if (messageType.GetCustomAttribute<PlasmaMessageAttribute>() is null)
        {
            throw new ArgumentException(
                $"'{messageType}' is neither a generated native message nor marked [PlasmaMessage].",
                nameof(message));
        }

        ulong token = ManagedMessageRegistry.Register(message!);
        try
        {
            ThrowIfFailed(
                NativeBridge.SendManagedMessage(
                    target,
                    sender,
                    StableId.CustomMessage(messageType),
                    token,
                    routing),
                messageType.FullName ?? messageType.Name);
        }
        finally
        {
            ManagedMessageRegistry.Release(token);
        }
    }

    private static void ThrowIfFailed(NativeCallStatus status, string messageName)
    {
        if (status != NativeCallStatus.Success)
        {
            throw new PlasmaException(
                $"Sending Plasma message '{messageName}' failed with status {status}.",
                (int)status);
        }
    }
}
