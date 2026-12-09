using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Subsonic.Mappers;
using Jellyfin.Plugin.Subsonic.Response;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Subsonic.Controllers;

/// <summary>
/// Podcast endpoints (issues/33.md phase 1). Read-only translation of a Jellyfin library that a
/// podcast provider plugin (JellyPodcast) fills with one folder per show; subfin fetches no feeds.
/// Jellyfin 12.x builds only — on 10.11 podcasts are always disabled.
/// </summary>
public partial class SubsonicController
{
    /// <summary>Scheduled-task key of JellyPodcast's feed refresh.</summary>
    internal const string PodcastRefreshTaskKey = "RefreshPodcastLibrary";

    /// <summary>AncestorIds value that matches nothing (an empty AncestorIds array means "no filter").</summary>
    internal const string NoMatchFolderId = "00000000000000000000000000000000";

    private sealed record PodcastLibrary(Guid Id, string? CollectionType, string[] Locations);

    /// <summary>True when a podcast library is configured on a build that supports podcasts.</summary>
    internal static bool PodcastsConfigured => ConfiguredPodcastLibraryId() != null;

    internal static Guid? ConfiguredPodcastLibraryId()
    {
#if JELLYFIN_12
        var raw = SubsonicPlugin.Instance?.Configuration?.PodcastLibraryId;
        return !string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out var g) && g != Guid.Empty ? g : null;
#else
        return null;
#endif
    }

    /// <summary>The configured podcast library, or null when disabled / missing / not visible to this user.</summary>
    private PodcastLibrary? ResolvePodcastLibrary(User user)
    {
        var id = ConfiguredPodcastLibraryId();
        if (id == null) return null;
        var vf = _library.GetVirtualFolders()
            .FirstOrDefault(f => Guid.TryParse(f.ItemId, out var g) && g == id.Value);
        if (vf == null) return null;
        // Library permissions: null when the user has no access to the library
        if (_library.GetItemById<BaseItem>(id.Value, user) == null) return null;
        return new PodcastLibrary(id.Value, vf.CollectionType?.ToString(), vf.Locations ?? []);
    }

    /// <summary>
    /// The podcast library's id when it is a Music library (so its episodes would otherwise show up
    /// as albums / songs in music browsing); null otherwise.
    /// </summary>
    private static Guid? MusicPodcastLibraryId(IReadOnlyList<VirtualFolderInfo> folders)
    {
        var id = ConfiguredPodcastLibraryId();
        if (id == null) return null;
        var vf = folders.FirstOrDefault(f => Guid.TryParse(f.ItemId, out var g) && g == id.Value);
        return vf?.CollectionType == CollectionTypeOptions.music ? id : null;
    }

    /// <summary>True when <paramref name="folderId"/> is the configured podcast library (any type).</summary>
    internal static bool IsPodcastLibrary(string? folderId) =>
        ConfiguredPodcastLibraryId() is Guid pid && Guid.TryParse(folderId, out var g) && g == pid;

    /// <summary>
    /// Final library scope for a music query (shared by /rest and the /subfin web UI).
    /// <para>Jellyfin enforces a user's library permissions only when a query has no explicit
    /// AncestorIds, so any explicit list must be limited to libraries the user can see.</para>
    /// <list type="bullet">
    /// <item><c>requested == null</c> (no restriction): stays null — Jellyfin scopes to the user's
    /// libraries — unless a Music-type podcast library must be excluded, in which case it becomes the
    /// user's visible libraries minus the podcast one.</item>
    /// <item>An explicit list is intersected with the visible libraries (minus the podcast library).
    /// If nothing is left: a client-requested folder yields a match-nothing id (an empty AncestorIds
    /// would mean "no restriction"); a saved selection falls back to the default scope.</item>
    /// </list>
    /// </summary>
    internal static List<string>? ScopeFolderIds(ILibraryManager library, User user, List<string>? requested, bool clientRequested)
    {
        var folders = library.GetVirtualFolders();
        var podcastId = MusicPodcastLibraryId(folders);
        if (requested == null && podcastId == null) return null;

        var visible = folders
            .Where(f => Guid.TryParse(f.ItemId, out var g) && g != podcastId && library.GetItemById<BaseItem>(g, user) != null)
            .Select(f => f.ItemId)
            .ToList();
        List<string> DefaultScope() => visible.Count == 0 ? [NoMatchFolderId] : visible;

        if (requested == null) return DefaultScope();

        var visibleGuids = visible.Select(Guid.Parse).ToHashSet();
        var allowed = requested.Where(f => Guid.TryParse(f, out var g) && visibleGuids.Contains(g)).ToList();
        if (allowed.Count > 0) return allowed;
        if (clientRequested) return [NoMatchFolderId];
        return podcastId == null ? null : DefaultScope();
    }

    // ── Episode enumeration ──────────────────────────────────────────────────

    private sealed record PodcastChannelData(BaseItem Folder, PodcastState State, List<Audio> Episodes);

    /// <summary>
    /// All episodes in the podcast library visible to the user, grouped by show folder. Libraries
    /// are small (provider caps episodes per show), so one query + in-memory grouping is fine.
    /// </summary>
    private List<PodcastChannelData> LoadPodcastChannels(User user, PodcastLibrary lib)
    {
        var items = _library.GetItemList(new InternalItemsQuery(user)
        {
            // AudioBook (Books library) derives from Audio; Music libraries produce Audio
            IncludeItemTypes = [BaseItemKind.Audio, BaseItemKind.AudioBook],
            AncestorIds = [lib.Id],
            Recursive = true,
        }).OfType<Audio>();

        var channels = new List<PodcastChannelData>();
        foreach (var group in items.Where(i => i.ParentId != Guid.Empty).GroupBy(i => i.ParentId))
        {
            var folder = _library.GetItemById<BaseItem>(group.Key, user);
            if (!IsShowFolder(folder, lib)) continue;
            var state = PodcastStateCache.LoadForFolder(folder.Path, _logger);
            var episodes = group
                .OrderByDescending(e => PodcastMapper.PublishDate(e, state))
                .ThenByDescending(e => e.DateModified)   // file-name dates are per day: stable tie order
                .ThenBy(e => e.Path, StringComparer.Ordinal)
                .ToList();
            channels.Add(new PodcastChannelData(folder, state, episodes));
        }
        return channels.OrderBy(c => c.Folder.SortName ?? c.Folder.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The show (channel) an episode belongs to — its direct parent folder, when that is a show
    /// folder inside the podcast library — without enumerating the whole library.
    /// </summary>
    private PodcastChannelData? TryGetPodcastChannel(User user, PodcastLibrary lib, Audio episode)
    {
        if (episode.ParentId == Guid.Empty) return null;
        var folder = _library.GetItemById<BaseItem>(episode.ParentId, user);
        if (!IsShowFolder(folder, lib) || !IsUnderLibrary(folder.Path, lib.Locations)) return null;
        return new PodcastChannelData(folder, PodcastStateCache.LoadForFolder(folder.Path, _logger), [episode]);
    }

    // Loose files directly in a library root (its path Folder) are not part of any show
    private static bool IsShowFolder([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] BaseItem? folder, PodcastLibrary lib) =>
        folder != null && folder.Id != lib.Id && folder is not CollectionFolder && folder is not UserRootFolder
        && !IsLibraryRoot(folder.Path, lib.Locations);

    private static bool IsUnderLibrary(string? path, string[] locations) =>
        !string.IsNullOrEmpty(path) && locations.Any(l =>
            path.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(l) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal));

    private static bool IsLibraryRoot(string? path, string[] locations) =>
        !string.IsNullOrEmpty(path) && locations.Any(l =>
            string.Equals(System.IO.Path.TrimEndingDirectorySeparator(l), System.IO.Path.TrimEndingDirectorySeparator(path), StringComparison.Ordinal));

    private Dictionary<string, object?> EpisodeDict(User user, PodcastChannelData c, Audio e) =>
        PodcastMapper.ToEpisode(e, c.Folder.Id, c.Folder.Name, c.State,
            e.SupportsPositionTicksResume ? _userData.GetUserData(user, e)?.PlaybackPositionTicks ?? 0 : 0);

    private string? ChannelImageUrl(BaseItem folder) =>
        folder.HasImage(ImageType.Primary) ? $"{Urls.PublicBase(Request)}/Items/{folder.Id:N}/Images/Primary" : null;

    // ── getPodcasts ──────────────────────────────────────────────────────────

    private IActionResult GetPodcasts(User user, QueryParams p, string format)
    {
        var lib = ResolvePodcastLibrary(user);
        if (lib == null) return PodcastsDisabled(format);

        var includeEpisodes = !string.Equals(p.Get("includeEpisodes"), "false", StringComparison.OrdinalIgnoreCase);
        var channels = LoadPodcastChannels(user, lib);

        var id = p.Get("id");
        if (id != null)
        {
            if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var cid))
                return ErrorResponse(format, ErrorCode.NotFound, "Podcast channel not found.");
            channels = channels.Where(c => c.Folder.Id == cid).ToList();
            if (channels.Count == 0) return ErrorResponse(format, ErrorCode.NotFound, "Podcast channel not found.");
        }

        var dicts = channels.Select(c => PodcastMapper.ToChannel(c.Folder, c.State,
            includeEpisodes ? c.Episodes.Select(e => EpisodeDict(user, c, e)).ToList() : null,
            ChannelImageUrl(c.Folder))).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["podcasts"] = new Dictionary<string, object> { ["channel"] = dicts } });
        return Respond(format, json, XmlBuilder.Podcasts(dicts));
    }

    // ── getNewestPodcasts ────────────────────────────────────────────────────

    private IActionResult GetNewestPodcasts(User user, QueryParams p, string format)
    {
        var lib = ResolvePodcastLibrary(user);
        if (lib == null) return PodcastsDisabled(format);

        var count = Math.Clamp(p.GetInt("count", 20), 0, 500);
        var episodes = LoadPodcastChannels(user, lib)
            .SelectMany(c => c.Episodes.Select(e => (Channel: c, Episode: e, Date: PodcastMapper.PublishDate(e, c.State))))
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => x.Episode.DateModified)
            .ThenBy(x => x.Episode.Path, StringComparer.Ordinal)
            .Take(count)
            .Select(x => EpisodeDict(user, x.Channel, x.Episode))
            .ToList();

        var json = SubsonicEnvelope.Ok(new() { ["newestPodcasts"] = new Dictionary<string, object> { ["episode"] = episodes } });
        return Respond(format, json, XmlBuilder.NewestPodcasts(episodes));
    }

    // ── getPodcastEpisode (OpenSubsonic) ─────────────────────────────────────

    private IActionResult GetPodcastEpisode(User user, QueryParams p, string format)
    {
        var lib = ResolvePodcastLibrary(user);
        if (lib == null) return PodcastsDisabled(format);
        if (!TryParseItemId(p.Get("id"), format, out var guid, out var error)) return error!;

        var item = _library.GetItemById<Audio>(guid, user);
        var c = item == null ? null : TryGetPodcastChannel(user, lib, item);
        if (c == null) return ErrorResponse(format, ErrorCode.NotFound, "Podcast episode not found.");
        var d = EpisodeDict(user, c, item!);
        var json = SubsonicEnvelope.Ok(new() { ["podcastEpisode"] = d });
        return Respond(format, json, XmlBuilder.PodcastEpisode(d));
    }

    // ── refreshPodcasts (admin) ──────────────────────────────────────────────

    private IActionResult RefreshPodcasts(User user, string format)
    {
        if (!user.HasPermission(PermissionKind.IsAdministrator))
            return ErrorResponse(format, ErrorCode.NotAuthorized, "Only administrators can refresh podcasts.");
        var lib = ResolvePodcastLibrary(user);
        if (lib == null) return PodcastsDisabled(format);

        var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == PodcastRefreshTaskKey);
        if (worker != null)
        {
            // JellyPodcast fetches the feeds and downloads new episodes itself.
            // QueueScheduledTask starts it when idle (checked under TaskManager's lock) or queues a run
            _logger.LogInformation("[Subfin] refreshPodcasts: queueing {Task} for {User} (state {State})", PodcastRefreshTaskKey, user.Username, worker.State);
            _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
        }
        else if (TryClaimPodcastScan())
        {
            // Episodes are downloaded by something outside Jellyfin: rescan just the podcast
            // library so new files show up (what the per-library "Scan" in Jellyfin's UI does)
            _logger.LogInformation("[Subfin] refreshPodcasts: no {Task} task — queueing a scan of the podcast library for {User}", PodcastRefreshTaskKey, user.Username);
            _providerManager.QueueRefresh(lib.Id, new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.Default,
                ImageRefreshMode = MetadataRefreshMode.Default,
            }, RefreshPriority.High);
        }
        else
            _logger.LogInformation("[Subfin] refreshPodcasts: podcast library scan already queued in the last {Seconds} s — skipped", PodcastScanDebounce.TotalSeconds);
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // QueueRefresh does not de-duplicate: without this, a client refreshing on every pull-to-refresh
    // would stack full library validations
    private static readonly TimeSpan PodcastScanDebounce = TimeSpan.FromSeconds(30);
    private static long _lastPodcastScanTicks;

    private static bool TryClaimPodcastScan()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = System.Threading.Interlocked.Read(ref _lastPodcastScanTicks);
        return now - last >= PodcastScanDebounce.Ticks
            && System.Threading.Interlocked.CompareExchange(ref _lastPodcastScanTicks, now, last) == last;
    }

    private IActionResult PodcastsDisabled(string format) =>
        ErrorResponse(format, ErrorCode.Generic, "Podcasts are not enabled on this server.");
}
