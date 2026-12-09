using System;
using System.Collections.Generic;
using System.Globalization;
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

    public static Dictionary<string, object?> ToChannel(BaseItem folder, PodcastState state, List<Dictionary<string, object?>>? episodes)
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
        if (!state.Ok) d["errorMessage"] = state.Error ?? "";
        if (episodes != null) d["episode"] = episodes;
        return d;
    }

    public static Dictionary<string, object?> ToEpisode(Audio item, Guid channelId, string? channelTitle, PodcastState state)
    {
        var d = ItemMapper.ToSong(item, albumId: channelId.ToString("N"), albumName: channelTitle, artistId: "");
        d["id"] = EpisodeId(item.Id);
        d["streamId"] = item.Id.ToString("N");
        d["channelId"] = ChannelId(channelId);
        d["parent"] = ChannelId(channelId);
        d["type"] = "podcast";
        d["description"] = item.Overview ?? "";
        d["status"] = "completed";
        d["publishDate"] = FormatDate(PublishDate(item, state));
        d["created"] = d["publishDate"];
        // albumId would be a dead getAlbum link (a plain Folder in Books libraries); path leaks the
        // server filesystem layout. Both are optional on Child.
        d.Remove("albumId");
        d.Remove("path");
        // Episodes carry their own art (sidecar .jpg / embedded cover); fall back to the show's
        d["coverArt"] = item.HasImage(ImageType.Primary) ? item.Id.ToString("N") : ChannelId(channelId);
        return d;
    }

    /// <summary>
    /// The provider's recorded pubDate. Jellyfin's PremiereDate is not usable: it is derived from
    /// the Year tag (always Jan 1). Falls back to when Jellyfin first saw the file.
    /// </summary>
    public static DateTime PublishDate(Audio item, PodcastState state)
    {
        var pub = state.FindEpisode(item.Path)?.PubDateUtc;
        if (pub.HasValue) return pub.Value;
        return item.DateCreated == default ? DateTime.UnixEpoch : item.DateCreated;
    }

    public static string FormatDate(DateTime dt) =>
        DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind)
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
