"""Plays through login, lobby, room and gameplay messages against a running server, as two players.

Deliberately shares no code with the server, so a mistake in the protocol code can't hide itself.
Needs: pip install cryptography
Usage: python smoketest.py <host>:<port>/<key>/<fingerprint>
"""
import hashlib
import http.client
import json
import secrets
import socket
import ssl
import struct
import sys
import threading
import time

from cryptography.hazmat.primitives import padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

PRIME = int(
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD"
    "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A63A3620FFFFFFFFFFFFFFFF", 16)


class B(int):
    """A Photon byte."""


def varint(v):
    out = b""
    while v >= 0x80:
        out += bytes([v & 0x7F | 0x80])
        v >>= 7
    return out + bytes([v])


def enc(v):
    if v is None:
        return b"\x08"
    if isinstance(v, bool):
        return b"\x1c" if v else b"\x1b"
    if isinstance(v, B):
        return bytes([3, v]) if v else b"\x22"
    if isinstance(v, int):
        if v == 0:
            return b"\x1e"
        if 0 < v < 256:
            return bytes([11, v])
        if 0 < v < 65536:
            return b"\x0d" + struct.pack("<H", v)
        return b"\x09" + varint(((v << 1) ^ (v >> 31)) & 0xFFFFFFFF)
    if isinstance(v, float):
        return b"\x05" + struct.pack("<f", v)
    if isinstance(v, str):
        return b"\x07" + varint(len(v.encode())) + v.encode()
    if isinstance(v, bytes):
        return b"\x43" + varint(len(v)) + v
    if isinstance(v, dict):
        return b"\x15" + varint(len(v)) + b"".join(enc(k) + enc(x) for k, x in v.items())
    if isinstance(v, tuple):  # int[]
        return b"\x49" + varint(len(v)) + b"".join(varint(x << 1) for x in v)
    if isinstance(v, list):  # object[]
        return b"\x17" + varint(len(v)) + b"".join(enc(x) for x in v)
    raise TypeError(type(v))


class Reader:
    def __init__(self, data):
        self.d, self.p = data, 0

    def take(self, n):
        self.p += n
        assert self.p <= len(self.d), "message too short"
        return self.d[self.p - n:self.p]

    def byte(self):
        return self.take(1)[0]

    def var(self):
        v = s = 0
        while True:
            b = self.byte()
            v |= (b & 0x7F) << s
            s += 7
            if b < 0x80:
                return v

    def value(self):
        t = self.byte()
        if t in (8, 27, 28, 29, 30, 34):
            return {8: None, 27: False, 28: True, 34: B(0)}.get(t, 0)
        if t == 3:
            return B(self.byte())
        if t == 11:
            return self.byte()
        if t == 13:
            return struct.unpack("<H", self.take(2))[0]
        if t == 9:
            v = self.var()
            return (v >> 1) ^ -(v & 1)
        if t == 5:
            return struct.unpack("<f", self.take(4))[0]
        if t == 7:
            return self.take(self.var()).decode()
        if t == 67:
            return self.take(self.var())
        if t == 21:
            return {self.value(): self.value() for _ in range(self.var())}
        if t == 23:
            return [self.value() for _ in range(self.var())]
        if t == 71:
            return [self.take(self.var()).decode() for _ in range(self.var())]
        if t == 73:
            return tuple((v >> 1) ^ -(v & 1) for v in (self.var() for _ in range(self.var())))
        raise ValueError(f"type {t}")

    def params(self):
        return {self.byte(): self.value() for _ in range(self.byte())}


class Peer:
    def __init__(self, host, role):
        self.s = socket.create_connection((host, PORT), 10)
        self.frame(0, b"\x06\x01" + bytes(5) + f"private-{role}".encode().ljust(32, b"\0"))
        assert self.message()[0] == 1, "no init response"
        self.key = None

    def exact(self, n):
        out = b""
        while len(out) < n:
            part = self.s.recv(n - len(out))
            if not part:
                raise EOFError("server closed the connection")
            out += part
        return out

    def frame(self, kind, body):
        self.s.sendall(b"\xfb" + struct.pack(">i", 9 + len(body)) + b"\x00\x01\xf3" + bytes([kind]) + body)

    def message(self):
        head = self.exact(9)
        assert head[0] == 0xFB and head[7] == 0xF3
        body = self.exact(struct.unpack(">i", head[1:5])[0] - 9)
        if head[8] & 0x80:
            d = Cipher(algorithms.AES(self.key), modes.CBC(bytes(16))).decryptor()
            u = padding.PKCS7(128).unpadder()
            body = u.update(d.update(body) + d.finalize()) + u.finalize()
        return head[8] & 0x7F, body

    def encrypt(self):
        secret = secrets.randbits(160)
        self.frame(6, b"\x00\x01\x01" + enc(pow(22, secret, PRIME).to_bytes(96, "big").lstrip(b"\0")))
        kind, body = self.message()
        assert kind == 7
        r = Reader(body[3:])
        assert r.value() is None
        shared = pow(int.from_bytes(r.params()[1], "big"), secret, PRIME)
        self.key = hashlib.sha256(shared.to_bytes(96, "big").lstrip(b"\0")).digest()

    def send(self, code, params, crypt=False):
        body = bytes([code, len(params)]) + b"".join(bytes([k]) + enc(v) for k, v in params.items())
        if crypt:
            p = padding.PKCS7(128).padder()
            e = Cipher(algorithms.AES(self.key), modes.CBC(bytes(16))).encryptor()
            body = e.update(p.update(body) + p.finalize()) + e.finalize()
        self.frame(0x82 if crypt else 2, body)

    def response(self, code):
        while True:
            kind, body = self.message()
            if kind == 3:
                assert body[0] == code, f"expected response {code}, got {body[0]}"
                r = Reader(body[3:])
                r.value()
                return struct.unpack("<h", body[1:3])[0], r.params()

    def event(self, code):
        while True:
            kind, body = self.message()
            if kind == 4 and body[0] == code:
                return Reader(body[1:]).params()

    def call(self, code, params, crypt=False):
        self.send(code, params, crypt)
        return self.response(code)

    def login(self, params):
        self.encrypt()
        return self.call(230, params, True)


def to_master(host, key, user):
    ns = Peer(host, "name")
    code, r = ns.login({220: "test", 224: key, 225: user, 210: "eu"})
    assert code == 0 and r[225] == user and r[230] == f"private-master.invalid:{PORT}", r
    master = Peer(host, "master")
    code, r = master.login({221: r[221]})
    assert code == 0
    return master


def to_game(host, reply):
    assert reply[230] == f"private-game.invalid:{PORT}"
    game = Peer(host, "game")
    assert game.login({221: reply[221]})[0] == 0
    return game


def check_photon(host, key):
    assert Peer(host, "name").login({224: "wrong-key-wrong-key", 220: "test"})[0] == 32767
    print("ok  wrong access key is refused")

    a, b = to_master(host, key, "alice"), to_master(host, key, "bob")
    print("ok  key exchange, encrypted login, name -> master hand-over")
    assert b.call(229, {})[0] == 0
    assert b.event(230)[222] == {}

    room = "smoke-" + secrets.token_hex(4)
    assert b.call(226, {255: room})[0] == 32758
    code, r = a.call(227, {255: room})
    assert code == 0
    ga = to_game(host, r)
    props = {B(255): B(2), B(253): True, B(254): True, B(250): ["map"], "map": 6}
    code, r = ga.call(227, {255: room, 248: props, 249: {B(255): "Alice"}, 191: 2 | 8 | 16 | 32})
    assert code == 0 and r[254] == 1 and r[248][B(248)] == 1 and r[248]["map"] == 6, r
    joined = ga.event(255)
    assert joined[254] == 1 and joined[249][B(253)] == "alice"
    listed = b.event(229)[222][room]
    assert listed["map"] == 6 and listed[B(252)] == 1
    print("ok  create room, lobby list update")

    # Two buffered RPC-like events, one of which is removed again using a filter.
    ga.send(253, {244: B(200), 245: {B(0): 1001, B(4): [1.5, "x"]}, 247: B(4)})
    ga.send(253, {244: B(200), 245: {B(0): 1002}, 247: B(4)})
    ga.send(253, {244: B(200), 245: {B(0): 1002}, 247: B(6)})
    ga.call(252, {251: {"ready": True}, 254: 1})

    code, r = b.call(226, {255: room})
    assert code == 0
    gb = to_game(host, r)
    code, r = gb.call(226, {255: room, 249: {B(255): "Bob"}})
    assert code == 0 and r[254] == 2 and r[252] == (1, 2) and r[249][1]["ready"] is True, r
    assert gb.event(255)[254] == 2
    assert gb.event(200) == {254: 1, 245: {B(0): 1001, B(4): [1.5, "x"]}}
    assert ga.event(255)[249][B(255)] == "Bob"
    print("ok  second player joins and gets players, properties and buffered events")

    assert to_master(host, key, "carol").call(226, {255: room})[0] == 32765
    print("ok  full room refuses a third player")

    gb.send(253, {244: B(201), 245: [2, 0.25]})
    assert ga.event(201) == {254: 2, 245: [2, 0.25]}
    ga.send(253, {244: B(202), 245: "all", 246: B(1)})
    assert ga.event(202)[245] == gb.event(202)[245] == "all"
    ga.send(253, {244: B(203), 245: "just you", 252: (2,)})
    assert gb.event(203)[245] == "just you"
    print("ok  events to others, everyone and one player (and the removed event never arrived)")

    assert gb.call(252, {251: {B(248): 2}, 231: {B(248): 7}})[0] == -2
    assert gb.call(252, {251: {B(248): 2}, 231: {B(248): 1}})[0] == 0
    assert ga.event(253)[251] == {B(248): 2}
    gb.s.close()
    left = ga.event(254)
    assert left[254] == 2 and left[203] == 1 and left[252] == (1,)
    print("ok  host switch, and host takes over when the other player drops")


def check_lobbies(host, key, lobbies=2, players=4, messages=300):
    """Full lobbies at the same time, everyone sending like in a busy match. Nothing may get lost, mixed up or reordered."""
    rooms = []
    for n in range(lobbies):
        room, peers = "full-" + secrets.token_hex(4), []
        for p in range(players):
            op = 226 if p else 227
            code, r = to_master(host, key, f"player-{n}-{p}").call(op, {255: room})
            assert code == 0
            peers.append(to_game(host, r))
            code, r = peers[p].call(op, {255: room, 248: {B(255): B(players)}} if p == 0 else {255: room})
            assert code == 0 and r[254] == p + 1
        rooms.append(peers)

    errors = []

    def play(n, me, peer):
        try:
            seen = dict.fromkeys((a for a in range(1, players + 1) if a != me), 0)

            def send():
                for i in range(messages):
                    peer.send(253, {244: B(201), 245: [n, i, "x" * 60]})
                    time.sleep(0.01)

            sender = threading.Thread(target=send)
            sender.start()
            for _ in range(messages * len(seen)):
                e = peer.event(201)
                assert e[245][:2] == [n, seen[e[254]]], e
                seen[e[254]] += 1
            sender.join()
        except Exception as ex:
            errors.append(repr(ex))

    threads = [threading.Thread(target=play, args=(n, p + 1, peer)) for n, peers in enumerate(rooms) for p, peer in enumerate(peers)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    assert not errors, errors
    print(f"ok  {lobbies} lobbies of {players} players at once: all {lobbies * players * (players - 1) * messages} messages arrived, in order")


def check_services(host, key, fingerprint):
    ctx = ssl.create_default_context()
    ctx.check_hostname, ctx.verify_mode = False, ssl.CERT_NONE

    def request(url, body=None, access=key, token=""):
        c = http.client.HTTPSConnection(host, PORT, context=ctx, timeout=10)
        c.connect()
        assert hashlib.sha256(c.sock.getpeercert(True)).hexdigest().upper() == fingerprint
        c.request("GET" if body is None else "POST", url, None if body is None else json.dumps(body), {"X-Private-Key": access, "Authorization": "Bearer " + token})
        r = c.getresponse()
        text = r.read()
        return r.status, json.loads(text) if text else None

    auth = "/player-auth.services.api.unity.com/v1/authentication/"
    assert request(auth + "anonymous", {}, "nope")[0] == 403
    ticket = (struct.pack("<iQQ", 20, 1, 76561190000000001) + bytes(30)).hex()
    status, first = request(auth + "external-token/steampowered.com", {"token": ticket})
    assert status == 200 and first["user"]["externalIds"][0]["externalId"] == "76561190000000001"
    assert request(auth + "session-token", {"sessionToken": first["sessionToken"]})[1]["userId"] == first["userId"]
    assert request(auth + "session-token", {"sessionToken": "official"})[0] == 401
    status, r = request("/config.services.api.unity.com/settings", {})
    assert status == 200 and "settings" in r["configs"]
    status, r = request("/cloud-code.services.api.unity.com/v1/projects/x/modules/PlayerModule/PlayerAuthenticate", {})
    assert status == 200 and r["output"]["banStatus"] is False
    player = "/cloud-code.services.api.unity.com/v1/projects/x/modules/PlayerModule/"
    mine = {"params": {"accountID": "", "unityID": first["userId"]}}
    for badge in ("SmokeTest", "SmokeTest", "not valid!"):  # always "success", but only real names are kept
        assert request(player + "SetChallengeTrophy", {"params": {"eventName": badge}}, token=first["idToken"])[1]["output"] is True
    assert request(player + "GetPlayerBadges", mine)[1]["output"] == ["SmokeTest"]
    assert request(player + "GetPlayerBadges", {"params": {"unityID": "someone-else"}})[1]["output"] == []
    event = request("/cloud-code.services.api.unity.com/v1/projects/x/modules/SeasonalEventModule/GetEventProgress", {})[1]["output"]["progress"]
    assert [t["id"] for t in event["tasks"]] == [100, 101, 200] and event["trophyStages"] == [100, 800, 1800, 3300], event
    assert event["claimedRewards"] == [] and event["playerHolidayScore"] == 0
    assert isinstance(request(player + "GetPlayerCosmetics", mine)[1]["output"]["items"], list)
    assert request("/unknown.example/anything")[0] == 404
    print("ok  HTTPS services: pinned certificate, access key, login, config, cloud code, badges, event, cosmetics")


if __name__ == "__main__":
    target, access_key, cert = sys.argv[1].split("/")
    target, PORT = target.split(":")
    PORT = int(PORT)
    check_services(target, access_key, cert)
    check_photon(target, access_key)
    check_lobbies(target, access_key)
    print("ALL PASSED")
