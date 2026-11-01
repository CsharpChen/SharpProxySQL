using System.Buffers.Binary;
using System.Text;

namespace SharpProxySQL.Proxy;

/// <summary>一个 MySQL 逻辑包：Sequence 为包头序号，Payload 为已合并续包后的完整负载（设计 8.2）。</summary>
public sealed record MySqlPacket(byte Sequence, byte[] Payload);

/// <summary>客户端/后端能力位；代理只宣告子集，压缩、多语句与 LOCAL INFILE 一律不宣告（设计 8.3）。</summary>
public static class CapabilityFlags
{
    public const uint LongPassword = 0x00000001;
    public const uint LongFlag = 0x00000004;
    public const uint ConnectWithDb = 0x00000008;
    public const uint Protocol41 = 0x00000200;
    public const uint Transactions = 0x00002000;
    public const uint SecureConnection = 0x00008000;
    public const uint MultiResults = 0x00020000;
    public const uint PsMultiResults = 0x00040000;
    public const uint PluginAuth = 0x00080000;
    public const uint ConnectAttrs = 0x00100000;
    public const uint PluginAuthLenencClientData = 0x00200000;
    public const uint SessionTrack = 0x00800000;
    public const uint DeprecateEof = 0x01000000;
    public const uint LocalFiles = 0x00000080;
    public const uint MultiStatements = 0x00010000;
    public const uint Compress = 0x00000020;
}

/// <summary>OK/EOF 包中的服务器状态位，用于判定事务与多结果（设计 8.8）。</summary>
public static class StatusFlags
{
    public const ushort InTrans = 0x0001;
    public const ushort Autocommit = 0x0002;
    public const ushort MoreResults = 0x0008;
}

/// <summary>命令字节定义，与设计 8.6 的命令循环表一一对应。</summary>
public static class CommandType
{
    public const byte Quit = 0x01;
    public const byte InitDb = 0x02;
    public const byte Query = 0x03;
    public const byte FieldList = 0x04;
    public const byte Ping = 0x0e;
    public const byte ChangeUser = 0x11;
    public const byte StmtPrepare = 0x16;
    public const byte StmtExecute = 0x17;
    public const byte StmtSendLongData = 0x18;
    public const byte StmtClose = 0x19;
    public const byte StmtReset = 0x1a;
    public const byte SetOption = 0x1b;
    public const byte StmtFetch = 0x1c;
    public const byte ResetConnection = 0x1f;
}

/// <summary>MySQL 包编解码与 OK/ERR/EOF 构造；客户端侧与后端侧序号各自维护（设计 8.2）。</summary>
public static class MySqlPackets
{
    public const int MaxPayload = 0xFFFFFF;
    public const byte HeaderOk = 0x00;
    public const byte HeaderEof = 0xFE;
    public const byte HeaderErr = 0xFF;
    public const byte HeaderLocalInfile = 0xFB;

    /// <summary>
    /// 读取一个逻辑包；负载等于 16MB 上限时继续读续包并逐片合并（设计 8.2）。
    /// 长度上限对“逻辑包总长”生效，而不是只看单个分片，否则未认证客户端可用续包无限放大内存。
    /// </summary>
    public static async ValueTask<MySqlPacket> ReadAsync(Stream stream, int maxPacketBytes, CancellationToken cancellationToken)
    {
        var limit = Math.Max(1, maxPacketBytes);
        var chunks = new List<byte[]>();
        var total = 0;
        MySqlPacket packet;
        do
        {
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, cancellationToken);
            var length = header[0] | (header[1] << 8) | (header[2] << 16);
            if (length > limit || total > limit - length)
                throw new MySqlPacketTooLargeException(total + length);
            packet = new MySqlPacket(header[3], new byte[length]);
            if (length > 0) await stream.ReadExactlyAsync(packet.Payload, cancellationToken);
            total += length;
            chunks.Add(packet.Payload);
        } while (packet.Payload.Length == MaxPayload);

        // 只有发生续包时才复制一次；普通包直接复用首片，避免逐片合并的 O(n²) 拷贝。
        if (chunks.Count == 1) return packet;
        var payload = new byte[total];
        var offset = 0;
        foreach (var chunk in chunks)
        {
            Buffer.BlockCopy(chunk, 0, payload, offset, chunk.Length);
            offset += chunk.Length;
        }
        return packet with { Payload = payload };
    }

    /// <summary>
    /// 写包；超过 16MB 自动拆分为续包并递增序号（设计 8.2）。
    /// 返回下一个可用序号：续包会额外消耗序号，调用方必须用返回值而不是自行 +1，否则后续包序号会错位。
    /// </summary>
    public static async Task<byte> WriteAsync(Stream stream, byte sequence, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var offset = 0;
        var seq = sequence;
        while (true)
        {
            var chunk = Math.Min(payload.Length - offset, MaxPayload);
            var header = new byte[4];
            header[0] = (byte)(chunk & 0xFF);
            header[1] = (byte)((chunk >> 8) & 0xFF);
            header[2] = (byte)((chunk >> 16) & 0xFF);
            header[3] = seq;
            await stream.WriteAsync(header, cancellationToken);
            if (chunk > 0) await stream.WriteAsync(payload.Slice(offset, chunk), cancellationToken);
            offset += chunk;
            seq++;
            if (chunk < MaxPayload) break;
        }
        return seq;
    }

    public static byte[] BuildOk(ushort status, int affectedRows = 0, long insertId = 0, int warnings = 0, uint capability = 0)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(HeaderOk);
        WriteLengthEncoded(ms, (ulong)affectedRows);
        WriteLengthEncoded(ms, (ulong)insertId);
        if ((capability & CapabilityFlags.Protocol41) != 0)
        {
            ms.WriteByte((byte)(status & 0xFF));
            ms.WriteByte((byte)(status >> 8));
            ms.WriteByte((byte)(warnings & 0xFF));
            ms.WriteByte((byte)(warnings >> 8));
        }
        return ms.ToArray();
    }

    public static byte[] BuildEof(ushort status, int warnings = 0)
    {
        return new[]
        {
            HeaderEof,
            (byte)(warnings & 0xFF), (byte)(warnings >> 8),
            (byte)(status & 0xFF), (byte)(status >> 8)
        };
    }

    public static byte[] BuildErr(int code, string sqlState, string message)
    {
        var msg = Encoding.UTF8.GetBytes(message);
        var payload = new byte[3 + 1 + 5 + msg.Length];
        payload[0] = HeaderErr;
        payload[1] = (byte)(code & 0xFF);
        payload[2] = (byte)((code >> 8) & 0xFF);
        payload[3] = (byte)'#';
        var state = Encoding.ASCII.GetBytes((sqlState + "     ")[..5]);
        Buffer.BlockCopy(state, 0, payload, 4, 5);
        Buffer.BlockCopy(msg, 0, payload, 9, msg.Length);
        return payload;
    }

    /// <summary>构造服务端握手包：固定 protocol 10、utf8mb4（45）与 mysql_native_password，scramble 分 8+12 两段。</summary>
    public static byte[] BuildHandshake(uint connectionId, byte[] scramble, uint capabilities, string serverVersion, byte charset)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(10);
        WriteNullTerminated(ms, serverVersion);
        Span<byte> id = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(id, connectionId);
        ms.Write(id);
        ms.Write(scramble[..8]);
        ms.WriteByte(0);
        Span<byte> caps = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(caps, (ushort)(capabilities & 0xFFFF));
        ms.Write(caps);
        ms.WriteByte(charset);
        Span<byte> status = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(status, StatusFlags.Autocommit);
        ms.Write(status);
        BinaryPrimitives.WriteUInt16LittleEndian(caps, (ushort)((capabilities >> 16) & 0xFFFF));
        ms.Write(caps);
        ms.WriteByte((byte)(scramble.Length + 1));
        ms.Write(new byte[10]);
        ms.Write(scramble[8..]);
        ms.WriteByte(0);
        WriteNullTerminated(ms, "mysql_native_password");
        return ms.ToArray();
    }

    /// <summary>长度小于 9 的 0xFE 才是 EOF 终止包，否则可能是长度编码前缀（设计 8.9）。</summary>
    public static bool IsEof(ReadOnlySpan<byte> payload) =>
        payload.Length > 0 && payload[0] == HeaderEof && payload.Length < 9;

    public static bool IsOk(ReadOnlySpan<byte> payload) => payload.Length > 0 && payload[0] == HeaderOk;

    /// <summary>从 EOF 或 OK 终止包取状态位；两种格式字段偏移不同，DEPRECATE_EOF 后必须都能识别（设计 8.9）。</summary>
    public static ushort ParseTerminatorStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) return 0;
        if (payload[0] == HeaderOk)
        {
            var index = 1;
            ReadLengthEncoded(payload, ref index);
            ReadLengthEncoded(payload, ref index);
            return index + 1 < payload.Length ? BinaryPrimitives.ReadUInt16LittleEndian(payload[index..]) : (ushort)0;
        }
        if (IsEof(payload))
        {
            return payload.Length >= 5 ? BinaryPrimitives.ReadUInt16LittleEndian(payload[3..]) : (ushort)0;
        }
        return 0;
    }

    public static int ParseWarningCount(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0) return 0;
        if (IsEof(payload) && payload.Length >= 3)
            return BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]);
        if (payload[0] == HeaderOk && payload.Length >= 3)
        {
            // Simplified: warnings are the last 2 bytes for OK packets without session tracking.
            return BinaryPrimitives.ReadUInt16LittleEndian(payload[^2..]);
        }
        return 0;
    }

    /// <summary>解析 ERR：3 字节头后若为 '#' 则跳过 5 字节 SQLSTATE，仅返回错误号与消息。</summary>
    public static (int Code, string Message) ParseError(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3) return (0, "");
        var code = BinaryPrimitives.ReadUInt16LittleEndian(payload[1..]);
        var index = 3;
        if (payload.Length > 3 && payload[3] == (byte)'#') index = 9;
        var message = payload.Length > index ? Encoding.UTF8.GetString(payload[index..]) : "";
        return (code, message);
    }

    public static ulong ReadLengthEncoded(ReadOnlySpan<byte> payload, ref int index)
    {
        if (index >= payload.Length) return 0;
        var first = payload[index++];
        if (first < 0xFB) return first;
        if (first == 0xFC && index + 2 <= payload.Length)
        {
            var value = BinaryPrimitives.ReadUInt16LittleEndian(payload[index..]);
            index += 2;
            return value;
        }
        if (first == 0xFD && index + 3 <= payload.Length)
        {
            var value = (uint)(payload[index] | payload[index + 1] << 8 | payload[index + 2] << 16);
            index += 3;
            return value;
        }
        if (first == 0xFE && index + 8 <= payload.Length)
        {
            var value = BinaryPrimitives.ReadUInt64LittleEndian(payload[index..]);
            index += 8;
            return value;
        }
        return 0;
    }

    public static void WriteLengthEncoded(Stream stream, ulong value)
    {
        if (value < 0xFB)
        {
            stream.WriteByte((byte)value);
        }
        else if (value <= 0xFFFF)
        {
            stream.WriteByte(0xFC);
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
        }
        else if (value <= 0xFFFFFF)
        {
            stream.WriteByte(0xFD);
            stream.WriteByte((byte)(value & 0xFF));
            stream.WriteByte((byte)((value >> 8) & 0xFF));
            stream.WriteByte((byte)((value >> 16) & 0xFF));
        }
        else
        {
            stream.WriteByte(0xFE);
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            stream.Write(buffer);
        }
    }

    public static void WriteNullTerminated(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes);
        stream.WriteByte(0);
    }

    public static string ReadNullTerminated(ReadOnlySpan<byte> payload, ref int index)
    {
        var start = index;
        while (index < payload.Length && payload[index] != 0) index++;
        var text = Encoding.UTF8.GetString(payload[start..index]);
        if (index < payload.Length) index++;
        return text;
    }

    /// <summary>Converts an EOF terminator to the OK packet expected by DEPRECATE_EOF clients.</summary>
    public static byte[] EofToOk(MySqlPacket packet)
    {
        if (!IsEof(packet.Payload)) return packet.Payload;
        var status = ParseTerminatorStatus(packet.Payload);
        var warnings = packet.Payload.Length >= 3 ? BinaryPrimitives.ReadUInt16LittleEndian(packet.Payload[1..]) : 0;
        using var ms = new MemoryStream();
        ms.WriteByte(HeaderEof);
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte((byte)(status & 0xFF));
        ms.WriteByte((byte)(status >> 8));
        ms.WriteByte((byte)(warnings & 0xFF));
        ms.WriteByte((byte)(warnings >> 8));
        return ms.ToArray();
    }
}

/// <summary>包体超过 max_allowed_packet 时抛出，由会话层映射为 1153 并断开（设计 8.12）。</summary>
public sealed class MySqlPacketTooLargeException : Exception
{
    public MySqlPacketTooLargeException(int length) : base($"packet too large: {length}") { }
}
