using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhasmoServer.Services;

/// <summary>
/// Cloud Code answers kept as files in the data folder: cloud-code/{Module}/{Function}.json holds the "output" the game
/// gets for that call, so a response captured from the official service can be dropped in without a code change.
/// Files are read again whenever they change. Defaults ship in Defaults/ and are copied over on first start;
/// a file that is already there is never overwritten, so edits survive updates.
/// </summary>
public sealed class CloudCodeFiles
{
    private readonly string _dir;
    private readonly ILogger<CloudCodeFiles> _log;
    private readonly Dictionary<string, (DateTime Stamp, JsonNode? Output)> _cache = [];

    public CloudCodeFiles(ServerConfig config, ILogger<CloudCodeFiles> log)
    {
        _log = log;
        _dir = Path.Combine(config.DataDir, "cloud-code");
        CopyDefaults(Path.Combine(AppContext.BaseDirectory, "Defaults"), config.DataDir);
    }

    /// <summary>The output stored for Module/Function, or null when there is no (readable) file for it.</summary>
    public JsonNode? Get(string module, string function)
    {
        if (!Valid(module) || !Valid(function)) return null;
        string file = Path.Combine(_dir, module, function + ".json");
        DateTime stamp;
        try
        {
            stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        lock (_cache)
        {
            if (_cache.TryGetValue(file, out var cached) && cached.Stamp == stamp) return cached.Output?.DeepClone();
            JsonNode? output = null;
            if (stamp != DateTime.MinValue)
            {
                try
                {
                    output = JsonNode.Parse(File.ReadAllText(file));
                    _log.LogInformation("Answering {Module}/{Function} from {File}", module, function, file);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    // Remembered until the file changes, so this is logged once and the built-in answer is used.
                    _log.LogWarning("Ignoring {File}: {Error}", file, ex.Message);
                }
            }
            _cache[file] = (stamp, output);
            return output?.DeepClone();
        }
    }

    private static bool Valid(string name) => name.Length is > 0 and <= 64 && name.All(char.IsAsciiLetterOrDigit);

    private void CopyDefaults(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (string source in Directory.EnumerateFiles(from, "*.json", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, source));
            if (File.Exists(target)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
                _log.LogInformation("Created {File}", target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Could not create {File}: {Error}", target, ex.Message);
            }
        }
    }
}
