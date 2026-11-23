using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SharedKernel.UnitTests.Messaging;

internal sealed class FakePostgresServer : IAsyncDisposable
{
    public sealed record OutboxRow(Guid Id, string EventType, string Payload);

    public sealed record CapturedQuery(string Sql, List<byte[]?> Parameters);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly ConcurrentQueue<OutboxRow> _pendingRows = new();
    private readonly ConcurrentQueue<Exception> _errors = new();

    public ConcurrentQueue<CapturedQuery> ExecutedQueries { get; } = new();
    public ConcurrentQueue<Exception> ServerErrors => _errors;
    public ConcurrentQueue<string> ProtocolTrace { get; } = new();
    public bool FailNextCommand { get; set; }

    public int Port { get; }

    public string ConnectionString =>
        $"Host=127.0.0.1;Port={Port};Database=testdb;Username=test;Password=test;Pooling=false;SSL Mode=Disable;Server Compatibility Mode=NoTypeLoading";

    public FakePostgresServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void EnqueueRow(OutboxRow row) => _pendingRows.Enqueue(row);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                if (!await PerformStartupAsync(stream, ct))
                    return;

                var statements = new Dictionary<string, string>();
                var portals = new Dictionary<string, (string Sql, List<byte[]?> Parameters, short[] ResultFormats)>();
                var inError = false;

                while (!ct.IsCancellationRequested)
                {
                    var msgTypeByte = new byte[1];
                    var read = await ReadExactOrZeroAsync(stream, msgTypeByte, ct);
                    if (read == 0)
                        break;

                    var msgType = (char)msgTypeByte[0];
                    var lenBytes = new byte[4];
                    if (await ReadExactOrZeroAsync(stream, lenBytes, ct) == 0)
                        break;

                    var length = BinaryPrimitives.ReadInt32BigEndian(lenBytes);
                    ProtocolTrace.Enqueue($"{msgType}({length})");
                    var payload = new byte[length - 4];
                    if (payload.Length > 0 && await ReadExactOrZeroAsync(stream, payload, ct) == 0)
                        break;

                    if (msgType == 'X')
                        break;

                    if (msgType == 'S')
                    {
                        inError = false;
                        await WriteReadyForQueryAsync(stream, ct);
                        continue;
                    }

                    if (inError)
                        continue;

                    if (FailNextCommand && msgType is 'Q' or 'P')
                    {
                        FailNextCommand = false;
                        inError = true;
                        await WriteErrorResponseAsync(stream, "Simulated Postgres failure", ct);
                        if (msgType == 'Q')
                        {
                            inError = false;
                            await WriteReadyForQueryAsync(stream, ct);
                        }
                        continue;
                    }

                    switch (msgType)
                    {
                        case 'Q':
                        {
                            var sql = ReadCString(payload, 0, out _);
                            ExecutedQueries.Enqueue(new CapturedQuery(sql, []));
                            await WriteCommandCompleteAsync(stream, "CREATE TABLE", ct);
                            await WriteReadyForQueryAsync(stream, ct);
                            break;
                        }
                        case 'P':
                        {
                            var offset = 0;
                            var stmtName = ReadCString(payload, offset, out offset);
                            var sql = ReadCString(payload, offset, out _);
                            statements[stmtName] = sql;
                            await WriteSimpleBackendMessageAsync(stream, '1', ct);
                            break;
                        }
                        case 'B':
                        {
                            var offset = 0;
                            var portalName = ReadCString(payload, offset, out offset);
                            var stmtName = ReadCString(payload, offset, out offset);

                            var formatCount = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(offset, 2));
                            offset += 2 + formatCount * 2;

                            var paramCount = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(offset, 2));
                            offset += 2;
                            var parameters = new List<byte[]?>(paramCount);
                            for (var i = 0; i < paramCount; i++)
                            {
                                var pLen = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset, 4));
                                offset += 4;
                                if (pLen < 0)
                                {
                                    parameters.Add(null);
                                }
                                else
                                {
                                    parameters.Add(payload.AsSpan(offset, pLen).ToArray());
                                    offset += pLen;
                                }
                            }

                            var resultFormatCount = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(offset, 2));
                            offset += 2;
                            var resultFormats = new short[resultFormatCount];
                            for (var i = 0; i < resultFormatCount; i++)
                            {
                                resultFormats[i] = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(offset, 2));
                                offset += 2;
                            }

                            var sql = statements.GetValueOrDefault(stmtName, string.Empty);
                            portals[portalName] = (sql, parameters, resultFormats);
                            await WriteSimpleBackendMessageAsync(stream, '2', ct);
                            break;
                        }
                        case 'D':
                        {
                            var targetType = (char)payload[0];
                            var name = ReadCString(payload, 1, out _);
                            var sql = targetType == 'P'
                                ? portals.GetValueOrDefault(name).Sql ?? string.Empty
                                : statements.GetValueOrDefault(name, string.Empty);

                            if (targetType == 'S')
                            {
                                // ParameterDescription ('t') with 0 parameters
                                var pd = new byte[7];
                                pd[0] = (byte)'t';
                                BinaryPrimitives.WriteInt32BigEndian(pd.AsSpan(1, 4), 6);
                                BinaryPrimitives.WriteInt16BigEndian(pd.AsSpan(5, 2), 0);
                                await stream.WriteAsync(pd, ct);
                            }

                            if (IsSelectOutbox(sql))
                            {
                                var formats = targetType == 'P'
                                    ? portals.GetValueOrDefault(name).ResultFormats
                                    : [];
                                ProtocolTrace.Enqueue($"->T(formats=[{string.Join("/", formats ?? [])}])");
                                await WriteOutboxRowDescriptionAsync(stream, formats ?? [], ct);
                            }
                            else
                            {
                                ProtocolTrace.Enqueue("->n");
                                await WriteSimpleBackendMessageAsync(stream, 'n', ct);
                            }
                            break;
                        }
                        case 'E':
                        {
                            var portalName = ReadCString(payload, 0, out _);
                            var (sql, parameters, resultFormats) = portals.GetValueOrDefault(portalName);
                            ExecutedQueries.Enqueue(new CapturedQuery(sql ?? string.Empty, parameters ?? []));

                            if (IsSelectOutbox(sql))
                            {
                                var rows = new List<OutboxRow>();
                                while (_pendingRows.TryDequeue(out var row))
                                {
                                    rows.Add(row);
                                }

                                foreach (var row in rows)
                                {
                                    ProtocolTrace.Enqueue("->D");
                                    await WriteOutboxDataRowAsync(stream, row, resultFormats ?? [], ct);
                                }

                                ProtocolTrace.Enqueue($"->C(SELECT {rows.Count})");
                                await WriteCommandCompleteAsync(stream, $"SELECT {rows.Count}", ct);
                            }
                            else if (sql is not null && sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                            {
                                await WriteCommandCompleteAsync(stream, "SELECT 0", ct);
                            }
                            else if (sql is not null && sql.TrimStart().StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
                            {
                                await WriteCommandCompleteAsync(stream, "INSERT 0 1", ct);
                            }
                            else if (sql is not null && sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
                            {
                                await WriteCommandCompleteAsync(stream, "UPDATE 1", ct);
                            }
                            else
                            {
                                await WriteCommandCompleteAsync(stream, "OK", ct);
                            }
                            break;
                        }
                        case 'C':
                        {
                            await WriteSimpleBackendMessageAsync(stream, '3', ct);
                            break;
                        }
                    }

                    await stream.FlushAsync(ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _errors.Enqueue(ex);
            }
        }
    }

    private static bool IsSelectOutbox(string? sql) =>
        sql is not null && sql.Contains("SELECT id, event_type, payload", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> PerformStartupAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[8];
        if (await ReadExactOrZeroAsync(stream, header, ct) == 0)
            return false;

        var len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var code = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));

        if (code == 80877103) // SSLRequest
        {
            await stream.WriteAsync(new[] { (byte)'N' }, ct);
            if (await ReadExactOrZeroAsync(stream, header, ct) == 0)
                return false;
            len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        }

        if (len > 8)
        {
            var rest = new byte[len - 8];
            if (await ReadExactOrZeroAsync(stream, rest, ct) == 0)
                return false;
        }

        // AuthenticationOk ('R', len=8, status=0)
        var authOk = new byte[9];
        authOk[0] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(authOk.AsSpan(1, 4), 8);
        BinaryPrimitives.WriteInt32BigEndian(authOk.AsSpan(5, 4), 0);
        await stream.WriteAsync(authOk, ct);

        await WriteParameterStatusAsync(stream, "server_version", "16.0", ct);
        await WriteParameterStatusAsync(stream, "client_encoding", "UTF8", ct);
        await WriteParameterStatusAsync(stream, "standard_conforming_strings", "on", ct);
        await WriteParameterStatusAsync(stream, "integer_datetimes", "on", ct);
        await WriteParameterStatusAsync(stream, "DateStyle", "ISO, MDY", ct);
        await WriteParameterStatusAsync(stream, "TimeZone", "UTC", ct);

        // BackendKeyData ('K')
        var keyData = new byte[13];
        keyData[0] = (byte)'K';
        BinaryPrimitives.WriteInt32BigEndian(keyData.AsSpan(1, 4), 12);
        BinaryPrimitives.WriteInt32BigEndian(keyData.AsSpan(5, 4), 1);
        BinaryPrimitives.WriteInt32BigEndian(keyData.AsSpan(9, 4), 1);
        await stream.WriteAsync(keyData, ct);

        await WriteReadyForQueryAsync(stream, ct);
        await stream.FlushAsync(ct);
        return true;
    }

    private static async Task WriteParameterStatusAsync(NetworkStream stream, string name, string value, CancellationToken ct)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var valBytes = Encoding.UTF8.GetBytes(value);
        var totalLen = 4 + nameBytes.Length + 1 + valBytes.Length + 1;
        var buf = new byte[1 + totalLen];
        buf[0] = (byte)'S';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), totalLen);
        nameBytes.CopyTo(buf, 5);
        valBytes.CopyTo(buf, 5 + nameBytes.Length + 1);
        await stream.WriteAsync(buf, ct);
    }

    private static Task WriteSimpleBackendMessageAsync(NetworkStream stream, char type, CancellationToken ct)
    {
        var buf = new byte[5];
        buf[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), 4);
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static Task WriteReadyForQueryAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[6];
        buf[0] = (byte)'Z';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), 5);
        buf[5] = (byte)'I';
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static Task WriteCommandCompleteAsync(NetworkStream stream, string tag, CancellationToken ct)
    {
        var tagBytes = Encoding.UTF8.GetBytes(tag);
        var totalLen = 4 + tagBytes.Length + 1;
        var buf = new byte[1 + totalLen];
        buf[0] = (byte)'C';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), totalLen);
        tagBytes.CopyTo(buf, 5);
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static Task WriteErrorResponseAsync(NetworkStream stream, string message, CancellationToken ct)
    {
        var ms = new MemoryStream();
        ms.WriteByte((byte)'S');
        ms.Write(Encoding.UTF8.GetBytes("ERROR\0"));
        ms.WriteByte((byte)'C');
        ms.Write(Encoding.UTF8.GetBytes("XX000\0"));
        ms.WriteByte((byte)'M');
        ms.Write(Encoding.UTF8.GetBytes(message + "\0"));
        ms.WriteByte(0);

        var body = ms.ToArray();
        var buf = new byte[1 + 4 + body.Length];
        buf[0] = (byte)'E';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), 4 + body.Length);
        body.CopyTo(buf, 5);
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static Task WriteOutboxRowDescriptionAsync(NetworkStream stream, short[] requestedFormats, CancellationToken ct)
    {
        short GetFormat(int col) => requestedFormats.Length switch
        {
            0 => 0,
            1 => requestedFormats[0],
            _ when col < requestedFormats.Length => requestedFormats[col],
            _ => 0
        };

        using var ms = new MemoryStream();
        var intBuf = new byte[4];

        void WriteInt16(short v)
        {
            BinaryPrimitives.WriteInt16BigEndian(intBuf.AsSpan(0, 2), v);
            ms.Write(intBuf, 0, 2);
        }

        void WriteInt32(int v)
        {
            BinaryPrimitives.WriteInt32BigEndian(intBuf, v);
            ms.Write(intBuf);
        }

        void WriteField(string name, int oid, short typeSize, short format)
        {
            ms.Write(Encoding.UTF8.GetBytes(name));
            ms.WriteByte(0);
            WriteInt32(0); // table oid
            WriteInt16(0); // attr num
            WriteInt32(oid);
            WriteInt16(typeSize);
            WriteInt32(-1); // type modifier
            WriteInt16(format);
        }

        WriteInt16(3);
        WriteField("id", 2950, 16, GetFormat(0));
        WriteField("event_type", 1043, -1, GetFormat(1));
        WriteField("payload", 25, -1, GetFormat(2));

        var body = ms.ToArray();
        var buf = new byte[1 + 4 + body.Length];
        buf[0] = (byte)'T';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), 4 + body.Length);
        body.CopyTo(buf, 5);
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static Task WriteOutboxDataRowAsync(NetworkStream stream, OutboxRow row, short[] requestedFormats, CancellationToken ct)
    {
        short GetFormat(int col) => requestedFormats.Length switch
        {
            0 => 0,
            1 => requestedFormats[0],
            _ when col < requestedFormats.Length => requestedFormats[col],
            _ => 0
        };

        var idBytes = GetFormat(0) == 1
            ? row.Id.ToByteArray(bigEndian: true)
            : Encoding.UTF8.GetBytes(row.Id.ToString("D"));
        var typeBytes = Encoding.UTF8.GetBytes(row.EventType);
        var payloadBytes = Encoding.UTF8.GetBytes(row.Payload);

        using var ms = new MemoryStream();
        var intBuf = new byte[4];

        BinaryPrimitives.WriteInt16BigEndian(intBuf.AsSpan(0, 2), 3);
        ms.Write(intBuf, 0, 2);

        foreach (var col in new[] { idBytes, typeBytes, payloadBytes })
        {
            BinaryPrimitives.WriteInt32BigEndian(intBuf, col.Length);
            ms.Write(intBuf);
            ms.Write(col);
        }

        var body = ms.ToArray();
        var buf = new byte[1 + 4 + body.Length];
        buf[0] = (byte)'D';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), 4 + body.Length);
        body.CopyTo(buf, 5);
        return stream.WriteAsync(buf, ct).AsTask();
    }

    private static string ReadCString(byte[] buffer, int start, out int nextOffset)
    {
        var idx = Array.IndexOf(buffer, (byte)0, start);
        if (idx < 0)
        {
            nextOffset = buffer.Length;
            return Encoding.UTF8.GetString(buffer, start, buffer.Length - start);
        }

        nextOffset = idx + 1;
        return Encoding.UTF8.GetString(buffer, start, idx - start);
    }

    private static async Task<int> ReadExactOrZeroAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0)
                return 0;
            total += read;
        }
        return total;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptTask;
        }
        catch
        {
            // Ignore shutdown exceptions
        }
        _cts.Dispose();
    }
}
