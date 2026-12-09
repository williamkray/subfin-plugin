using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Subsonic.Mappers;

/// <summary>One downloaded episode as recorded in the provider's state file.</summary>
public sealed record PodcastEpisodeState(string Guid, string FileName, DateTime? PubDateUtc);

/// <summary>
/// Read-only view of a show folder's <c>.podcast_state.json</c>, written by the podcast provider
/// plugin (StevanFreeborn/JellyPodcast v2.x). Subfin never writes it. The file is optional: shows
/// downloaded by any other tool have none and are served from the library alone.
/// </summary>
public sealed class PodcastState
{
    public const string FileName = ".podcast_state.json";

    /// <summary>False when the file exists but is unreadable — the channel is reported as <c>error</c>.</summary>
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? FeedId { get; init; }
    public string? FeedUrl { get; init; }

    /// <summary>Episodes keyed by file name (case-insensitive, as the provider matches them).</summary>
    public IReadOnlyDictionary<string, PodcastEpisodeState> EpisodesByFileName { get; init; } =
        new Dictionary<string, PodcastEpisodeState>(StringComparer.OrdinalIgnoreCase);

    /// <summary>No state file: a show managed outside JellyPodcast. Not an error.</summary>
    public static PodcastState Missing { get; } = new() { Ok = true };

    public PodcastEpisodeState? FindEpisode(string? audioPath)
    {
        if (string.IsNullOrEmpty(audioPath)) return null;
        return EpisodesByFileName.TryGetValue(Path.GetFileName(audioPath), out var e) ? e : null;
    }

    /// <summary>
    /// Parses state-file JSON. Tolerates unknown fields, missing sections and wrongly-typed values
    /// (skipped, not fatal); only syntactically invalid JSON or a non-object root yields an error state.
    /// </summary>
    public static PodcastState Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            return new PodcastState { Ok = false, Error = $"Podcast state file is not valid JSON: {ex.Message}" };
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PodcastState { Ok = false, Error = "Podcast state file is not a JSON object." };

            var episodes = new Dictionary<string, PodcastEpisodeState>(StringComparer.OrdinalIgnoreCase);
            if (TryGetProperty(root, "Episodes", out var eps) && eps.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in eps.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var fileName = GetString(prop.Value, "FileName");
                    if (string.IsNullOrWhiteSpace(fileName)) continue;
                    var guid = GetString(prop.Value, "Guid");
                    episodes[fileName] = new PodcastEpisodeState(
                        string.IsNullOrEmpty(guid) ? prop.Name : guid,
                        fileName,
                        GetDate(prop.Value, "PubDate"));
                }
            }

            return new PodcastState
            {
                Ok = true,
                FeedId = GetString(root, "FeedId"),
                FeedUrl = GetString(root, "FeedUrl"),
                EpisodesByFileName = episodes,
            };
        }
    }

    // Provider serializes with default System.Text.Json options (PascalCase); accept any casing.
    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name) =>
        TryGetProperty(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTime? GetDate(JsonElement obj, string name)
    {
        var s = GetString(obj, name);
        if (string.IsNullOrEmpty(s)) return null;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) return null;
        // default(DateTime) is what the provider writes when the feed had no pubDate
        if (dto.Year <= 1) return null;
        return dto.UtcDateTime;
    }
}

/// <summary>
/// Caches parsed state files keyed by path, invalidated when the file's mtime or size changes.
/// Never throws: I/O failures produce an error state.
/// </summary>
public static class PodcastStateCache
{
    private static readonly ConcurrentDictionary<string, (DateTime Mtime, long Length, PodcastState State)> _cache = new();

    public static PodcastState LoadForFolder(string? folderPath, ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(folderPath)) return PodcastState.Missing;
        var path = Path.Combine(folderPath, PodcastState.FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _cache.TryRemove(path, out _);
                return PodcastState.Missing;
            }
            var mtime = info.LastWriteTimeUtc;
            var length = info.Length;
            if (_cache.TryGetValue(path, out var hit) && hit.Mtime == mtime && hit.Length == length)
                return hit.State;

            var state = PodcastState.Parse(File.ReadAllText(path));
            if (!state.Ok) logger?.LogWarning("[Subfin] {Path}: {Error}", path, state.Error);
            _cache[path] = (mtime, length, state);
            return state;
        }
        catch (Exception ex)   // one bad show folder must never fail the whole listing
        {
            logger?.LogWarning(ex, "[Subfin] Could not read {Path}", path);
            return new PodcastState { Ok = false, Error = $"Podcast state file could not be read: {ex.Message}" };
        }
    }

    internal static void Clear() => _cache.Clear();
}
