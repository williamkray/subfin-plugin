using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Subsonic.Configuration;

/// <summary>Plugin configuration (stored in Jellyfin config directory).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// AES-256-GCM key salt (base64). Auto-generated on first run if empty.
    /// Never expose this in the UI or logs.
    /// </summary>
    public string Salt { get; set; } = string.Empty;

    /// <summary>Last.fm API key for getArtistInfo/getAlbumInfo. Optional — leave empty to disable.</summary>
    public string LastFmApiKey { get; set; } = string.Empty;

    /// <summary>Log all incoming /rest/* requests at Debug level.</summary>
    public bool LogRestRequests { get; set; } = false;

    /// <summary>Enable the sharing feature (createShare, getShares, share pages). Disable to prevent users from creating or accessing shares.</summary>
    public bool SharingEnabled { get; set; } = true;

    /// <summary>
    /// CORS origins allowed for /rest/* and /subfin/* (comma-separated).
    /// Leave empty to allow all origins (default for local dev).
    /// </summary>
    public string CorsOrigins { get; set; } = string.Empty;

    /// <summary>
    /// Jellyfin library (virtual folder ItemId) holding podcast shows, one folder per show, as
    /// produced by a podcast provider plugin (e.g. JellyPodcast). Empty = podcasts disabled.
    /// Jellyfin 12.x builds only. A Books library is recommended (Jellyfin keeps resume positions for
    /// AudioBook items; for Music-library Audio it discards them and marks partial plays as played).
    /// A Music-type podcast library is hidden from music browsing.
    /// </summary>
    public string PodcastLibraryId { get; set; } = string.Empty;
}
