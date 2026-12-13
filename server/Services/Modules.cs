using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhasmoServer.Services;

public sealed record ServiceCall(HttpContext Http, string Method, string Path)
{
    public async Task<JsonObject> Body()
    {
        try
        {
            return await JsonNode.ParseAsync(Http.Request.Body) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>Stands in for one online service. Return null for calls it doesn't know: they are logged and get a 404.</summary>
public interface IServiceModule
{
    string Host { get; }
    Task<IResult?> Handle(ServiceCall call);
}

/// <summary>
/// Unity Authentication. The access key decides who may use the server, so the Steam ticket isn't verified
/// (that needs the publisher's Steam key); it only gives each player a stable ID.
/// </summary>
public sealed class AuthModule : IServiceModule
{
    private const string ProjectId = "1fae8409-110c-4d70-a61a-5d0ddfd3c2f6";
    private const string EnvironmentId = "9c52742a-66b4-48aa-8a08-6baf2035138f";
    private readonly byte[] _signingKey = RandomNumberGenerator.GetBytes(32);

    public string Host => "player-auth.services.api.unity.com";

    public async Task<IResult?> Handle(ServiceCall call)
    {
        const string prefix = "/v1/authentication/";
        if (call.Method != "POST" || !call.Path.StartsWith(prefix)) return null;

        JsonObject body = await call.Body();
        string? steamId = null;
        string seed;
        switch (call.Path[prefix.Length..])
        {
            case "external-token/steampowered.com":
                steamId = SteamIdFromTicket(Text(body, "token"));
                seed = steamId ?? Guid.NewGuid().ToString();
                break;
            case "session-token":
                string session = Text(body, "sessionToken");
                // Sessions from the official service look different and must not be mixed in.
                if (!session.StartsWith("private-"))
                    return Results.Json(new { title = "INVALID_SESSION_TOKEN", detail = "Sign in again", status = 401 }, statusCode: 401);
                seed = session["private-".Length..];
                break;
            case "anonymous":
                seed = Guid.NewGuid().ToString();
                break;
            default:
                return null;
        }

        string userId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..28];
        return Results.Json(new
        {
            userId,
            idToken = CreateToken(userId),
            sessionToken = "private-" + seed,
            expiresIn = 86400,
            user = new
            {
                id = userId,
                disabled = false,
                createdAt = "1700000000",
                externalIds = steamId == null ? [] : new[] { new { providerId = "steampowered.com", externalId = steamId } }
            }
        });
    }

    private static string Text(JsonObject body, string key) => body[key] is JsonValue v && v.TryGetValue(out string? s) ? s : "";

    private static string? SteamIdFromTicket(string hex)
    {
        try
        {
            byte[] ticket = Convert.FromHexString(hex.Replace("-", ""));
            // Session ticket: int32 length (20), 8-byte token, 8-byte SteamID.
            if (ticket.Length < 20 || BinaryPrimitives.ReadInt32LittleEndian(ticket) != 20) return null;
            return BinaryPrimitives.ReadUInt64LittleEndian(ticket.AsSpan(12)).ToString();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private string CreateToken(string userId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string head = Encode(new { alg = "HS256", typ = "JWT", kid = "private" });
        string claims = Encode(new
        {
            aud = new[] { "idd:" + Guid.NewGuid(), "envName:production", "envId:" + EnvironmentId, "upid:" + ProjectId },
            iat = now, nbf = now, exp = now + 86400,
            iss = "https://player-auth.services.api.unity.com",
            jti = Guid.NewGuid().ToString(),
            project_id = ProjectId,
            sign_in_provider = "steampowered.com",
            sub = userId,
            token_type = "authentication",
            version = "1"
        });
        byte[] signature = HMACSHA256.HashData(_signingKey, Encoding.ASCII.GetBytes($"{head}.{claims}"));
        return $"{head}.{claims}.{Base64Url(signature)}";
    }

    private static string Encode(object value) => Base64Url(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class PlayerNamesModule : IServiceModule
{
    public string Host => "social.services.api.unity.com";

    public async Task<IResult?> Handle(ServiceCall call)
    {
        const string prefix = "/v1/names/";
        if (!call.Path.StartsWith(prefix)) return null;
        string name = call.Method == "POST" && (await call.Body())["name"] is JsonValue v && v.TryGetValue(out string? s) ? s : "Player";
        return Results.Json(new { id = call.Path[prefix.Length..], name = name + "#0001", autoGenerated = false });
    }
}

/// <summary>Serves remote-config.json, which decides the active event, map rotation and so on.</summary>
public sealed class RemoteConfigModule : IServiceModule
{
    public string Host => "config.services.api.unity.com";

    public async Task<IResult?> Handle(ServiceCall call)
    {
        if (call.Path != "/settings") return null;
        return Results.Text(await File.ReadAllTextAsync(File.Exists(Editable) ? Editable : Default), "application/json");
    }

    /// <summary>Puts an editable copy of the default settings in the data folder on first start.</summary>
    public static void CreateFile()
    {
        if (!File.Exists(Editable)) File.Copy(Default, Editable);
    }

    private static readonly string Default = Path.Combine(AppContext.BaseDirectory, "remote-config.json");
    private static readonly string Editable = Environment.GetEnvironmentVariable("REMOTE_CONFIG") ?? Default;
}

/// <summary>
/// Kinetic's Cloud Code functions. A file in the data folder's cloud-code/ answers first (see <see cref="CloudCodeFiles"/>),
/// then the built-in answers below. Those are neutral on purpose: no rewards or save changes are handed out.
/// Badges earned here are kept by <see cref="BadgeStore"/>; nothing is ever granted on an official account.
/// </summary>
public sealed class CloudCodeModule(BadgeStore badges, CloudCodeFiles files) : IServiceModule
{
    private static readonly object EventScore = new
    {
        taskProgressUpdates = Array.Empty<object>(), claimedRewardsUpdates = Array.Empty<uint>(), responseRewards = Array.Empty<object>(),
        communityScore = 0, hasEasterScore = false, playerEasterScore = 0, hasHalloweenScore = false, playerHalloweenScore = 0,
        hasHolidayScore = false, playerHolidayScore = 0
    };

    private static readonly Dictionary<string, object> Outputs = new()
    {
        ["PlayerModule/PlayerAuthenticate"] = new { banStatus = false, banReason = 0, banExpireUnixTimestamp = 0 },
        ["PlayerModule/GetPlayerCosmetics"] = new { items = Array.Empty<string>() },
        ["PlayerModule/GetPlayerPlatforms"] = new { platformIDS = Array.Empty<string>() },
        ["PlayerModule/GetMessages"] = new { messages = Array.Empty<object>() },
        ["PlayerModule/GetSaveCommands"] = new { commands = Array.Empty<object>() },
        ["PlayerModule/AcknowledgeMessage"] = true,
        ["PlayerModule/AcknowledgeSaveCommands"] = true,
        ["PlayerModule/CheckForceBackup"] = false,
        ["PlayerModule/IsReservedName"] = false,
        ["LegacyProgressionModule/GetLegacyBadge"] = new { accent = 0, background = 0, color = 0, level = 0 },
        ["LegacyProgressionModule/SetLegacyBadge"] = false,
        ["LegacyProgressionModule/SetLegacyLevel"] = new { savedLevel = false, hasHacked = false },
        ["ModerationModule/ReportPlayer"] = false,
        ["ModerationModule/SelfPlayerReport"] = false,
        // The layout of the official Holiday 2026 event, in case cloud-code/SeasonalEventModule/GetEventProgress.json is missing.
        ["SeasonalEventModule/GetEventProgress"] = new
        {
            progress = new
            {
                claimedRewards = Array.Empty<uint>(), communityScore = 0, endDate = "2027-01-05T23:59:59Z",
                playerEasterScore = 0, playerHalloweenScore = 0, playerHolidayScore = 0,
                tasks = new object[]
                {
                    EventTask(100, 2, 0, 70000000, new() { ["LeafletSlot"] = "0", ["Percentage"] = "1" }),
                    EventTask(101, 2, 0, 140000000, new() { ["LeafletSlot"] = "1", ["Percentage"] = "1", ["StartOffset"] = "70000000" }),
                    EventTask(200, 1, 0, 200, new() { ["LeafletSlot"] = "2", ["Percentage"] = "1" })
                },
                trophyMetadata = new Dictionary<string, string> { ["LeafletSlot"] = "3", ["Percentage"] = "1" },
                trophyStages = new uint[] { 100, 800, 1800, 3300 }
            }
        },
        ["SeasonalEventModule/AddSeasonalEventScore"] = EventScore,
        ["SeasonalEventModule/AddEventScores"] = EventScore,
        ["SeasonalEventModule/GetLoginRewards"] = new { rewards = Array.Empty<object>() },
        ["SeasonalEventModule/ClaimEventReward"] = false,
        ["TwitchDropsModule/CheckTwitchConnection"] = new { status = 1, clientId = "", twitchUsername = "" },
        ["TwitchDropsModule/GetEntitlements"] = new { status = 1, rewards = Array.Empty<object>() }
    };

    private static object EventTask(uint id, int kind, long progress, long threshold, Dictionary<string, string> metadata) =>
        new { id, kind, metadata, progress, subTasks = Array.Empty<object>(), threshold };

    public string Host => "cloud-code.services.api.unity.com";

    public async Task<IResult?> Handle(ServiceCall call)
    {
        // /v1/projects/{id}/modules/{module}/{function}
        string[] parts = call.Path.Split('/');
        if (parts.Length != 7 || parts[4] != "modules") return null;
        string function = $"{parts[5]}/{parts[6]}";
        object? output = function switch
        {
            // These keep state per player, so they can't come from a file.
            "PlayerModule/GetPlayerBadges" => await badges.Get(call),
            "PlayerModule/SetChallengeTrophy" => await badges.Add(call),
            _ => files.Get(parts[5], parts[6]) ?? Outputs.GetValueOrDefault(function)
        };
        return output == null ? null : Results.Json(new { output });
    }
}

public sealed class LeaderboardsModule : IServiceModule
{
    public string Host => "leaderboards.services.api.unity.com";

    public Task<IResult?> Handle(ServiceCall call) => Task.FromResult<IResult?>(
        call.Method == "GET" && call.Path.EndsWith("/scores")
            ? Results.Json(new { limit = 10, offset = 0, total = 0, results = Array.Empty<object>() })
            : null);
}
