using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Subsonic.Mappers;

/// <summary>
/// Maps podcast-library items to Subsonic podcastChannel / podcastEpisode shapes.
/// A channel is a show folder (a plain Folder in a Books library, the MusicAlbum Jellyfin builds
/// for it in a Music library); its episodes are the Audio / AudioBook items directly inside it.
/// </summary>
public static class PodcastMapper
{
    public const string ChannelPrefix = "pc-";
    public const string EpisodePrefix = "pe-";

    public static string ChannelId(Guid folderId) => $"{ChannelPrefix}{folderId:N}";
    public static string EpisodeId(Guid itemId) => $"{EpisodePrefix}{itemId:N}";

    /// <param name="imageUrl">Absolute URL of the show image. Some clients (Airsonic-Refix) only
    /// display <c>originalImageUrl</c> and ignore <c>coverArt</c>.</param>
    public static Dictionary<string, object?> ToChannel(BaseItem folder, PodcastState state, List<Dictionary<string, object?>>? episodes, string? imageUrl = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["id"] = ChannelId(folder.Id),
            ["url"] = state.FeedUrl ?? "",
            ["title"] = folder.Name ?? "",
            // Not in the provider's state file yet (issues/33.md phase 2)
            ["description"] = "",
            ["coverArt"] = ChannelId(folder.Id),
            ["status"] = state.Ok ? "completed" : "error",
        };
        if (!string.IsNullOrEmpty(imageUrl)) d["originalImageUrl"] = imageUrl;
        if (!state.Ok) d["errorMessage"] = state.Error ?? "";
        if (episodes != null) d["episode"] = episodes;
        return d;
    }

    /// <param name="positionTicks">The user's Jellyfin resume position, exposed as <c>bookmarkPosition</c> (ms).</param>
    public static Dictionary<string, object?> ToEpisode(Audio item, Guid channelId, string? channelTitle, PodcastState state, long positionTicks = 0)
    {
        var d = ItemMapper.ToSong(item, albumId: channelId.ToString("N"), albumName: channelTitle, artistId: "");
        d["id"] = EpisodeId(item.Id);
        d["streamId"] = item.Id.ToString("N");
        d["channelId"] = ChannelId(channelId);
        d["parent"] = ChannelId(channelId);
        d["type"] = "podcast";
        d["description"] = HtmlToText(item.Overview);
        d["status"] = "completed";
        d["publishDate"] = FormatDate(PublishDate(item, state));
        d["created"] = d["publishDate"];
        // albumId would be a dead getAlbum link (a plain Folder in Books libraries); path leaks the
        // server filesystem layout. Both are optional on Child.
        d.Remove("albumId");
        d.Remove("path");
        // Episodes carry their own art (sidecar .jpg / embedded cover); fall back to the show's
        d["coverArt"] = item.HasImage(ImageType.Primary) ? item.Id.ToString("N") : ChannelId(channelId);
        if (positionTicks > 0) d["bookmarkPosition"] = positionTicks / 10_000L;
        return d;
    }

    private const int MaxNotesLength = 64 * 1024;
    private static readonly Regex _blockTags = new(@"<\s*(br|/p|/div|/li|/h[1-6]|/tr|/blockquote)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _listItem = new(@"<\s*li\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // NonBacktracking (no backreference): linear time on hostile, unclosed <script> runs
    private static readonly Regex _dropBlocks = new(@"<\s*(?:script|style)\b[^>]*>.*?<\s*/\s*(?:script|style)\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);
    private static readonly Regex _anyTag = new(@"<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex _hspace = new(@"[ \t\f\v\u00A0]+", RegexOptions.Compiled);
    private static readonly Regex _bulletGap = new(@"\n{2,}• ", RegexOptions.Compiled);
    private static readonly Regex _blankLines = new(@"\n{3,}", RegexOptions.Compiled);

    /// <summary>
    /// Feed show notes are HTML (from the Comment tag). Subsonic descriptions are plain text, and
    /// clients render them literally, so convert: block ends → newlines, list items → "• ", other
    /// tags dropped, entities decoded, whitespace collapsed.
    /// </summary>
    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        if (!html.Contains('<') && !html.Contains('&')) return html.Trim();
        if (html.Length > MaxNotesLength) html = html[..MaxNotesLength];
        var s = _dropBlocks.Replace(html, "");
        s = _blockTags.Replace(s, "\n");
        s = _listItem.Replace(s, "\n• ");
        s = _anyTag.Replace(s, "");
        s = WebUtility.HtmlDecode(s).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = s.Split('\n');
        for (var i = 0; i < lines.Length; i++) lines[i] = _hspace.Replace(lines[i], " ").Trim();
        s = string.Join('\n', lines);
        s = _bulletGap.Replace(s, "\n• ");   // consecutive list items: no blank line between
        return _blankLines.Replace(s, "\n\n").Trim();
    }

    /// <summary>
    /// When the episode was published, best source first: the provider's recorded pubDate; a date
    /// in the file name (<c>2026-11-02 - Title.mp3</c>, the usual naming option of podcast
    /// downloaders); the file's modified time (downloaders often set it to the pubDate); when
    /// Jellyfin first saw the file. Jellyfin's PremiereDate is not usable: it is derived from the
    /// Year tag (always Jan 1).
    /// </summary>
    public static DateTime PublishDate(Audio item, PodcastState state)
    {
        var pub = state.FindEpisode(item.Path)?.PubDateUtc;
        if (pub.HasValue) return pub.Value;
        if (DateFromFileName(item.Path) is { } named) return named;
        if (item.DateModified > DateTime.UnixEpoch) return item.DateModified;
        return item.DateCreated == default ? DateTime.UnixEpoch : item.DateCreated;
    }

    // yyyy-mm-dd / yyyy_mm_dd / yyyy.mm.dd / yyyymmdd, same separator both times, not inside a longer number
    private static readonly Regex _fileDate = new(
        @"(?<!\d)(?<y>(?:19|20)\d{2})(?<s>[-_.]?)(?<m>0[1-9]|1[0-2])\k<s>(?<d>0[1-9]|[12]\d|3[01])(?!\d)",
        RegexOptions.Compiled);

    /// <summary>
    /// The first valid calendar date in the file name, or null. Noon UTC, so clients showing it in
    /// local time keep the same calendar day anywhere within ±12 h of UTC.
    /// </summary>
    public static DateTime? DateFromFileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        foreach (Match m in _fileDate.Matches(name))
        {
            int y = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture),
                mo = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture),
                d = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            if (d <= DateTime.DaysInMonth(y, mo)) return new DateTime(y, mo, d, 12, 0, 0, DateTimeKind.Utc);
        }
        return null;
    }

    public static string FormatDate(DateTime dt) =>
        DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind)
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
