using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Plasma;

/// <summary>When a posted message is processed. Matches <c>plObjectMsgQueueType</c>.</summary>
public enum MessageQueue : uint
{
    /// <summary>After the asynchronous update phase of this frame.</summary>
    PostAsync = 0,
    /// <summary>After transforms were updated this frame.</summary>
    PostTransform = 1,
    /// <summary>At the start of the next frame. The default.</summary>
    NextFrame = 2,
    /// <summary>Once newly created components have been initialized.</summary>
    AfterInitialized = 3,
}

/// <summary>
/// Implemented by generated engine message types. Writes the message's properties straight into the
/// native call, so sending one allocates nothing. Not meant to be implemented by hand.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface INativeMessage
{
    /// <summary>The reflected engine type, e.g. <c>plMsgSetColor</c>.</summary>
    static abstract string NativeTypeName { get; }

    /// <summary>Writes every property that has a value to <paramref name="writer"/>.</summary>
    void WriteNative(ref MessageWriter writer);
}

/// <summary>
/// Collects (property id, value) pairs of one message for the native scene table. Values live in stack
/// memory of the sending method; longer strings fall back to a pinned array.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public unsafe ref struct MessageWriter
{
    /// <summary>Most properties one message can carry. Generated messages with more use the JSON path.</summary>
    public const int MaxProperties = 32;

    /// <summary>Stack bytes reserved for string and vector values.</summary>
    public const int ScratchBytes = 1024;

    private readonly Span<ulong> _ids;
    private readonly Span<NativeValue> _values;
    private readonly Span<byte> _scratch;
    private int _count;
    private int _scratchUsed;
    private List<byte[]>? _keepAlive;

    internal MessageWriter(Span<ulong> ids, Span<NativeValue> values, Span<byte> scratch)
    {
        _ids = ids;
        _values = values;
        _scratch = scratch;
        _count = 0;
        _scratchUsed = 0;
        _keepAlive = null;
    }

    internal readonly int Count => _count;
    internal readonly ReadOnlySpan<ulong> Ids => _ids[.._count];
    internal readonly ReadOnlySpan<NativeValue> Values => _values[.._count];
    internal readonly void KeepAlive() => GC.KeepAlive(_keepAlive);

    public void Bool(ulong propertyId, bool value) =>
        Add(propertyId, new NativeValue { Kind = NativeValueKind.Boolean, Payload0 = value ? 1UL : 0UL });

    public void Int64(ulong propertyId, long value) =>
        Add(propertyId, new NativeValue { Kind = NativeValueKind.Int64, Payload0 = unchecked((ulong)value) });

    public void UInt64(ulong propertyId, ulong value) =>
        Add(propertyId, new NativeValue { Kind = NativeValueKind.UInt64, Payload0 = value });

    public void Double(ulong propertyId, double value) =>
        Add(propertyId, new NativeValue { Kind = NativeValueKind.Double, Payload0 = unchecked((ulong)BitConverter.DoubleToInt64Bits(value)) });

    /// <summary>A null string leaves the engine default in place.</summary>
    public void String(ulong propertyId, string? value)
    {
        if (value is null)
            return;

        int length = Encoding.UTF8.GetByteCount(value);
        Span<byte> bytes = Reserve(length);
        int written = Encoding.UTF8.GetBytes(value, bytes);
        Add(propertyId, new NativeValue
        {
            Kind = NativeValueKind.Utf8String,
            Payload0 = (ulong)Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes)),
            Payload1 = (ulong)written,
        });
    }

    public void Object(ulong propertyId, NativeObject value)
    {
        if (!value.IsValid)
            return;

        Add(propertyId, new NativeValue
        {
            Kind = NativeValueKind.ObjectHandle,
            Flags = (NativeValueFlags)((uint)value.Kind << 8),
            Payload0 = value.Id,
            Payload1 = value.Generation,
        });
    }

    /// <summary>A value type, copied into the writer's own memory: the message may live in a movable object.</summary>
    public void Bytes<T>(ulong propertyId, T value, NativeByteSpanType type) where T : unmanaged
    {
        Span<byte> bytes = Reserve(sizeof(T));
        MemoryMarshal.Write(bytes, in value);
        Add(propertyId, new NativeValue
        {
            Kind = NativeValueKind.ByteSpan,
            Flags = (NativeValueFlags)((uint)type << 16),
            Payload0 = (ulong)Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes)),
            Payload1 = (ulong)sizeof(T),
        });
    }

    private Span<byte> Reserve(int length)
    {
        // Eight-byte alignment keeps every vector readable as its engine type.
        int start = (_scratchUsed + 7) & ~7;
        if (start + length <= _scratch.Length)
        {
            _scratchUsed = start + length;
            return _scratch.Slice(start, length);
        }

        byte[] pinned = GC.AllocateUninitializedArray<byte>(Math.Max(length, 1), pinned: true);
        (_keepAlive ??= []).Add(pinned);
        return pinned.AsSpan(0, length);
    }

    private void Add(ulong propertyId, NativeValue value)
    {
        if (_count >= _ids.Length)
            throw new InvalidOperationException($"A message can carry at most {MaxProperties} properties.");

        _ids[_count] = propertyId;
        _values[_count] = value;
        ++_count;
    }
}

/// <summary>Sends and posts generated engine messages through the native scene table, without JSON.</summary>
internal static unsafe class NativeMessageSender
{
    internal const uint RoutingDirect = 0;
    internal const uint RoutingRecursive = 1;
    internal const uint RoutingEvent = 2;

    /// <summary>A negative delay sends now; zero or more posts.</summary>
    internal const double SendNow = -1.0;

    private delegate void SendFunction<T>(in T message, NativeObject target, NativeObject sender, uint routing, double delaySeconds, MessageQueue queue);

    /// <summary>Whether <typeparamref name="T"/> can use the typed path.</summary>
    internal static bool IsTyped<T>() => Dispatch<T>.Send is not null;

    internal static void Send<T>(in T message, NativeObject target, NativeObject sender, uint routing, double delaySeconds, MessageQueue queue)
    {
        SendFunction<T> send = Dispatch<T>.Send ??
            throw new InvalidOperationException($"'{typeof(T)}' is not a generated engine message.");
        send(in message, target, sender, routing, delaySeconds, queue);
    }

    // One delegate per message type, built once, so the call does not box the message.
    private static class Dispatch<T>
    {
        public static readonly SendFunction<T>? Send = Create();

        private static SendFunction<T>? Create()
        {
            if (!typeof(T).IsValueType || !typeof(INativeMessage).IsAssignableFrom(typeof(T)))
                return null;

            return typeof(NativeMessageSender)
                .GetMethod(nameof(SendTyped), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(typeof(T))
                .CreateDelegate<SendFunction<T>>();
        }
    }

    private static void SendTyped<TMessage>(in TMessage message, NativeObject target, NativeObject sender, uint routing, double delaySeconds, MessageQueue queue)
        where TMessage : struct, INativeMessage
    {
        ref readonly SceneApi api = ref SceneApi.Require();

        Span<ulong> ids = stackalloc ulong[MessageWriter.MaxProperties];
        Span<NativeValue> values = stackalloc NativeValue[MessageWriter.MaxProperties];
        Span<byte> scratch = stackalloc byte[MessageWriter.ScratchBytes];
        var writer = new MessageWriter(ids, values, scratch);
        message.WriteNative(ref writer);

        Span<byte> typeNameScratch = stackalloc byte[128];
        var nameScratch = default(Utf8Scratch);
        try
        {
            Span<byte> typeName = Utf8Scratch.Encode(TMessage.NativeTypeName, typeNameScratch, ref nameScratch);
            fixed (byte* typeNameData = typeName)
            fixed (ulong* idData = writer.Ids)
            fixed (NativeValue* valueData = writer.Values)
            {
                NativeCallStatus status = api.SendTypedMessage(
                    target, sender, Utf8SpanExtensions.ToUtf8Span(typeNameData, typeName.Length),
                    idData, valueData, (uint)writer.Count, routing, delaySeconds, (uint)queue);
                SceneApi.ThrowIfFailed(status, $"Sending engine message '{TMessage.NativeTypeName}'");
            }
        }
        finally
        {
            nameScratch.Dispose();
            writer.KeepAlive();
        }
    }
}
