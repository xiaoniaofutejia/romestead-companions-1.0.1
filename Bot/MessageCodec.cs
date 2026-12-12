using System;
using System.IO;
using System.Text;
using CandideCreator.Shared.Serialization;

namespace RomesteadBot;

/// <summary>
/// 服务端 ListenerOnNetworkReceiveEvent 的 opcode 分发：
///   1 → 转发给其他已加入的 peer
///   2 → 事件总线，[op][7bit 长度][UTF8 事件名][载荷]      服务端 Deserialize&lt;object&gt;
///   4 → get 请求，  [op][ushort handlerId][7bit 长度][事件名][载荷]  会回 op 5
///   5 → get 响应，  [op][ushort handlerId][载荷]
///   8 → 转发给所有已加入的 peer
///
/// 载荷必须以 object 为静态类型序列化，命中 DynamicSerializer(80)，
/// 否则服务端拿到裸 System.Object 强转会 InvalidCastException 直接崩服。
/// </summary>
public static class MessageCodec
{
    public const byte OpForwardToOthers = 1;
    public const byte OpEventBus = 2;
    public const byte OpGetRequest = 4;
    public const byte OpGetResponse = 5;
    public const byte OpForwardToAll = 8;

    /// <summary>构造 op 2 事件消息（单向，无响应）</summary>
    public static byte[] BuildEvent<T>(CandideReflection reflection, string eventKey, T payload)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(OpEventBus);
        Write7BitString(ms, eventKey);
        WritePayload(reflection, ms, payload);
        return ms.ToArray();
    }

    /// <summary>构造 op 4 get 请求（服务端会回 op 5，带同一个 handlerId）</summary>
    public static byte[] BuildGetRequest<T>(CandideReflection reflection, ushort handlerId, string eventKey, T payload)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(OpGetRequest);
        ms.WriteByte((byte)(handlerId & 0xFF));
        ms.WriteByte((byte)(handlerId >> 8));
        Write7BitString(ms, eventKey);
        WritePayload(reflection, ms, payload);
        return ms.ToArray();
    }

    /// <summary>载荷必须以 object 静态类型写出，产生动态类型头</summary>
    static void WritePayload<T>(CandideReflection reflection, Stream ms, T payload)
    {
        if (payload == null) return;
        var ser = new CandideSerializer();
        object boxed = payload;
        ser.Serialize<object>(reflection, ms, boxed);
    }

    /// <summary>BinaryWriter 兼容的 7-bit 编码字符串</summary>
    static void Write7BitString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        int n = bytes.Length;
        while (n >= 0x80)
        {
            s.WriteByte((byte)(n | 0x80));
            n >>= 7;
        }
        s.WriteByte((byte)n);
        s.Write(bytes, 0, bytes.Length);
    }

    public static string Read7BitString(BinaryReader r)
    {
        int len = 0, shift = 0;
        while (true)
        {
            byte b = r.ReadByte();
            len |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        var buf = r.ReadBytes(len);
        return Encoding.UTF8.GetString(buf);
    }

    /// <summary>收到的原始帧，解析出 opcode 与后续字节</summary>
    public readonly struct Frame
    {
        public readonly byte Op;          // 已去掉 0x80 压缩位
        public readonly bool Compressed;
        public readonly ushort HandlerId; // op 4/5 有效
        public readonly string Key;       // op 2/3 有效
        public readonly byte[] Payload;   // 序列化载荷（可能 gzip 压缩）

        public Frame(byte op, bool compressed, ushort handlerId, string key, byte[] payload)
        {
            Op = op; Compressed = compressed; HandlerId = handlerId; Key = key; Payload = payload;
        }
    }

    /// <summary>解析服务端下行帧</summary>
    public static Frame Parse(byte[] data)
    {
        if (data == null || data.Length < 2) return default;
        using var ms = new MemoryStream(data);
        using var br = new BinaryReader(ms);

        byte raw = br.ReadByte();
        bool compressed = (raw & 0x80) != 0;
        byte op = (byte)(raw & 0x7F);

        ushort handlerId = 0;
        string key = null;

        if (op == OpGetResponse)
            handlerId = br.ReadUInt16();
        else if (op == OpGetRequest)
        {
            handlerId = br.ReadUInt16();
            key = Read7BitString(br);
        }
        else if (op == OpEventBus || op == 3 || op == 7 || op == OpForwardToOthers || op == OpForwardToAll)
            key = Read7BitString(br);

        int start = (int)ms.Position;
        var payload = new byte[data.Length - start];
        Array.Copy(data, start, payload, 0, payload.Length);
        return new Frame(op, compressed, handlerId, key, payload);
    }

    /// <summary>从载荷按动态类型反序列化；自动处理 gzip 压缩帧</summary>
    public static object DecodeDynamic(CandideReflection reflection, byte[] payload, bool compressed = false)
    {
        if (payload == null || payload.Length == 0) return null;
        using var ms = Decompress(payload, compressed);
        var deser = new CandideDeserializer(null, null);
        return deser.Deserialize<object>(reflection, ms);
    }

    /// <summary>gzip 解压（服务端对大包会压缩，opcode 高位 0x80 标记）</summary>
    public static MemoryStream Decompress(byte[] payload, bool compressed)
    {
        if (!compressed)
            return new MemoryStream(payload, writable: false);

        var input = new MemoryStream(payload, writable: false);
        var output = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress))
        {
            gz.CopyTo(output);
        }
        output.Position = 0;
        return output;
    }

    /// <summary>按指定类型反序列化</summary>
    public static T Decode<T>(CandideReflection reflection, byte[] payload, bool compressed = false)
    {
        if (payload == null || payload.Length == 0) return default;
        using var ms = Decompress(payload, compressed);
        var deser = new CandideDeserializer(null, null);
        return deser.Deserialize<T>(reflection, ms);
    }
}
