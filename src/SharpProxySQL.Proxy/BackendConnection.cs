using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SharpProxySQL.Proxy;

/// <summary>后端 MySQL 的 ERR 或建连/协议错误；Number 用于区分业务错误与网络错误。</summary>
public class MySqlBackendException : Exception
{
    public int Number { get; }
    public MySqlBackendException(int number, string message) : base(message) => Number = number;
}

/// <summary>
/// Pool capacity exhausted (per-connection or global limit). Kept distinct from backend outages so a
/// saturated pool never feeds the master failure tracker or triggers a failover (design 14.7).
/// </summary>
public sealed class BackendCapacityException : MySqlBackendException
{
    public BackendCapacityException(string message) : base(2013, message) { }
}

/// <summary>
/// Minimal MySQL client used by the data plane: handshake, native/caching_sha2 auth, raw command forwarding
/// (design 8.5). No pooling or state is kept here; BackendPool and ProxySession own the lifecycle.
/// </summary>
public sealed class BackendConnection : IAsyncDisposable
{
    // 固定能力集：不含 COMPRESS / LOCAL_FILES / MULTI_STATEMENTS，代理不代理这些特性（设计 8.5）。
    private const int BackendCapabilities =
        (int)(CapabilityFlags.Protocol41 | CapabilityFlags.SecureConnection | CapabilityFlags.PluginAuth |
              CapabilityFlags.LongPassword | CapabilityFlags.LongFlag | CapabilityFlags.Transactions |
              CapabilityFlags.MultiResults | CapabilityFlags.PsMultiResults | CapabilityFlags.ConnectWithDb);

    private const byte CharsetUtf8Mb4 = 45;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly byte[] _scramble;
    private byte _lastSequence;

    public string ServerVersion { get; }
    public int ConnectionId { get; }
    public string CurrentDatabase { get; private set; }
    /// <summary>最后一次使用时间；池按空闲时长决定借出前是否先 COM_PING（设计 8.10）。</summary>
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    private BackendConnection(TcpClient client, NetworkStream stream, string serverVersion, int connectionId,
        byte[] scramble, string database)
    {
        _client = client;
        _stream = stream;
        ServerVersion = serverVersion;
        ConnectionId = connectionId;
        _scramble = scramble;
        CurrentDatabase = database;
    }

    /// <summary>建立 TCP 并完成后端认证；超时取 1-300s 夹取，失败时释放 socket 并原样抛出（设计 8.5）。</summary>
    public static async Task<BackendConnection> ConnectAsync(
        string host, int port, string user, string password, string database, int timeoutSec,
        CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 1, 300)));
        try
        {
            await client.ConnectAsync(host, port, timeoutCts.Token);
            var stream = client.GetStream();
            var handshake = await MySqlPackets.ReadAsync(stream, 1024 * 1024, timeoutCts.Token);
            var info = ParseHandshake(handshake);
            if (info.ProtocolVersion != 10)
                throw new MySqlBackendException(2003, "Unsupported MySQL protocol version");

            var connection = new BackendConnection(client, stream, info.ServerVersion, info.ConnectionId,
                info.Scramble, database);
            await connection.AuthenticateAsync(user, password, database, info, timeoutCts.Token);
            return connection;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>后端握手包解析结果；Sequence 用于对齐后续响应序号。</summary>
    private sealed record HandshakeInfo(
        byte ProtocolVersion, string ServerVersion, int ConnectionId, byte[] Scramble,
        uint Capabilities, string AuthPlugin, byte Sequence);

    /// <summary>兼容带/不带 CLIENT_PLUGIN_AUTH 的握手包；scramble 由前 8 字节与后 12 字节拼接。</summary>
    private static HandshakeInfo ParseHandshake(MySqlPacket packet)
    {
        var payload = packet.Payload;
        // 握手包最短 32 字节（协议 + 版本串 + 连接 ID + scramble + 能力位）；畸形包直接按协议错误处理。
        if (payload.Length < 32)
            throw new MySqlBackendException(2003, "Malformed MySQL handshake packet");

        var index = 0;
        var protocol = payload[index++];
        var serverVersion = MySqlPackets.ReadNullTerminated(payload, ref index);
        if (index + 4 + 8 + 1 + 2 > payload.Length)
            throw new MySqlBackendException(2003, "Truncated MySQL handshake packet");
        var connectionId = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload[index..]);
        index += 4;
        var part1 = payload[index..(index + 8)];
        index += 8;
        index++; // filler
        var lower = BinaryPrimitives.ReadUInt16LittleEndian(payload[index..]);
        index += 2;
        byte upper = 0;
        string plugin = "mysql_native_password";
        byte[] part2 = Array.Empty<byte>();
        if (index < payload.Length)
        {
            index++; // charset
            index += 2; // status
            upper = payload[index + 1];
            index += 2;
            var authLen = payload[index++];
            index += 10;
            // 标准布局：part2 长度 = max(13, authLen - 8)，包含末尾的 1 字节 NUL。
            // authLen=0 表示服务端未提供 plugin data（老协议），此时不应把后续插件名当成 scramble 读取。
            var part2Len = authLen == 0 ? 0 : Math.Max(13, authLen - 8);
            var available = Math.Max(0, Math.Min(part2Len, payload.Length - index));
            if (available > 0)
            {
                part2 = payload[index..(index + available)];
                index += available;
            }
            if (index < payload.Length) plugin = MySqlPackets.ReadNullTerminated(payload, ref index);
        }

        var scramble = new byte[20];
        Buffer.BlockCopy(part1, 0, scramble, 0, Math.Min(8, part1.Length));
        if (part2.Length > 12) part2 = part2[..12];
        Buffer.BlockCopy(part2, 0, scramble, 8, part2.Length);
        var capabilities = (uint)(lower | (upper << 16));
        return new HandshakeInfo(protocol, serverVersion, connectionId, scramble, capabilities, plugin, packet.Sequence);
    }

    /// <summary>按后端插件生成凭据并发送 HandshakeResponse41；服务端要求切换插件时按 0xFE 重算。</summary>
    private async Task AuthenticateAsync(string user, string password, string database, HandshakeInfo info,
        CancellationToken cancellationToken)
    {
        var plugin = info.AuthPlugin;
        var token = ComputeToken(plugin, password, info.Scramble);
        var caps = (uint)BackendCapabilities;
        if (!string.IsNullOrEmpty(database)) caps |= CapabilityFlags.ConnectWithDb;
        if ((info.Capabilities & CapabilityFlags.PluginAuth) == 0) caps &= ~CapabilityFlags.PluginAuth;
        if ((info.Capabilities & CapabilityFlags.SecureConnection) == 0)
            throw new MySqlBackendException(2003, "Backend does not support secure connection");

        using var ms = new MemoryStream();
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, caps);
        ms.Write(buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 16 * 1024 * 1024);
        ms.Write(buffer);
        ms.WriteByte(CharsetUtf8Mb4);
        ms.Write(new byte[23]);
        MySqlPackets.WriteNullTerminated(ms, user);
        ms.WriteByte((byte)Math.Min(token.Length, 255));
        ms.Write(token);
        if (!string.IsNullOrEmpty(database)) MySqlPackets.WriteNullTerminated(ms, database);
        if ((caps & CapabilityFlags.PluginAuth) != 0) MySqlPackets.WriteNullTerminated(ms, plugin);

        _lastSequence = (byte)(info.Sequence + 1);
        await MySqlPackets.WriteAsync(_stream, _lastSequence, ms.ToArray(), cancellationToken);

        while (true)
        {
            var packet = await MySqlPackets.ReadAsync(_stream, 1024 * 1024, cancellationToken);
            _lastSequence = packet.Sequence;
            var payload = packet.Payload;
            if (payload.Length == 0) continue;

            switch (payload[0])
            {
                case MySqlPackets.HeaderOk:
                    return;
                case MySqlPackets.HeaderErr:
                    var (code, message) = MySqlPackets.ParseError(payload);
                    throw new MySqlBackendException(code, message);
                case 0xFE: // AuthSwitchRequest
                {
                    var index = 1;
                    var newPlugin = MySqlPackets.ReadNullTerminated(payload, ref index);
                    var newScramble = payload[index..];
                    var trimmed = newScramble.Length > 0 && newScramble[^1] == 0 ? newScramble[..^1] : newScramble;
                    plugin = newPlugin;
                    if (trimmed.Length > 0) Buffer.BlockCopy(trimmed, 0, info.Scramble, 0, Math.Min(20, trimmed.Length));
                    token = ComputeToken(plugin, password, info.Scramble);
                    await MySqlPackets.WriteAsync(_stream, (byte)(_lastSequence + 1), token, cancellationToken);
                    _lastSequence++;
                    break;
                }
                case 0x01: // AuthMoreData
                    await HandleAuthMoreAsync(payload, plugin, password, info.Scramble, cancellationToken);
                    break;
                default:
                    throw new MySqlBackendException(2003, "Unexpected auth packet");
            }
        }
    }

    /// <summary>caching_sha2：0x03 为 fast auth 成功（等 OK），0x04 需 full auth；其余插件不支持的即报错（设计 8.5）。</summary>
    private async Task HandleAuthMoreAsync(byte[] payload, string plugin, string password, byte[] scramble,
        CancellationToken cancellationToken)
    {
        if (payload.Length < 2) return;
        var marker = payload[1];
        if (plugin == "caching_sha2_password")
        {
            if (marker == 0x03) return; // fast auth success; next packet is OK
            if (marker == 0x04) // full authentication required
            {
                await SendRsaPasswordAsync(password, scramble, cancellationToken);
                return;
            }
        }
        if (plugin == "sha256_password")
        {
            await SendRsaPasswordAsync(password, scramble, cancellationToken);
            return;
        }
        throw new MySqlBackendException(2003, "Backend MySQL auth plugin is not supported");
    }

    /// <summary>full auth 兜底：请求服务端 RSA 公钥（0x02），发送 RSA/OAEP 加密的 password XOR scramble（设计 8.5）。</summary>
    private async Task SendRsaPasswordAsync(string password, byte[] scramble, CancellationToken cancellationToken)
    {
        // Request the server RSA public key (0x02), then send password XOR scramble encrypted with RSA/OAEP.
        await MySqlPackets.WriteAsync(_stream, (byte)(_lastSequence + 1), new byte[] { 0x02 }, cancellationToken);
        _lastSequence++;
        var keyPacket = await MySqlPackets.ReadAsync(_stream, 1024 * 1024, cancellationToken);
        _lastSequence = keyPacket.Sequence;
        var pem = Encoding.ASCII.GetString(keyPacket.Payload, 1, keyPacket.Payload.Length - 1);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);

        var plain = new byte[Encoding.UTF8.GetByteCount(password) + 1];
        Encoding.UTF8.GetBytes(password, plain);
        for (var i = 0; i < plain.Length; i++) plain[i] ^= scramble[i % scramble.Length];
        var encrypted = rsa.Encrypt(plain, RSAEncryptionPadding.OaepSHA1);
        await MySqlPackets.WriteAsync(_stream, (byte)(_lastSequence + 1), encrypted, cancellationToken);
        _lastSequence++;
    }

    /// <summary>生成认证 token：native 用 SHA1 两级摘要异或，caching_sha2 用 SHA256 两级摘要异或（设计 8.4 / 8.5）。</summary>
    private static byte[] ComputeToken(string plugin, string password, byte[] scramble)
    {
        if (string.IsNullOrEmpty(password)) return Array.Empty<byte>();
        if (plugin == "caching_sha2_password")
        {
            var digest1 = SHA256.HashData(Encoding.UTF8.GetBytes(password));
            var digest2 = SHA256.HashData(digest1);
            var buffer = new byte[digest2.Length + scramble.Length];
            Buffer.BlockCopy(digest2, 0, buffer, 0, digest2.Length);
            Buffer.BlockCopy(scramble, 0, buffer, digest2.Length, scramble.Length);
            var salt = SHA256.HashData(buffer);
            var token = new byte[32];
            for (var i = 0; i < 32; i++) token[i] = (byte)(digest1[i] ^ salt[i]);
            return token;
        }

        var stage1 = SHA1.HashData(Encoding.UTF8.GetBytes(password));
        var stage2 = SHA1.HashData(stage1);
        var pad = new byte[stage2.Length + scramble.Length];
        Buffer.BlockCopy(scramble, 0, pad, 0, scramble.Length);
        Buffer.BlockCopy(stage2, 0, pad, scramble.Length, stage2.Length);
        var hash = SHA1.HashData(pad);
        var native = new byte[20];
        for (var i = 0; i < 20; i++) native[i] = (byte)(stage1[i] ^ hash[i]);
        return native;
    }

    /// <summary>发送命令；命令阶段序号必须归零，响应侧由后端重新从 1 开始（设计 8.2）。</summary>
    public async Task SendCommandAsync(byte command, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var payload = new byte[1 + data.Length];
        payload[0] = command;
        data.CopyTo(payload.AsMemory(1));
        _lastSequence = 0;
        await MySqlPackets.WriteAsync(_stream, 0, payload, cancellationToken);
    }

    public ValueTask<MySqlPacket> ReadPacketAsync(int maxPacketBytes, CancellationToken cancellationToken) =>
        MySqlPackets.ReadAsync(_stream, maxPacketBytes, cancellationToken);

    /// <summary>借出前的健康探测；异常一律视为不健康，由池丢弃重连（设计 8.10）。</summary>
    /// <remarks>必须自带短超时：对端不回 RST 时只靠 socket 会挂住会话，最终拖垮池配额。</remarks>
    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await SendCommandAsync(CommandType.Ping, ReadOnlyMemory<byte>.Empty, timeout.Token);
            var packet = await ReadPacketAsync(1024 * 1024, timeout.Token);
            return packet.Payload.Length > 0 && packet.Payload[0] == MySqlPackets.HeaderOk;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>COM_RESET_CONNECTION 清理会话状态后才允许归还池；失败说明连接不可复用（设计 8.10）。</summary>
    public async Task<bool> ResetAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await SendCommandAsync(CommandType.ResetConnection, ReadOnlyMemory<byte>.Empty, timeout.Token);
            var packet = await ReadPacketAsync(1024 * 1024, timeout.Token);
            return packet.Payload.Length > 0 && packet.Payload[0] == MySqlPackets.HeaderOk;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>切换默认库；仅在成功后更新 CurrentDatabase，池键随实际库名变化（设计 8.5）。</summary>
    public async Task<bool> InitDatabaseAsync(string database, CancellationToken cancellationToken)
    {
        await SendCommandAsync(CommandType.InitDb, Encoding.UTF8.GetBytes(database), cancellationToken);
        var packet = await ReadPacketAsync(1024 * 1024, cancellationToken);
        if (packet.Payload.Length > 0 && packet.Payload[0] == MySqlPackets.HeaderOk)
        {
            CurrentDatabase = database;
            return true;
        }
        return false;
    }

    /// <summary>尽力发送 COM_QUIT；连接可能已断开，异常被吞掉以免影响释放流程。</summary>
    public async Task QuitAsync()
    {
        // 释放路径不能等待网络：对端失联时 1 秒内放弃，随后直接关闭 socket。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await SendCommandAsync(CommandType.Quit, ReadOnlyMemory<byte>.Empty, timeout.Token);
        }
        catch (Exception)
        {
            // Connection may already be gone.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await QuitAsync();
        }
        catch (Exception) { }
        try { _stream.Dispose(); } catch (Exception) { }
        _client.Dispose();
    }
}
