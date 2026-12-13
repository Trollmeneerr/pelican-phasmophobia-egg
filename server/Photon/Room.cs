namespace PhasmoServer.Photon;

public sealed class Actor(int number, PhotonPeer peer)
{
    public int Number => number;
    public PhotonPeer Peer => peer;
    public PropertyMap Props { get; init; } = new();
    public HashSet<byte> Groups { get; } = [];
}

/// <summary>A game room. Everything happens under one lock, so all players see events in the same order.</summary>
public sealed class Room(string name, string lobby)
{
    private const byte MaxPlayersKey = 255, VisibleKey = 254, OpenKey = 253, CountKey = 252, ListedKey = 250, MasterKey = 248, MaxPlayersIntKey = 243;
    private const int DeleteCacheOnLeave = 2, SuppressEvents = 4, PublishUserId = 8, DeleteNullProps = 16, BroadcastProps = 32;

    private sealed record CachedEvent(int Owner, byte Code, byte[]? Data);

    private readonly object _lock = new();
    private readonly SortedDictionary<int, Actor> _actors = [];
    private readonly List<CachedEvent> _cache = [];
    private readonly PropertyMap _props = new();
    private int _lastActor, _master, _flags;
    private bool _closed;

    public string Name => name;
    public string Lobby => lobby;

    public void Configure(Operation op)
    {
        lock (_lock)
        {
            _props.Merge(Gp.AsHashtable(op.Get(248)), deleteNull: false);
            _flags = Gp.AsInt(op.Get(191)) ?? 0;
            if (Gp.AsBool(op.Get(241)) == true) _flags |= DeleteCacheOnLeave;
            if (Gp.AsBool(op.Get(239)) == true) _flags |= PublishUserId;
            if (Gp.AsBool(op.Get(237)) == true) _flags |= SuppressEvents;
        }
    }

    /// <summary>Returns 0 or a Photon error code. On success the join response and events are already queued.</summary>
    public short Join(PhotonPeer peer, Operation op, bool creating)
    {
        lock (_lock)
        {
            if (_closed) return PhotonError.GameDoesNotExist;
            if (!creating && Joinable() is var error and not 0) return error;

            var actor = new Actor(++_lastActor, peer) { Props = Gp.AsHashtable(op.Get(249)) };
            if ((_flags & PublishUserId) != 0) actor.Props.Set(253, Gp.String(peer.Session!.UserId));

            var others = new PropertyMap();
            foreach (var a in _actors.Values) others[Gp.Int(a.Number)] = Gp.Hashtable(a.Props);
            _actors[actor.Number] = actor;
            if (_master == 0) _master = actor.Number;
            _props.Set(MasterKey, Gp.Int(_master));
            peer.Room = this;
            peer.Actor = actor;

            peer.Respond(op, new()
            {
                [254] = Gp.Int(actor.Number),
                [252] = ActorList(),
                [249] = Gp.Hashtable(others),
                [248] = Gp.Hashtable(_props),
                [191] = Gp.Int(_flags)
            });
            if ((_flags & SuppressEvents) == 0)
                Broadcast(PhotonPeer.BuildEvent(255, new()
                {
                    [254] = Gp.Int(actor.Number),
                    [252] = ActorList(),
                    [249] = Gp.Hashtable(actor.Props)
                }), _actors.Values);
            foreach (var e in _cache) peer.Send(Event(e.Owner, e.Code, e.Data));
            return 0;
        }
    }

    /// <summary>Returns true when the room is now empty and must be removed.</summary>
    public bool Leave(Actor actor)
    {
        lock (_lock)
        {
            if (!_actors.Remove(actor.Number)) return false;
            if (_actors.Count == 0) return _closed = true;

            if ((_flags & DeleteCacheOnLeave) != 0) _cache.RemoveAll(e => e.Owner == actor.Number);
            if (_master == actor.Number)
            {
                _master = _actors.Keys.First();
                _props.Set(MasterKey, Gp.Int(_master));
            }
            if ((_flags & SuppressEvents) == 0)
                Broadcast(PhotonPeer.BuildEvent(254, new()
                {
                    [254] = Gp.Int(actor.Number),
                    [252] = ActorList(),
                    [203] = Gp.Int(_master),
                    [233] = Gp.Bool(false)
                }), _actors.Values);
            return false;
        }
    }

    public void RaiseEvent(Actor sender, Operation op)
    {
        byte code = (byte)(Gp.AsInt(op.Get(244)) ?? 0);
        byte[]? data = op.Get(245);
        int[]? targets = Gp.AsIntArray(op.Get(252));
        byte group = (byte)(Gp.AsInt(op.Get(240)) ?? 0);

        lock (_lock)
        {
            switch (Gp.AsInt(op.Get(247)) ?? 0)
            {
                case 4: // keep for players who join later
                    _cache.Add(new(sender.Number, code, data));
                    break;
                case 5: // same, but owned by the room
                    _cache.Add(new(0, code, data));
                    break;
                case 6: // remove matching events; nothing is sent
                    PropertyMap filter = Gp.AsHashtable(data);
                    _cache.RemoveAll(e => (code == 0 || e.Code == code)
                                          && (targets == null || targets.Contains(e.Owner))
                                          && (filter.Count == 0 || Gp.AsHashtable(e.Data).Includes(filter)));
                    return;
                case 7: // remove events of players who left
                    _cache.RemoveAll(e => e.Owner != 0 && !_actors.ContainsKey(e.Owner));
                    return;
            }

            IEnumerable<Actor> receivers = targets != null
                ? _actors.Values.Where(a => targets.Contains(a.Number))
                : (Gp.AsInt(op.Get(246)) ?? 0) switch
                {
                    1 => _actors.Values,
                    2 => _actors.Values.Where(a => a.Number == _master),
                    _ => _actors.Values.Where(a => a != sender)
                };
            if (group != 0) receivers = receivers.Where(a => a.Groups.Contains(group));
            Broadcast(Event(sender.Number, code, data), receivers);
        }
    }

    public void SetProperties(Actor sender, Operation op)
    {
        lock (_lock)
        {
            int target = Gp.AsInt(op.Get(254)) ?? 0;
            PropertyMap changes = Gp.AsHashtable(op.Get(251));
            PropertyMap? props = target == 0 ? _props : _actors.GetValueOrDefault(target)?.Props;
            if (props == null || !props.Includes(Gp.AsHashtable(op.Get(231))))
            {
                sender.Peer.Respond(op, code: PhotonError.InvalidOperation, message: "Properties were not in the expected state");
                return;
            }

            props.Merge(changes, (_flags & DeleteNullProps) != 0);
            if (target == 0 && Gp.AsInt(changes.Get(MasterKey)) is { } master && _actors.ContainsKey(master)) _master = master;

            sender.Peer.Respond(op);
            // The sender only applies compare-and-swap and broadcast-to-all changes when the event comes back.
            bool toAll = (_flags & BroadcastProps) != 0 || op.Get(231) != null;
            Broadcast(PhotonPeer.BuildEvent(253, new()
            {
                [254] = Gp.Int(sender.Number),
                [253] = Gp.Int(target),
                [251] = Gp.Hashtable(changes)
            }), _actors.Values.Where(a => toAll || a != sender));
        }
    }

    public void ChangeGroups(Actor actor, Operation op)
    {
        lock (_lock)
        {
            // An empty array means "all groups".
            if (Gp.AsBytes(op.Get(239)) is { } remove)
            {
                if (remove.Length == 0) actor.Groups.Clear();
                actor.Groups.ExceptWith(remove);
            }
            if (Gp.AsBytes(op.Get(238)) is { } add)
                actor.Groups.UnionWith(add.Length == 0 ? Enumerable.Range(1, 255).Select(i => (byte)i) : add);
        }
    }

    public short CheckJoinable()
    {
        lock (_lock) return _closed ? PhotonError.GameDoesNotExist : Joinable();
    }

    public bool Matches(PropertyMap expected)
    {
        lock (_lock) return !_closed && _actors.Count > 0 && Visible && Joinable() == 0 && _props.Includes(expected);
    }

    /// <summary>What the lobby browser shows, or null when the room is hidden.</summary>
    public PropertyMap? ListEntry()
    {
        lock (_lock)
        {
            if (_closed || !Visible || _actors.Count == 0) return null;
            var entry = new PropertyMap();
            foreach (byte key in new[] { MaxPlayersKey, OpenKey, MaxPlayersIntKey })
                if (_props.Get(key) is { } v) entry.Set(key, v);
            entry.Set(CountKey, Gp.Byte((byte)_actors.Count));
            foreach (string key in Gp.AsStringArray(_props.Get(ListedKey)) ?? [])
                if (_props.TryGetValue(Gp.String(key), out var v)) entry[Gp.String(key)] = v;
            return entry;
        }
    }

    private bool Visible => Gp.AsBool(_props.Get(VisibleKey)) ?? true;

    private short Joinable()
    {
        if (Gp.AsBool(_props.Get(OpenKey)) == false) return PhotonError.GameClosed;
        int max = Gp.AsInt(_props.Get(MaxPlayersIntKey)) ?? Gp.AsInt(_props.Get(MaxPlayersKey)) ?? 0;
        return max > 0 && _actors.Count >= max ? PhotonError.GameFull : (short)0;
    }

    private byte[] ActorList() => Gp.IntArray(_actors.Keys);

    private static byte[] Event(int sender, byte code, byte[]? data)
    {
        var p = new Dictionary<byte, byte[]> { [254] = Gp.Int(sender) };
        if (data != null) p[245] = data;
        return PhotonPeer.BuildEvent(code, p);
    }

    private static void Broadcast(byte[] frame, IEnumerable<Actor> receivers)
    {
        foreach (var a in receivers) a.Peer.Send(frame);
    }
}

public static class PhotonError
{
    public const short OperationNotAllowed = -3, InvalidOperation = -2, InvalidAuthentication = 32767, GameIdAlreadyExists = 32766,
        GameFull = 32765, GameClosed = 32764, NoRandomMatch = 32760, GameDoesNotExist = 32758, RejoinNotFound = 32748;
}
