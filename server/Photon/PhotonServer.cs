using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Connections;

namespace PhasmoServer.Photon;

/// <summary>
/// Photon's three server roles (name, master, game), all on one port.
/// Addresses handed to clients use a placeholder host: the mod reads the role from it and fills in the server the
/// player uses, so the server never needs to know its own public address.
/// </summary>
public sealed class PhotonServer(ServerConfig config, ILogger<PhotonServer> log)
{
    private const int MaxConnections = 256;
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, (Session Session, DateTime Expires)> _tokens = new();
    private readonly ConcurrentDictionary<(string Version, string Name), Room> _rooms = new();
    private readonly ConcurrentDictionary<PhotonPeer, byte> _masterPeers = new();
    private int _connections;

    public async Task Serve(ConnectionContext connection)
    {
        if (Interlocked.Increment(ref _connections) <= MaxConnections)
        {
            try
            {
                await new PhotonPeer(connection, this, log).RunAsync();
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Connection failed");
            }
        }
        Interlocked.Decrement(ref _connections);
    }

    /// <summary>The mod names the role it wants in the first message, where Photon normally puts the app ID.</summary>
    public IPeerHandler? FindRole(ReadOnlySpan<byte> init)
    {
        if (init.IndexOf("private-name"u8) >= 0) return new NameRole(this);
        if (init.IndexOf("private-master"u8) >= 0) return new MasterRole(this);
        if (init.IndexOf("private-game"u8) >= 0) return new GameRole(this);
        return null;
    }

    private string Address(string role) => $"private-{role}.invalid:{config.Port}";

    private string IssueToken(Session session)
    {
        foreach (var (old, entry) in _tokens)
            if (entry.Expires < DateTime.UtcNow) _tokens.TryRemove(old, out _);
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _tokens[token] = (session, DateTime.UtcNow + TokenLifetime);
        return token;
    }

    /// <summary>Accepts a token from an earlier role, or the server's access key (sent as the Photon app ID).</summary>
    private bool Login(PhotonPeer peer, Operation op)
    {
        if (Gp.AsString(op.Get(221)) is { } token && _tokens.TryGetValue(token, out var entry) && entry.Expires > DateTime.UtcNow)
        {
            peer.Session = entry.Session;
            return true;
        }

        byte[] given = Encoding.UTF8.GetBytes(Gp.AsString(op.Get(224)) ?? "");
        if (op.Encrypted && CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(config.AccessKey)))
        {
            string userId = Gp.AsString(op.Get(225)) is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N");
            peer.Session = new Session(userId, Gp.AsString(op.Get(220)) ?? "");
            return true;
        }

        log.LogWarning("Rejected login from {Remote}: wrong access key", peer.Remote);
        peer.Respond(op, code: PhotonError.InvalidAuthentication, message: "Wrong access key");
        return false;
    }

    private Room? FindRoom(PhotonPeer peer, string? name) =>
        name != null && _rooms.TryGetValue((peer.Session!.AppVersion, name), out var room) ? room : null;

    private void RoomChanged(string version, Room room)
    {
        PropertyMap? entry = room.ListEntry();
        if (entry == null)
        {
            entry = new PropertyMap();
            entry.Set(251, Gp.Bool(true)); // removed from the list
        }
        byte[] update = PhotonPeer.BuildEvent(229, new()
        {
            [222] = Gp.Hashtable([new(Gp.String(room.Name), Gp.Hashtable(entry))])
        });
        foreach (var peer in _masterPeers.Keys)
            if (peer.Lobby == room.Lobby && peer.Session?.AppVersion == version) peer.Send(update);
    }

    private byte[] RoomList(PhotonPeer peer, string lobby)
    {
        var list = new PropertyMap();
        foreach (var (key, room) in _rooms)
            if (key.Version == peer.Session!.AppVersion && room.Lobby == lobby && room.ListEntry() is { } entry)
                list[Gp.String(room.Name)] = Gp.Hashtable(entry);
        return Gp.Hashtable(list);
    }

    private static string LobbyOf(Operation op) => Gp.AsString(op.Get(213)) ?? "";

    private sealed class NameRole(PhotonServer server) : IPeerHandler
    {
        public void OnOperation(PhotonPeer peer, Operation op)
        {
            switch (op.Code)
            {
                case 220: // regions
                    peer.Respond(op, new()
                    {
                        [210] = Gp.StringArray(["eu"]),
                        [230] = Gp.StringArray([server.Address("master")])
                    });
                    break;
                case 230 when server.Login(peer, op):
                    peer.Respond(op, new()
                    {
                        [230] = Gp.String(server.Address("master")),
                        [221] = Gp.String(server.IssueToken(peer.Session!)),
                        [225] = Gp.String(peer.Session!.UserId),
                        [196] = Gp.String("default")
                    });
                    break;
                case 230:
                    break;
                default:
                    peer.Respond(op, code: PhotonError.OperationNotAllowed, message: "Not available on the name server");
                    break;
            }
        }

        public void OnDisconnect(PhotonPeer peer) { }
    }

    private sealed class MasterRole(PhotonServer server) : IPeerHandler
    {
        public void OnDisconnect(PhotonPeer peer) => server._masterPeers.TryRemove(peer, out _);

        public void OnOperation(PhotonPeer peer, Operation op)
        {
            if (op.Code == 230)
            {
                if (!server.Login(peer, op)) return;
                server._masterPeers[peer] = 0;
                peer.Respond(op, new()
                {
                    [221] = Gp.String(server.IssueToken(peer.Session!)),
                    [225] = Gp.String(peer.Session!.UserId)
                });
                SendStats(peer);
                return;
            }
            if (peer.Session == null)
            {
                peer.Respond(op, code: PhotonError.OperationNotAllowed, message: "Log in first");
                return;
            }

            string? name = Gp.AsString(op.Get(255));
            bool createIfMissing = Gp.AsInt(op.Get(215)) == 1;
            switch (op.Code)
            {
                case 229: // join lobby
                    peer.Lobby = LobbyOf(op);
                    peer.Respond(op);
                    peer.SendEvent(230, new() { [222] = server.RoomList(peer, peer.Lobby) });
                    break;
                case 228: // leave lobby
                    peer.Lobby = null;
                    peer.Respond(op);
                    break;
                case 227: // create
                    if (server.FindRoom(peer, name) != null)
                        peer.Respond(op, code: PhotonError.GameIdAlreadyExists, message: "A room with that name exists");
                    else
                        SendToGame(peer, op, string.IsNullOrEmpty(name) ? Guid.NewGuid().ToString() : name);
                    break;
                case 226: // join
                    Room? room = server.FindRoom(peer, name);
                    short error = room?.CheckJoinable() ?? (createIfMissing ? (short)0 : PhotonError.GameDoesNotExist);
                    if (error != 0 || name == null)
                        peer.Respond(op, code: error != 0 ? error : PhotonError.GameDoesNotExist, message: "Cannot join room");
                    else
                        SendToGame(peer, op, name);
                    break;
                case 225: // join random
                    PropertyMap expected = Gp.AsHashtable(op.Get(248));
                    Room? match = server._rooms
                        .Where(r => r.Key.Version == peer.Session.AppVersion && r.Value.Lobby == LobbyOf(op) && r.Value.Matches(expected))
                        .Select(r => r.Value).FirstOrDefault();
                    if (match != null) SendToGame(peer, op, match.Name);
                    else if (createIfMissing) SendToGame(peer, op, string.IsNullOrEmpty(name) ? Guid.NewGuid().ToString() : name);
                    else peer.Respond(op, code: PhotonError.NoRandomMatch, message: "No match found");
                    break;
                case 217: // room list on request (the SQL filter is ignored; private servers are small)
                    peer.Respond(op, new() { [222] = server.RoomList(peer, LobbyOf(op)) });
                    break;
                case 222: // friends
                    int count = Gp.AsStringArray(op.Get(1))?.Length ?? 0;
                    peer.Respond(op, new()
                    {
                        [1] = Gp.BoolArray(new bool[count]),
                        [2] = Gp.StringArray(Enumerable.Repeat("", count).ToArray())
                    });
                    break;
                case 218: // server settings
                    peer.Respond(op);
                    break;
                default:
                    peer.Respond(op, code: PhotonError.InvalidOperation, message: $"Operation {op.Code} is not supported");
                    break;
            }
        }

        private void SendToGame(PhotonPeer peer, Operation op, string room) => peer.Respond(op, new()
        {
            [255] = Gp.String(room),
            [230] = Gp.String(server.Address("game")),
            [221] = Gp.String(server.IssueToken(peer.Session!))
        });

        private void SendStats(PhotonPeer peer) => peer.SendEvent(226, new()
        {
            [227] = Gp.Int(server._masterPeers.Count),
            [228] = Gp.Int(server._rooms.Count),
            [229] = Gp.Int(Math.Max(0, server._connections - server._masterPeers.Count))
        });
    }

    private sealed class GameRole(PhotonServer server) : IPeerHandler
    {
        public void OnDisconnect(PhotonPeer peer) => Leave(peer);

        public void OnOperation(PhotonPeer peer, Operation op)
        {
            if (op.Code == 230)
            {
                if (server.Login(peer, op)) peer.Respond(op, new() { [225] = Gp.String(peer.Session!.UserId) });
                return;
            }
            if (peer.Session == null || (peer.Room == null) != (op.Code is 227 or 226))
            {
                peer.Respond(op, code: PhotonError.OperationNotAllowed, message: "Not allowed right now");
                return;
            }

            switch (op.Code)
            {
                case 227 or 226:
                    Enter(peer, op);
                    break;
                case 254:
                    Leave(peer);
                    peer.Respond(op);
                    break;
                case 253:
                    peer.Room!.RaiseEvent(peer.Actor!, op);
                    break;
                case 252:
                    peer.Room!.SetProperties(peer.Actor!, op);
                    server.RoomChanged(peer.Session.AppVersion, peer.Room);
                    break;
                case 248:
                    peer.Room!.ChangeGroups(peer.Actor!, op);
                    break;
                default:
                    peer.Respond(op, code: PhotonError.InvalidOperation, message: $"Operation {op.Code} is not supported");
                    break;
            }
        }

        private void Enter(PhotonPeer peer, Operation op)
        {
            string? name = Gp.AsString(op.Get(255));
            int mode = Gp.AsInt(op.Get(215)) ?? 0;
            if (string.IsNullOrEmpty(name) || mode == 3)
            {
                peer.Respond(op, code: PhotonError.RejoinNotFound, message: "Rejoining is not supported");
                return;
            }

            var key = (peer.Session!.AppVersion, name);
            bool creating = false;
            if (!server._rooms.TryGetValue(key, out Room? room))
            {
                if (op.Code == 226 && mode != 1)
                {
                    peer.Respond(op, code: PhotonError.GameDoesNotExist, message: "Room does not exist");
                    return;
                }
                var created = new Room(name, LobbyOf(op));
                created.Configure(op);
                room = server._rooms.GetOrAdd(key, created);
                creating = room == created;
            }
            if (op.Code == 227 && !creating)
            {
                peer.Respond(op, code: PhotonError.GameIdAlreadyExists, message: "A room with that name exists");
                return;
            }

            short error = room.Join(peer, op, creating);
            if (error != 0)
            {
                peer.Respond(op, code: error, message: "Cannot join room");
                return;
            }
            server.Log("{User} joined room {Room}", peer, room);
            server.RoomChanged(peer.Session.AppVersion, room);
        }

        private void Leave(PhotonPeer peer)
        {
            if (peer.Room is not { } room || peer.Actor is not { } actor) return;
            peer.Room = null;
            peer.Actor = null;
            string version = peer.Session!.AppVersion;
            if (room.Leave(actor)) server._rooms.TryRemove(new((version, room.Name), room));
            server.Log("{User} left room {Room}", peer, room);
            server.RoomChanged(version, room);
        }
    }

#pragma warning disable CA2254 // the two callers pass constant templates
    private void Log(string template, PhotonPeer peer, Room room) => log.LogInformation(template, peer.Session?.UserId, room.Name);
#pragma warning restore CA2254
}
