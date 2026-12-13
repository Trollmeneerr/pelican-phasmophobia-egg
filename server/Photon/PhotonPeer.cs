using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;

namespace PhasmoServer.Photon;

/// <summary>One client connection: TCP framing, pings, encryption, and dispatch to the role handler.</summary>
public sealed class PhotonPeer(ConnectionContext connection, PhotonServer server, ILogger log)
{
    private const int MaxFrame = 1024 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(20_000);
    private readonly CancellationTokenSource _closed = new();
    private readonly PhotonCrypto _crypto = new();
    private IPeerHandler? _handler;

    public Session? Session { get; set; }
    public Room? Room { get; set; }
    public Actor? Actor { get; set; }
    public string? Lobby { get; set; }
    public string Remote { get; } = connection.RemoteEndPoint?.ToString() ?? "?";

    public async Task RunAsync()
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed, _closed.Token);
        Task writer = WriteLoop(connection.Transport.Output, linked.Token);
        // Connections that never log in are dropped.
        await using var loginTimer = new Timer(_ => { if (Session == null) Close(); }, null, 15_000, Timeout.Infinite);
        try
        {
            await ReadLoop(connection.Transport.Input.AsStream(leaveOpen: true), linked.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // Normal disconnect.
        }
        catch (Exception ex)
        {
            log.LogWarning("Dropped {Remote}: {Error}", Remote, ex.Message);
        }
        finally
        {
            _handler?.OnDisconnect(this);
            Close();
            await writer;
        }
    }

    public void Close()
    {
        _outgoing.Writer.TryComplete();
        _closed.Cancel();
    }

    public void SendEvent(byte code, Dictionary<byte, byte[]> parameters) => Send(BuildEvent(code, parameters));

    public static byte[] BuildEvent(byte code, Dictionary<byte, byte[]> parameters)
    {
        var b = new List<byte> { code };
        Gp.WriteParams(b, parameters);
        return Frame(4, b.ToArray());
    }

    public void Respond(Operation op, Dictionary<byte, byte[]>? parameters = null, short code = 0, string? message = null)
    {
        var b = new List<byte> { op.Code, (byte)code, (byte)(code >> 8) };
        b.AddRange(message == null ? Gp.Null : Gp.String(message));
        Gp.WriteParams(b, parameters ?? []);
        byte[] body = b.ToArray();
        byte type = op.Internal ? (byte)7 : (byte)3;
        Send(op.Encrypted ? Frame((byte)(type | 0x80), _crypto.Encrypt(body)) : Frame(type, body));
    }

    public void Send(byte[] frame)
    {
        if (!_outgoing.Writer.TryWrite(frame)) Close(); // the client stopped reading
    }

    /// <summary>0xFB, total length, channel, reliable flag, then the Photon message (0xF3, type, body).</summary>
    private static byte[] Frame(byte type, byte[] body)
    {
        var f = new byte[9 + body.Length];
        f[0] = 0xFB;
        BinaryPrimitives.WriteInt32BigEndian(f.AsSpan(1), f.Length);
        f[6] = 1;
        f[7] = 0xF3;
        f[8] = type;
        body.CopyTo(f, 9);
        return f;
    }

    private async Task WriteLoop(PipeWriter output, CancellationToken stop)
    {
        try
        {
            await foreach (byte[] frame in _outgoing.Reader.ReadAllAsync(stop))
                await output.WriteAsync(frame, stop);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            Close();
        }
    }

    private async Task ReadLoop(Stream stream, CancellationToken stop)
    {
        var header = new byte[7];
        while (true)
        {
            await Read(stream, header.AsMemory(0, 5), stop);
            if (header[0] == 0xF0) // ping: reply with server time + the client's time
            {
                var pong = new byte[9];
                pong[0] = 0xF0;
                BinaryPrimitives.WriteInt32BigEndian(pong.AsSpan(1), Environment.TickCount);
                header.AsSpan(1, 4).CopyTo(pong.AsSpan(5));
                Send(pong);
                continue;
            }

            if (header[0] != 0xFB) throw new InvalidDataException("Not a Photon TCP client");
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (length is < 9 or > MaxFrame) throw new InvalidDataException($"Bad frame length {length}");
            await Read(stream, header.AsMemory(5, 2), stop);
            var message = new byte[length - 7];
            await Read(stream, message, stop);
            Handle(message);
        }
    }

    private static async Task Read(Stream stream, Memory<byte> buffer, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(IdleTimeout);
        await stream.ReadExactlyAsync(buffer, timeout.Token);
    }

    private void Handle(byte[] message)
    {
        if (message[0] != 0xF3) throw new InvalidDataException("Bad message header");
        bool encrypted = (message[1] & 0x80) != 0;
        int type = message[1] & 0x7F;
        if (type == 0) // init request
        {
            if (_handler != null) throw new InvalidDataException("Second init message");
            _handler = server.FindRole(message) ?? throw new InvalidDataException("Not the private server mod, or an old version of it");
            Send(Frame(1, [0]));
            return;
        }
        if (_handler == null) throw new InvalidDataException("No init message");
        if (type is not (2 or 6)) return;

        ReadOnlySpan<byte> body = encrypted ? _crypto.Decrypt(message.AsSpan(2)) : message.AsSpan(2);
        int pos = 1;
        var op = new Operation(body[0], Gp.ReadParams(body, ref pos), encrypted, type == 6);
        if (!op.Internal)
        {
            _handler.OnOperation(this, op);
        }
        else if (op.Code == 0) // key exchange
        {
            _crypto.Derive(Gp.AsBytes(op.Get(1)) ?? throw new InvalidDataException("No public key"));
            Respond(op, new() { [1] = Gp.Bytes(_crypto.PublicKey) });
        }
        else if (op.Code == 1) // ping as an operation
        {
            Respond(op, new() { [1] = op.Get(1) ?? Gp.Null, [2] = Gp.Int(Environment.TickCount) });
        }
    }
}

public sealed record Operation(byte Code, Dictionary<byte, byte[]> Params, bool Encrypted, bool Internal)
{
    public byte[]? Get(byte key) => Params.GetValueOrDefault(key);
}

public sealed record Session(string UserId, string AppVersion);

public interface IPeerHandler
{
    void OnOperation(PhotonPeer peer, Operation op);
    void OnDisconnect(PhotonPeer peer);
}
