using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ElevateBroker;

enum FrameType : byte
{
    // client -> broker
    Request = 1,
    Ping = 2,

    // broker -> client
    Status = 10,
    Stdout = 11,
    Stderr = 12,
    Exit = 13,
    Error = 14,
    Pong = 15,
}

readonly record struct Frame(FrameType Type, byte[] Payload);

/// <summary>Frame = 1 byte type + 4 byte little-endian length + payload.</summary>
static class Frames
{
    public const int MaxPayload = 16 * 1024 * 1024;

    public static async Task WriteAsync(Stream s, FrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
        await s.WriteAsync(header, ct);
        if (payload.Length > 0)
            await s.WriteAsync(payload, ct);
        await s.FlushAsync(ct);
    }

    /// <returns>null when the other side closed the connection before a new frame.</returns>
    public static async Task<Frame?> ReadAsync(Stream s, CancellationToken ct = default)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(s, header, ct))
            return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (len < 0 || len > MaxPayload)
            throw new InvalidDataException($"frame too large: {len}");
        var payload = new byte[len];
        if (len > 0 && !await ReadExactAsync(s, payload, ct))
            throw new EndOfStreamException("connection closed inside a frame");
        return new Frame((FrameType)header[0], payload);
    }

    static async Task<bool> ReadExactAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                if (read == 0)
                    return false;
                throw new EndOfStreamException("connection closed inside a frame");
            }
            read += n;
        }
        return true;
    }

    public static byte[] ExitPayload(int code)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, code);
        return b;
    }

    public static int ReadExit(byte[] payload) => BinaryPrimitives.ReadInt32LittleEndian(payload);

    public static byte[] ErrorPayload(int code, string message)
    {
        var msg = Encoding.UTF8.GetBytes(message);
        var b = new byte[4 + msg.Length];
        BinaryPrimitives.WriteInt32LittleEndian(b, code);
        msg.CopyTo(b, 4);
        return b;
    }

    public static (int Code, string Message) ReadError(byte[] payload) =>
        (BinaryPrimitives.ReadInt32LittleEndian(payload), Encoding.UTF8.GetString(payload, 4, payload.Length - 4));
}

sealed class RunRequest
{
    public int Version { get; set; } = 1;
    public string Reason { get; set; } = "";
    public string Script { get; set; } = "";
    public string Source { get; set; } = "";
    public string Cwd { get; set; } = "";
    public int ApprovalTimeoutSec { get; set; } = 300;
}

sealed class BrokerStatus
{
    public string Version { get; set; } = "";
    public int Pid { get; set; }
    public bool Elevated { get; set; }
    public bool Dev { get; set; }
    public string User { get; set; } = "";
    public string? AutoApproveUntil { get; set; }
    public int Queued { get; set; }
    /// <summary>Linux: the root screen session the broker runs in, or null.</summary>
    public string? Screen { get; set; }
}

sealed class AuditEntry
{
    public string Time { get; set; } = "";
    public int Id { get; set; }
    public string Event { get; set; } = "";
    public string? Client { get; set; }
    public string? Cwd { get; set; }
    public string? Reason { get; set; }
    public string? Source { get; set; }
    public string? Script { get; set; }
    public int? ExitCode { get; set; }
    public long? DurationMs { get; set; }
    public string? Note { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RunRequest))]
[JsonSerializable(typeof(BrokerStatus))]
[JsonSerializable(typeof(AuditEntry))]
partial class JsonCtx : JsonSerializerContext
{
    /// <summary>Same contract, but keeps non-ASCII text readable in the audit log.</summary>
    static JsonCtx? s_readable;

    public static JsonCtx Readable => s_readable ??= new JsonCtx(new JsonSerializerOptions(Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
