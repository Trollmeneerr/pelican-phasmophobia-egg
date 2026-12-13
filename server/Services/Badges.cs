using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhasmoServer.Services;

/// <summary>
/// Remembers which badges players earned here, in badges.json in the data folder. They only exist on this server.
/// Without this the game shows "failed to unlock badge" after a match and tries again after every next one.
/// badge-unlocks.json in the same folder ({"allPlayers": true, "badges": [...]}) can hand every player every badge:
/// the listed ones plus any badge someone earned here. It is read again whenever it changes, so no restart is needed.
/// </summary>
public sealed class BadgeStore
{
    private const int MaxPerPlayer = 200, MaxPlayers = 1000;
    private readonly string _file;
    private readonly ILogger<BadgeStore> _log;
    private readonly Dictionary<string, SortedSet<string>> _badges = [];
    private readonly string _unlocksFile;
    private DateTime _unlocksStamp = DateTime.MinValue;
    private string[]? _unlocked;
    private readonly object _unlocksLock = new();

    public BadgeStore(ServerConfig config, ILogger<BadgeStore> log)
    {
        _log = log;
        _file = Path.Combine(config.DataDir, "badges.json");
        _unlocksFile = Path.Combine(config.DataDir, "badge-unlocks.json");
        try
        {
            if (File.Exists(_file)) _badges = JsonSerializer.Deserialize<Dictionary<string, SortedSet<string>>>(File.ReadAllText(_file)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _log.LogWarning("Could not read {File}, starting without badges: {Error}", _file, ex.Message);
        }
    }

    public async Task<string[]> Get(ServiceCall call)
    {
        string? player = Param(await call.Body(), "unityID");
        if (string.IsNullOrEmpty(player)) player = Caller(call);
        string[]? everyone = Unlocked();
        lock (_badges)
        {
            if (everyone == null) return player != null && _badges.TryGetValue(player, out var owned) ? [.. owned] : [];
            var all = new SortedSet<string>(everyone);
            foreach (var set in _badges.Values) all.UnionWith(set);
            return [.. all];
        }
    }

    /// <summary>The badges every player gets, or null when badge-unlocks.json is missing or switched off.</summary>
    private string[]? Unlocked()
    {
        try
        {
            DateTime stamp = File.Exists(_unlocksFile) ? File.GetLastWriteTimeUtc(_unlocksFile) : DateTime.MinValue;
            lock (_unlocksLock)
            {
                if (stamp == _unlocksStamp) return _unlocked;
                _unlocksStamp = stamp;
                _unlocked = null;
                if (stamp == DateTime.MinValue) return null;
                if (JsonNode.Parse(File.ReadAllText(_unlocksFile)) is not JsonObject root
                    || root["allPlayers"] is not JsonValue on || !on.TryGetValue(out bool enabled) || !enabled) return null;
                _unlocked = root["badges"] is JsonArray list
                    ? [.. list.Select(n => n is JsonValue v && v.TryGetValue(out string? b) ? b : null).Where(Valid).Select(b => b!).Distinct()]
                    : [];
                _log.LogInformation("Every player has every badge ({Count} listed)", _unlocked.Length);
                return _unlocked;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not read {File}: {Error}", _unlocksFile, ex.Message);
            return _unlocked;
        }
    }

    private static bool Valid([NotNullWhen(true)] string? badge) =>
        !string.IsNullOrEmpty(badge) && badge.Length <= 64 && badge.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>Always true, also when the badge can't be kept: false makes the game show an error.</summary>
    public async Task<bool> Add(ServiceCall call)
    {
        string? player = Caller(call), badge = Param(await call.Body(), "eventName");
        if (player == null || !Valid(badge))
        {
            _log.LogWarning("Badge not saved: player {Player}, badge {Badge}", player ?? "unknown", badge == null ? "missing" : "invalid");
            return true;
        }
        lock (_badges)
        {
            if (!_badges.TryGetValue(player, out var owned))
            {
                if (_badges.Count >= MaxPlayers) return true;
                _badges[player] = owned = [];
            }
            if (owned.Contains(badge)) return true;
            if (owned.Count >= MaxPerPlayer) return true;
            owned.Add(badge);
            try
            {
                File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_badges));
                File.Move(_file + ".tmp", _file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Badge kept until the next restart only: {Error}", ex.Message);
            }
        }
        return true;
    }

    /// <summary>Arguments are sent as {"params": {"name": value}}.</summary>
    private static string? Param(JsonObject body, string name) =>
        body["params"] is JsonObject args && args[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>The player ID in the sign-in token. Not verified: the access key already decides who gets in.</summary>
    private static string? Caller(ServiceCall call)
    {
        string[] token = call.Http.Request.Headers.Authorization.ToString().Split('.');
        if (token.Length != 3) return null;
        try
        {
            string claims = token[1].Replace('-', '+').Replace('_', '/');
            claims = claims.PadRight((claims.Length + 3) / 4 * 4, '=');
            return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(claims))) is JsonObject c
                   && c["sub"] is JsonValue sub && sub.TryGetValue(out string? id) && id.Length is > 0 and <= 64 ? id : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
