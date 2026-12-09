using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Subsonic.Auth;
using Jellyfin.Plugin.Subsonic.Mappers;
using Jellyfin.Plugin.Subsonic.Response;
using Jellyfin.Plugin.Subsonic.Store;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Lyrics;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Security;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Subsonic.Controllers;

/// <summary>
/// Handles all /rest/* Subsonic API endpoints.
/// Returns XML by default; JSON when f=json is in the query.
/// </summary>
[ApiController]
[Route("rest")]
public partial class SubsonicController : ControllerBase
{
    private readonly SubsonicAuth _auth;
    private readonly ILibraryManager _library;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userData;
    private readonly ISessionManager _sessions;
    private readonly IPlaylistManager _playlists;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMusicManager _musicManager;
    private readonly IAuthenticationManager _authManager;
    private readonly ILyricManager _lyricManager;
    private readonly IServerApplicationHost _appHost;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<SubsonicController> _logger;
    private static readonly ConcurrentDictionary<string, byte> _refreshInProgress = new();
    // Stream proxy client: never follow redirects (they would drop Authorization); fail fast on
    // unreachable candidates.
    private static readonly HttpClient _proxyClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    public SubsonicController(
        SubsonicAuth auth,
        ILibraryManager library,
        IUserManager userManager,
        IUserDataManager userData,
        ISessionManager sessions,
        IPlaylistManager playlists,
        IHttpClientFactory httpClientFactory,
        IMusicManager musicManager,
        IAuthenticationManager authManager,
        ILyricManager lyricManager,
        IServerApplicationHost appHost,
        ITaskManager taskManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ILogger<SubsonicController> logger)
    {
        _auth = auth;
        _library = library;
        _userManager = userManager;
        _userData = userData;
        _sessions = sessions;
        _playlists = playlists;
        _httpClientFactory = httpClientFactory;
        _musicManager = musicManager;
        _authManager = authManager;
        _lyricManager = lyricManager;
        _appHost = appHost;
        _taskManager = taskManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    // ── Entry point ──────────────────────────────────────────────────────────

    [HttpGet("{method}")]
    [HttpGet("{method}.view")]
    [HttpPost("{method}")]
    [HttpPost("{method}.view")]
    public async Task<IActionResult> Handle(string method)
    {
        var q = Request.Query;
        var format = q["f"].ToString().ToLowerInvariant() == "json" ? "json" : "xml";

        var config = SubsonicPlugin.Instance?.Configuration;
        if (config?.LogRestRequests == true)
            _logger.LogInformation("[Subfin] {Method} {Format}", method, format);

        var m = method.ToLowerInvariant().TrimEnd();

        // Unauthenticated endpoints
        if (m is "ping" or "getlicense" or "getopensubsonicextensions")
            return Respond(format, HandleUnauthenticated(m));

        // Auth
        var authObj = _auth.Resolve(q);
        if (authObj is SubsonicAuth.AuthError err)
            return Respond(format, SubsonicEnvelope.Error(err.Code, err.Message), XmlBuilder.ErrorEnvelope(err.Code, err.Message));

        var auth = (AuthResult)authObj;
        var jellyfinUser = _userManager.GetUserById(Guid.Parse(auth.JellyfinUserId));
        if (jellyfinUser == null)
            return Respond(format, SubsonicEnvelope.Error(ErrorCode.WrongCredentials, "User not found."), XmlBuilder.ErrorEnvelope(ErrorCode.WrongCredentials, "User not found."));

        // Disabling a user in Jellyfin must revoke their app passwords and share links too
        if (jellyfinUser.HasPermission(PermissionKind.IsDisabled))
            return Respond(format, SubsonicEnvelope.Error(ErrorCode.WrongCredentials, "User is disabled."), XmlBuilder.ErrorEnvelope(ErrorCode.WrongCredentials, "User is disabled."));

        // Share logins carry public credentials (embedded in the share URL): restrict them to
        // playback of the shared tracks. Stream/Download enforce the per-track allowlist.
        if (auth.ShareId != null && !SubsonicAuth.IsShareAllowedMethod(m))
            return ErrorResponse(format, ErrorCode.NotAuthorized, "Share credentials only allow streaming the shared songs.");

        try
        {
            return await HandleAuthenticated(m, auth, jellyfinUser, q, format);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Subfin] Error handling {Method}", method);
            return Respond(format, SubsonicEnvelope.Error(ErrorCode.Generic, "Internal server error."), XmlBuilder.ErrorEnvelope(ErrorCode.Generic, "Internal server error."));
        }
    }

    // ── Unauthenticated ──────────────────────────────────────────────────────

    private static (JsonObject Json, string Xml) HandleUnauthenticated(string method) => method switch
    {
        "ping" => (SubsonicEnvelope.Ok(), XmlBuilder.Ping()),
        "getlicense" => (SubsonicEnvelope.Ok(new() { ["license"] = new Dictionary<string, object> { ["valid"] = true, ["email"] = "", ["licenseExpires"] = "2099-01-01T00:00:00.000Z" } }), XmlBuilder.License()),
        "getopensubsonicextensions" => OpenSubsonicExtensions(),
        _ => (SubsonicEnvelope.Error(ErrorCode.NotFound, "Not found"), XmlBuilder.ErrorEnvelope(ErrorCode.NotFound, "Not found"))
    };

    private static (JsonObject Json, string Xml) OpenSubsonicExtensions()
    {
        var exts = XmlBuilder.BaseExtensions.ToList();
        if (PodcastsConfigured) exts.Add(("getPodcastEpisode", [1]));
        var json = SubsonicEnvelope.Ok(new()
        {
            ["openSubsonicExtensions"] = exts.Select(e => new Dictionary<string, object> { ["name"] = e.Name, ["versions"] = e.Versions }).ToList()
        });
        return (json, XmlBuilder.OpenSubsonicExtensions(exts));
    }

    // ── Authenticated dispatch ───────────────────────────────────────────────

    private async Task<IActionResult> HandleAuthenticated(string method, AuthResult auth, User user, Microsoft.AspNetCore.Http.IQueryCollection q, string format)
    {
        var p = new QueryParams(q);

        return method switch
        {
            "getmusicfolders" => GetMusicFolders(auth, user, format),
            "getartists" => GetArtists(auth, user, p, format),
            "getindexes" => GetIndexes(auth, user, p, format),
            "getartist" => GetArtist(auth, user, p, format),
            "getalbum" => GetAlbum(auth, user, p, format),
            "getsong" => GetSong(user, p, format),
            "getmusicdirectory" => GetMusicDirectory(auth, user, p, format),
            "search3" or "search2" => Search3(auth, user, p, format),
            "getalbumlist" => GetAlbumList(auth, user, p, format, false),
            "getalbumlist2" => GetAlbumList(auth, user, p, format, true),
            "getrandomsongs" => GetRandomSongs(auth, user, p, format),
            "getgenres" => GetGenres(auth, user, p, format),
            "getsongsbygenre" => GetSongsByGenre(auth, user, p, format),
            "getplaylists" => GetPlaylists(user, format),
            "getplaylist" => GetPlaylist(user, p, format),
            "createplaylist" => await CreatePlaylist(user, p, format),
            "updateplaylist" => await UpdatePlaylist(user, p, format),
            "deleteplaylist" => DeletePlaylist(user, p, format),
            "star" => Star(user, p, format, true),
            "unstar" => Star(user, p, format, false),
            "setrating" => SetRating(user, p, format),
            "scrobble" => await Scrobble(auth, user, p, format),
            "getuser" or "getusers" => GetUser(user, format),
            "getscanstatus" => GetScanStatus(format),
            "getnowplaying" => GetNowPlaying(user, format),
            "saveplayqueue" => await SavePlayQueue(auth, user, p, format),
            "createbookmark" => await CreateBookmark(auth, user, p, format),
            "deletebookmark" => await DeleteBookmark(auth, user, p, format),
            "getbookmarks" => GetBookmarks(user, format),
            "getplayqueue" => GetPlayQueue(auth, user, format),
            "getshares" or "createshare" or "updateshare" or "deleteshare"
                when SubsonicPlugin.Instance?.Configuration?.SharingEnabled == false
                => ErrorResponse(format, ErrorCode.Generic, "Sharing is disabled."),
            "getshares" => GetShares(auth, user, format),
            "createshare" => CreateShare(auth, user, p, format),
            "updateshare" => UpdateShare(auth, p, format),
            "deleteshare" => DeleteShare(auth, p, format),
            "getstarred" => GetStarred(user, format, false),
            "getstarred2" => GetStarred(user, format, true),
            "getartistinfo" or "getartistinfo2" => await GetArtistInfo(auth, user, p, format, method.EndsWith("2")),
            "getalbuminfo" or "getalbuminfo2" => await GetAlbumInfo(auth, user, p, format, method.EndsWith("2")),
            "getsimilarsongs" or "getsimilarsongs2" => GetSimilarSongs(user, p, format, method.EndsWith("2")),
            "gettopsongs" => GetTopSongs(user, p, format),
            "getlyrics" => await GetLyrics(user, p, format),
            "getlyricsbysongid" => await GetLyricsBySongId(user, p, format),
            "getpodcasts" => GetPodcasts(user, p, format),
            "getnewestpodcasts" => GetNewestPodcasts(user, p, format),
            "getpodcastepisode" => GetPodcastEpisode(user, p, format),
            "refreshpodcasts" => RefreshPodcasts(user, format),
            "stream" => await Stream(auth, user, p),
            "download" => Download(auth, user, p),
            "getcoverart" => GetCoverArt(p),
            "getavatar" => GetAvatar(user),
            _ => Respond(format, SubsonicEnvelope.Error(ErrorCode.NotFound, $"Unknown method: {method}"), XmlBuilder.ErrorEnvelope(ErrorCode.NotFound, $"Unknown method: {method}"))
        };
    }

    // ── Artist tag-entity resolution ─────────────────────────────────────────

    /// <summary>
    /// Resolves an artist name to the tag/index entity ID (the one AlbumArtistIds queries match).
    /// Never use album.MusicArtist?.Id — that's the folder-hierarchy entity and won't match.
    /// </summary>
    private string? ResolveArtistTagId(string? name) =>
        string.IsNullOrEmpty(name) ? null :
        _library.GetArtist(name) is MusicArtist a ? a.Id.ToString("N") : null;   // bare id, same as getArtists

    // ── Response helper ──────────────────────────────────────────────────────

    private IActionResult Respond(string format, JsonObject json, string? xml = null)
    {
        if (format == "json")
            return new ContentResult { Content = json.ToJsonString(), ContentType = "application/json; charset=utf-8", StatusCode = 200 };
        return new ContentResult { Content = xml ?? XmlBuilder.ErrorEnvelope(0, "XML not implemented"), ContentType = "text/xml; charset=utf-8", StatusCode = 200 };
    }

    private IActionResult Respond(string format, (JsonObject Json, string Xml) tuple) =>
        Respond(format, tuple.Json, tuple.Xml);

    private IActionResult ErrorResponse(string format, int code, string message) =>
        Respond(format, SubsonicEnvelope.Error(code, message), XmlBuilder.ErrorEnvelope(code, message));

    // ── getMusicFolders ──────────────────────────────────────────────────────

    private IActionResult GetMusicFolders(AuthResult auth, User user, string format)
    {
        var saved = SubsonicStore.GetUserLibrarySettings(auth.SubsonicUsername);

        // Get music virtual folders from Jellyfin
        var virtualFolders = _library.GetVirtualFolders();
        var musicFolders = virtualFolders
            .Where(f => f.CollectionType == MediaBrowser.Model.Entities.CollectionTypeOptions.music)
            .Where(f => Guid.TryParse(f.ItemId, out var fid) && _library.GetItemById<BaseItem>(fid, user) != null)
            .Where(f => !IsPodcastLibrary(f.ItemId))   // served by getPodcasts instead
            .Select(f => (f.ItemId, f.Name ?? ""))
            .ToList();

        if (saved.Count > 0)
            musicFolders = musicFolders.Where(f => saved.Contains(f.ItemId)).ToList();

        var json = SubsonicEnvelope.Ok(new()
        {
            ["musicFolders"] = new Dictionary<string, object>
            {
                ["musicFolder"] = musicFolders.Select(f => new Dictionary<string, object> { ["id"] = FolderIdToInt(f.ItemId), ["name"] = f.Item2 }).ToList()
            }
        });
        return Respond(format, json, XmlBuilder.MusicFolders(musicFolders));
    }

    // ── getArtists / getIndexes ──────────────────────────────────────────────

    private IActionResult GetArtists(AuthResult auth, User user, QueryParams p, string format)
    {
        var index = BuildArtistIndex(auth, user, p.MusicFolderId);
        var json = SubsonicEnvelope.Ok(new() { ["artists"] = BuildArtistsJson(index) });
        return Respond(format, json, XmlBuilder.Artists(index));
    }

    private IActionResult GetIndexes(AuthResult auth, User user, QueryParams p, string format)
    {
        var index = BuildArtistIndex(auth, user, p.MusicFolderId);
        var json = SubsonicEnvelope.Ok(new() { ["indexes"] = BuildArtistsJson(index) });
        return Respond(format, json, XmlBuilder.Indexes(index));
    }

    private List<(string Letter, List<(string Id, string Name, int AlbumCount)> Artists)> BuildArtistIndex(
        AuthResult auth, User user, string? musicFolderId)
    {
        var folderIds = GetEffectiveFolderIds(auth, user, musicFolderId);
        var cacheKey = $"artistIndex:{auth.JellyfinUserId}:{(folderIds == null ? "all" : string.Join(",", folderIds.OrderBy(x => x)))}";
        const long TtlMs = 15L * 60 * 1000;

        var entries = GetOrRefreshCache(
            cacheKey, TtlMs,
            build: () => BuildArtistList(user, folderIds).Select(a => new ArtistCacheEntry(a.Id, a.Name, a.AlbumCount)).ToList(),
            deserialize: json => JsonSerializer.Deserialize<List<ArtistCacheEntry>>(json),
            serialize: v => JsonSerializer.Serialize(v));

        return GroupByLetter(entries.Select(a => (a.Id, a.Name, a.AlbumCount)));
    }

    private record ArtistCacheEntry(string Id, string Name, int AlbumCount);
    private record GenreCacheEntry(string Name, int SongCount, int AlbumCount);

    private static readonly Regex _artistKeyRegex = new(@"[\s._/*'""\-]+", RegexOptions.Compiled);
    private static string CanonicalArtistKey(string name)
        => _artistKeyRegex.Replace(name.ToLowerInvariant(), "");

    private List<(string Id, string Name, int AlbumCount)> BuildArtistList(User user, List<string>? folderIds)
        => LibraryQueries.BuildArtistList(_library, user, folderIds);

    private static List<(string Letter, List<(string Id, string Name, int AlbumCount)> Artists)> GroupByLetter(
        IEnumerable<(string Id, string Name, int AlbumCount)> artists)
    {
        var grouped = new SortedDictionary<string, List<(string, string, int)>>();
        foreach (var a in artists)
        {
            var letter = ItemMapper.IndexLetter(a.Name);
            if (!grouped.ContainsKey(letter)) grouped[letter] = [];
            grouped[letter].Add(a);
        }
        return grouped.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private static Dictionary<string, object> BuildArtistsJson(List<(string Letter, List<(string Id, string Name, int AlbumCount)> Artists)> index) => new()
    {
        ["ignoredArticles"] = "The An A Die Das Ein Eine Les Le La",
        ["index"] = index.Select(g => new Dictionary<string, object>
        {
            ["name"] = g.Letter,
            ["artist"] = g.Artists.Select(a => new Dictionary<string, object>
            {
                ["id"] = a.Id,
                ["name"] = a.Name,
                ["coverArt"] = $"ar-{a.Id}",
                ["albumCount"] = a.AlbumCount,
            }).ToList()
        }).ToList()
    };

    // ── getArtist ────────────────────────────────────────────────────────────

    private IActionResult GetArtist(AuthResult auth, User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var artist = _library.GetItemById<MusicArtist>(guid, user);
        if (artist == null) return ErrorResponse(format, ErrorCode.NotFound, "Artist not found");

        var folderIds = GetEffectiveFolderIds(auth, user, null);

        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            AlbumArtistIds = [guid],
            Recursive = true,
        };
        ApplyFolderScoping(query, folderIds);

        var albums = _library.GetItemList(query).OfType<MusicAlbum>().ToList();
        _logger.LogInformation("[Subfin] getArtist {Name} (guid={Guid}): {Count} albums", artist.Name, guid, albums.Count);

        // Fallback 1: if no albums found, re-resolve via GetArtist(name) — the guid we received
        // may be a folder/hierarchy entity (whose ID doesn't work with AlbumArtistIds) rather than
        // the tag/index entity. GetArtist(name) returns the tag entity.
        if (albums.Count == 0 && !string.IsNullOrEmpty(artist.Name))
        {
            var tagEntity = _library.GetArtist(artist.Name);
            if (tagEntity != null && tagEntity.Id != guid)
            {
                _logger.LogInformation("[Subfin] getArtist fallback: tag entity {TagId} differs from passed {Guid}, retrying", tagEntity.Id, guid);
                var fallbackQuery = new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.MusicAlbum],
                    AlbumArtistIds = [tagEntity.Id],
                    Recursive = true,
                };
                ApplyFolderScoping(fallbackQuery, folderIds);
                albums = _library.GetItemList(fallbackQuery).OfType<MusicAlbum>().ToList();
            }
        }

        // Fallback 2: artists with special characters (e.g. *NSYNC, AC/DC) may still return 0
        // albums because Jellyfin's AlbumArtistIds lookup matches entity name lowercased against
        // CleanValue, which strips special chars (*nsync ≠ nsync). Fall back to fetching all
        // albums and filtering by AlbumArtist name in C#.
        if (albums.Count == 0 && !string.IsNullOrEmpty(artist.Name))
        {
            _logger.LogInformation("[Subfin] getArtist name-filter fallback for {Name}", artist.Name);
            var allQuery = new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.MusicAlbum],
                Recursive = true,
            };
            ApplyFolderScoping(allQuery, folderIds);
            albums = _library.GetItemList(allQuery).OfType<MusicAlbum>()
                .Where(a => string.Equals(a.AlbumArtist, artist.Name, StringComparison.OrdinalIgnoreCase)
                         || a.AlbumArtists.Any(n => string.Equals(n, artist.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        var mapped = ItemMapper.ToArtistWithAlbums(artist, albums);
        var json = SubsonicEnvelope.Ok(new() { ["artist"] = mapped });
        return Respond(format, json, XmlBuilder.Artist(mapped));
    }

    // ── getAlbum ─────────────────────────────────────────────────────────────

    private IActionResult GetAlbum(AuthResult auth, User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var album = _library.GetItemById<MusicAlbum>(guid, user);
        if (album == null) return ErrorResponse(format, ErrorCode.NotFound, "Album not found");

        // Recursive: multi-disc albums keep their tracks in disc subfolders (Album/CD 1/...)
        var songs = _library.GetItemList(new InternalItemsQuery(user)
        {
            ParentId = guid,
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Audio],
            OrderBy = [(ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending)],
        }).OfType<Audio>().ToList();

        var resolvedArtistId = ResolveArtistTagId(album.AlbumArtist ?? album.AlbumArtists.FirstOrDefault());
        var mapped = ItemMapper.ToAlbum(album, songs, resolvedArtistId);
        var json = SubsonicEnvelope.Ok(new() { ["album"] = mapped });
        return Respond(format, json, XmlBuilder.Album(mapped));
    }

    // ── getSong ──────────────────────────────────────────────────────────────

    private IActionResult GetSong(User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var song = _library.GetItemById<Audio>(guid, user);
        if (song == null) return ErrorResponse(format, ErrorCode.NotFound, "Song not found");

        var mapped = ToSongWithArtist(song);
        var json = SubsonicEnvelope.Ok(new() { ["song"] = mapped });
        return Respond(format, json, XmlBuilder.Song(mapped));
    }

    // ── getMusicDirectory ────────────────────────────────────────────────────

    private IActionResult GetMusicDirectory(AuthResult auth, User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var item = _library.GetItemById<BaseItem>(guid, user);
        if (item == null) return ErrorResponse(format, ErrorCode.NotFound, "Not found");

        // An album lists its tracks, including those in disc subfolders (Album/CD 1/...);
        // anything else lists its direct children.
        var children = item is MusicAlbum
            ? _library.GetItemList(new InternalItemsQuery(user)
            {
                ParentId = guid,
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Audio],
                OrderBy = [(ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending)],
            })
            : _library.GetItemList(new InternalItemsQuery(user)
            {
                ParentId = guid,
                OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending)],
            });

        // Fallback for special-char artists (e.g. *NSYNC, AC/DC): getIndexes emits the tag entity GUID
        // (parentless, used by AlbumArtistIds), but getMusicDirectory needs the folder/hierarchy entity
        // GUIDs (the actual parents of albums). For normal artists the same entity serves both roles;
        // for special-char artists Jellyfin normalizes the folder name (e.g. _NSYNC for *NSYNC) and
        // creates a separate tag entity. There may be one folder entity per library.
        if (children.Count == 0 && item is MusicArtist && item.ParentId == Guid.Empty)
        {
            var targetKey = CanonicalArtistKey(item.Name ?? "");
            var folderQuery = new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.MusicArtist],
                Recursive = true,
            };
            ApplyFolderScoping(folderQuery, GetEffectiveFolderIds(auth, user, null));
            var folderEntities = _library.GetItemList(folderQuery)
              .OfType<MusicArtist>()
              .Where(a => a.ParentId != Guid.Empty && CanonicalArtistKey(a.Name ?? "") == targetKey)
              .ToList();

            if (folderEntities.Count > 0)
            {
                _logger.LogInformation("[Subfin] getMusicDirectory fallback: tag entity {TagName} → {Count} folder entity/entities",
                    item.Name, folderEntities.Count);
                children = folderEntities
                    .SelectMany(fe => _library.GetItemList(new InternalItemsQuery(user)
                    {
                        ParentId = fe.Id,
                        OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending)],
                    }))
                    .DistinctBy(c => c.Id)
                    .OrderBy(c => c.SortName)
                    .ToList();
            }
        }

        var childMaps = children.Select(c => c switch
        {
            MusicAlbum album => ToAlbumWithArtist(album),
            Audio song => ToSongWithArtist(song),
            _ => null
        }).Where(c => c != null).Cast<Dictionary<string, object?>>().ToList();

        var parentId = item.ParentId == Guid.Empty ? null : item.ParentId.ToString("N");
        var json = SubsonicEnvelope.Ok(new()
        {
            ["directory"] = new Dictionary<string, object>
            {
                ["id"] = guid.ToString("N"),
                ["name"] = item.Name ?? "",
                ["parent"] = (object?)parentId ?? "",
                ["child"] = childMaps,
            }
        });
        return Respond(format, json, XmlBuilder.MusicDirectory(guid.ToString("N"), item.Name ?? "", parentId, childMaps));
    }

    // ── search3 ──────────────────────────────────────────────────────────────

    private IActionResult Search3(AuthResult auth, User user, QueryParams p, string format)
    {
        var query = p.Get("query") ?? "";
        var artistCount = p.GetInt("artistCount", 20);
        var albumCount = p.GetInt("albumCount", 20);
        var songCount = p.GetInt("songCount", 20);
        var artistOffset = p.GetInt("artistOffset", 0);
        var albumOffset = p.GetInt("albumOffset", 0);
        var songOffset = p.GetInt("songOffset", 0);

        // Search the artist index (tag entities, file-tag names) rather than GetItemList(MusicArtist)
        // which returns folder/hierarchy entities with Jellyfin-normalized names (e.g. "B.I.G_" instead of "B.I.G.").
        var folderIdsForSearch = GetEffectiveFolderIds(auth, user, null);
        var cacheKeyForSearch = $"artistIndex:{auth.JellyfinUserId}:{(folderIdsForSearch == null ? "all" : string.Join(",", folderIdsForSearch.OrderBy(x => x)))}";
        var cachedForSearch = SubsonicStore.GetDerivedCache(cacheKeyForSearch);
        var artistIndex = cachedForSearch != null
            ? (JsonSerializer.Deserialize<List<ArtistCacheEntry>>(cachedForSearch.ValueJson) ?? [])
                .Select(a => (a.Id, a.Name, a.AlbumCount))
            : BuildArtistList(user, folderIdsForSearch).Select(a => (a.Id, a.Name, a.AlbumCount));

        var lowerQuery = query.ToLowerInvariant();
        var artists = artistIndex
            .Where(a => a.Name.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase))
            .Skip(artistOffset)
            .Take(artistCount)
            .Select(a => new Dictionary<string, object?> { ["id"] = a.Id, ["name"] = a.Name, ["coverArt"] = $"ar-{a.Id}", ["albumCount"] = a.AlbumCount })
            .ToList();

        // Same library scope as the artist half (saved selection; never the podcast library)
        var albumQuery = new InternalItemsQuery(user)
        {
            SearchTerm = query,
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            Limit = albumCount,
            StartIndex = albumOffset,
            Recursive = true,
        };
        ApplyFolderScoping(albumQuery, folderIdsForSearch);
        var albums = _library.GetItemList(albumQuery).OfType<MusicAlbum>().Select(ToAlbumWithArtist).ToList();

        var songQuery = new InternalItemsQuery(user)
        {
            SearchTerm = query,
            IncludeItemTypes = [BaseItemKind.Audio],
            Limit = songCount,
            StartIndex = songOffset,
            Recursive = true,
        };
        ApplyFolderScoping(songQuery, folderIdsForSearch);
        var songs = _library.GetItemList(songQuery).OfType<Audio>().Select(ToSongWithArtist).ToList();

        var json = SubsonicEnvelope.Ok(new()
        {
            ["searchResult3"] = new Dictionary<string, object>
            {
                ["artist"] = artists,
                ["album"] = albums,
                ["song"] = songs,
            }
        });
        return Respond(format, json, XmlBuilder.SearchResult3(artists, albums, songs));
    }

    // ── getAlbumList / getAlbumList2 ─────────────────────────────────────────

    private IActionResult GetAlbumList(AuthResult auth, User user, QueryParams p, string format, bool v2)
    {
        var type = p.Get("type") ?? "alphabeticalByName";
        var size = Math.Min(p.GetInt("size", 10), 500);
        var offset = p.GetInt("offset", 0);

        if (type == "recent")
        {
            var recentFolderIds = GetEffectiveFolderIds(auth, user, p.MusicFolderId);
            var folderSuffix = recentFolderIds == null ? "all" : string.Join(",", recentFolderIds.OrderBy(x => x));
            var cacheKey = $"albumListRecent:{auth.JellyfinUserId}:{folderSuffix}:{size}:{offset}";
            const long RecentTtlMs = 5L * 60 * 1000;

            var albumGuids = GetOrRefreshCache(
                cacheKey, RecentTtlMs,
                build: () => BuildRecentAlbumIds(user, recentFolderIds, offset, size),
                deserialize: json => JsonSerializer.Deserialize<List<string>>(json),
                serialize: v => JsonSerializer.Serialize(v));

            var recentAlbums = albumGuids
                .Select(id => _library.GetItemById<MusicAlbum>(Guid.ParseExact(id, "N"), user))
                .Where(a => a != null)
                .Cast<MusicAlbum>()
                .Select(ToAlbumWithArtist)
                .ToList();

            var recentJson = SubsonicEnvelope.Ok(new() { [v2 ? "albumList2" : "albumList"] = new Dictionary<string, object> { ["album"] = recentAlbums } });
            return Respond(format, recentJson, XmlBuilder.AlbumList(recentAlbums, v2));
        }

        var (sortBy, sortOrder) = type switch
        {
            "newest" => (ItemSortBy.DateCreated, SortOrder.Descending),
            "alphabeticalByName" => (ItemSortBy.SortName, SortOrder.Ascending),
            "alphabeticalByArtist" => (ItemSortBy.AlbumArtist, SortOrder.Ascending),
            "random" => (ItemSortBy.Random, SortOrder.Ascending),
            "highest" => (ItemSortBy.CommunityRating, SortOrder.Descending),
            "frequent" => (ItemSortBy.PlayCount, SortOrder.Descending),
            _ => (ItemSortBy.SortName, SortOrder.Ascending),
        };

        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            OrderBy = [(sortBy, sortOrder)],
            Limit = size,
            StartIndex = offset,
            Recursive = true,
        };

        if (type == "starred") { query.IsFavorite = true; }
        if (type == "byYear")
        {
            var fromYear = p.GetInt("fromYear", 0);
            var toYear = p.GetInt("toYear", 9999);
            query.Years = Enumerable.Range(fromYear, Math.Max(1, toYear - fromYear + 1)).ToArray();
            query.OrderBy = [(ItemSortBy.ProductionYear, SortOrder.Ascending)];
        }
        if (type == "byGenre")
        {
            query.Genres = new List<string> { p.Get("genre") ?? "" };
        }

        var folderIds = GetEffectiveFolderIds(auth, user, p.MusicFolderId);
        ApplyFolderScoping(query, folderIds);

        var albums = _library.GetItemList(query).OfType<MusicAlbum>().Select(ToAlbumWithArtist).ToList();
        var json = SubsonicEnvelope.Ok(new() { [v2 ? "albumList2" : "albumList"] = new Dictionary<string, object> { ["album"] = albums } });
        return Respond(format, json, XmlBuilder.AlbumList(albums, v2));
    }

    // ── getRandomSongs ───────────────────────────────────────────────────────

    private IActionResult GetRandomSongs(AuthResult auth, User user, QueryParams p, string format)
    {
        var size = Math.Min(p.GetInt("size", 10), 500);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = size,
            Recursive = true,
        };

        // Honor the optional genre/fromYear/toYear filters — Tempus's genre "shuffle"
        // calls getRandomSongs?genre=X, and its year/decade views pass fromYear/toYear.
        var genre = p.Get("genre");
        if (!string.IsNullOrEmpty(genre))
            query.Genres = new List<string> { genre };

        var hasFrom = int.TryParse(p.Get("fromYear"), out var fromYear);
        var hasTo = int.TryParse(p.Get("toYear"), out var toYear);
        if (hasFrom || hasTo)
        {
            var lo = hasFrom ? fromYear : 0;
            var hi = hasTo ? toYear : DateTime.UtcNow.Year + 1;
            if (lo > hi) (lo, hi) = (hi, lo);
            query.Years = Enumerable.Range(lo, hi - lo + 1).ToArray();
        }

        ApplyFolderScoping(query, GetEffectiveFolderIds(auth, user, p.MusicFolderId));
        var songs = _library.GetItemList(query).OfType<Audio>().Select(ToSongWithArtist).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["randomSongs"] = new Dictionary<string, object> { ["song"] = songs } });
        return Respond(format, json, XmlBuilder.RandomSongs(songs));
    }

    // ── getGenres ────────────────────────────────────────────────────────────

    private IActionResult GetGenres(AuthResult auth, User user, QueryParams p, string format)
    {
        var folderIds = GetEffectiveFolderIds(auth, user, p.MusicFolderId);
        var folderSuffix = folderIds == null ? "all" : string.Join(",", folderIds.OrderBy(x => x));
        var cacheKey = $"genres:{auth.JellyfinUserId}:{folderSuffix}";
        const long TtlMs = 30L * 60 * 1000;

        var cached = GetOrRefreshCache(
            cacheKey, TtlMs,
            build: () =>
            {
                // Use GetMusicGenres (MusicGenre entity population), NOT GetGenres —
                // GetGenres returns the general Genre population dominated by movie/TV
                // genres, which no audio track carries (see github issue #1).
                var genreQuery = new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Audio, BaseItemKind.MusicAlbum],
                    Recursive = true,
                };
                ApplyFolderScoping(genreQuery, folderIds);
                var genreResult = _library.GetMusicGenres(genreQuery);
                return genreResult.Items.Select(g =>
                {
                    var name = g.Item1.Name ?? "";
                    var songQuery = new InternalItemsQuery(user)
                    {
                        Genres = new List<string> { name },
                        IncludeItemTypes = [BaseItemKind.Audio],
                        Recursive = true,
                    };
                    ApplyFolderScoping(songQuery, folderIds);
                    var songCount = _library.GetCount(songQuery);
                    var albumQuery = new InternalItemsQuery(user)
                    {
                        Genres = new List<string> { name },
                        IncludeItemTypes = [BaseItemKind.MusicAlbum],
                        Recursive = true,
                    };
                    ApplyFolderScoping(albumQuery, folderIds);
                    var albumCount = _library.GetCount(albumQuery);
                    return new GenreCacheEntry(name, songCount, albumCount);
                }).ToList();
            },
            deserialize: json => JsonSerializer.Deserialize<List<GenreCacheEntry>>(json),
            serialize: v => JsonSerializer.Serialize(v));

        var genres = cached.Select(g => (g.Name, g.SongCount, g.AlbumCount)).ToList();

        var jsonObj = SubsonicEnvelope.Ok(new()
        {
            ["genres"] = new Dictionary<string, object>
            {
                ["genre"] = genres.Select(g => new Dictionary<string, object> { ["value"] = g.Name, ["songCount"] = g.SongCount, ["albumCount"] = g.AlbumCount }).ToList()
            }
        });
        return Respond(format, jsonObj, XmlBuilder.Genres(genres));
    }

    // ── getSongsByGenre ──────────────────────────────────────────────────────

    private IActionResult GetSongsByGenre(AuthResult auth, User user, QueryParams p, string format)
    {
        var genre = p.Get("genre") ?? "";
        var count = Math.Min(p.GetInt("count", 10), 500);
        var offset = p.GetInt("offset", 0);

        var query = new InternalItemsQuery(user)
        {
            Genres = new List<string> { genre },
            IncludeItemTypes = [BaseItemKind.Audio],
            Limit = count,
            StartIndex = offset,
            Recursive = true,
        };
        ApplyFolderScoping(query, GetEffectiveFolderIds(auth, user, p.MusicFolderId));
        var songs = _library.GetItemList(query).OfType<Audio>().Select(ToSongWithArtist).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["songsByGenre"] = new Dictionary<string, object> { ["song"] = songs } });
        return Respond(format, json, XmlBuilder.SongsByGenre(songs));
    }

    // ── getPlaylists ─────────────────────────────────────────────────────────

    private IActionResult GetPlaylists(User user, string format)
    {
        var playlists = _playlists.GetPlaylists(user.Id)
            .Select(pl => MapPlaylist(pl, user, false)).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["playlists"] = new Dictionary<string, object> { ["playlist"] = playlists } });
        return Respond(format, json, XmlBuilder.Playlists(playlists));
    }

    // ── getPlaylist ──────────────────────────────────────────────────────────

    private IActionResult GetPlaylist(User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var pl = _library.GetItemById<Playlist>(guid, user);
        if (pl == null) return ErrorResponse(format, ErrorCode.NotFound, "Playlist not found");

        var mapped = MapPlaylist(pl, user, true);
        var json = SubsonicEnvelope.Ok(new() { ["playlist"] = mapped });
        return Respond(format, json, XmlBuilder.Playlist(mapped));
    }

    /// <summary>
    /// Playlist entries the user may see, in playlist order. Subsonic song indexes
    /// (songIndexToRemove) and songCount refer to this list, not the raw LinkedChildren.
    /// </summary>
    private List<(LinkedChild Entry, Audio Song)> VisiblePlaylistEntries(Playlist pl, User user) =>
        (pl.LinkedChildren ?? Array.Empty<LinkedChild>())
            .Select(lc => (Entry: lc, Song: lc.ItemId.HasValue ? _library.GetItemById<Audio>(lc.ItemId.Value, user) : null))
            .Where(t => t.Song != null)
            .Select(t => (t.Entry, t.Song!))
            .ToList();

    private Dictionary<string, object?> MapPlaylist(Playlist pl, User user, bool includeSongs)
    {
        var changed = pl.DateLastMediaAdded ?? pl.DateCreated;
        // List view (getPlaylists) skips per-entry visibility lookups and reports the raw count.
        var visible = includeSongs ? VisiblePlaylistEntries(pl, user) : null;
        var songs = visible?.Select(t => ToSongWithArtist(t.Song)).ToList() ?? new List<Dictionary<string, object?>>();

        return new()
        {
            ["id"] = $"pl-{pl.Id:N}",
            ["name"] = pl.Name ?? "",
            ["comment"] = pl.Overview ?? "",
            ["owner"] = (pl.OwnerUserId == user.Id ? user : _userManager.GetUserById(pl.OwnerUserId))?.Username ?? "",
            ["public"] = pl.OpenAccess,
            ["songCount"] = visible?.Count ?? pl.LinkedChildren?.Length ?? 0,
            ["duration"] = songs.Sum(s => s.TryGetValue("duration", out var d) ? d is int i ? i : 0 : 0),
            ["created"] = pl.DateCreated.ToString("o"),
            ["changed"] = (changed == default ? pl.DateCreated : changed).ToString("o"),
            ["coverArt"] = $"pl-{pl.Id:N}",
            ["entry"] = songs,
        };
    }

    // ── createPlaylist / updatePlaylist / deletePlaylist ─────────────────────

    private async Task<IActionResult> CreatePlaylist(User user, QueryParams p, string format)
    {
        var name = p.Get("name") ?? "New Playlist";
        var songIds = Request.Query["songId"].Select(s => s ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();
        var itemIds = songIds.Select(s => { Guid.TryParse(ItemMapper.StripPrefix(s), out var g); return g; })
            .Where(g => g != Guid.Empty && _library.GetItemById<Audio>(g, user) != null).ToArray();

        var result = await _playlists.CreatePlaylist(new MediaBrowser.Model.Playlists.PlaylistCreationRequest
        {
            Name = name,
            ItemIdList = itemIds,
            UserId = user.Id,
        });

        var pl = _library.GetItemById<Playlist>(Guid.Parse(result.Id));
        if (pl == null) return ErrorResponse(format, ErrorCode.Generic, "Failed to create playlist");

        var mapped = MapPlaylist(pl, user, true);
        var json = SubsonicEnvelope.Ok(new() { ["playlist"] = mapped });
        return Respond(format, json, XmlBuilder.Playlist(mapped));
    }

    private async Task<IActionResult> UpdatePlaylist(User user, QueryParams p, string format)
    {
        var id = p.Id ?? p.Get("playlistId");
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var pl = _library.GetItemById<Playlist>(guid, user);
        if (pl == null) return ErrorResponse(format, ErrorCode.NotFound, "Playlist not found");
        if (!PlaylistAccess.CanEdit(pl, user.Id)) return ErrorResponse(format, ErrorCode.NotAuthorized, "Not allowed to edit this playlist");

        // Rename if requested
        var name = p.Get("name");
        if (!string.IsNullOrEmpty(name))
        {
            pl.Name = name;
            await _library.UpdateItemAsync(pl, pl.GetParent(), ItemUpdateType.MetadataEdit, CancellationToken.None);
        }

        // Remove songs by index (collect entryIds first so index shifting doesn't matter)
        var indexesToRemove = Request.Query["songIndexToRemove"]
            .Select(s => int.TryParse(s, out var i) ? i : -1)
            .Where(i => i >= 0)
            .OrderByDescending(i => i)
            .ToList();

        if (indexesToRemove.Count > 0)
        {
            var children = VisiblePlaylistEntries(pl, user);
            var entryIds = indexesToRemove
                .Where(i => i < children.Count)
                .Select(i => children[i].Entry.ItemId?.ToString("N"))
                .Where(s => !string.IsNullOrEmpty(s))
                .Cast<string>()
                .ToList();

            if (entryIds.Count > 0)
                await _playlists.RemoveItemFromPlaylistAsync(guid.ToString("N"), entryIds);
        }

        // Add songs
        var songIdsToAdd = Request.Query["songIdToAdd"]
            .Select(s => s ?? "")
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => { Guid.TryParse(ItemMapper.StripPrefix(s), out var g); return g; })
            .Where(g => g != Guid.Empty && _library.GetItemById<Audio>(g, user) != null)
            .ToArray();

        if (songIdsToAdd.Length > 0)
#if JELLYFIN_12
            // Jellyfin 12 added an insert position (null = append) before userId
            await _playlists.AddItemToPlaylistAsync(guid, songIdsToAdd, position: null, userId: user.Id);
#else
            await _playlists.AddItemToPlaylistAsync(guid, songIdsToAdd, user.Id);
#endif

        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    private IActionResult DeletePlaylist(User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var pl = _library.GetItemById<Playlist>(guid, user);
        if (pl == null) return ErrorResponse(format, ErrorCode.NotFound, "Playlist not found");
        if (!PlaylistAccess.CanDelete(pl, user.Id)) return ErrorResponse(format, ErrorCode.NotAuthorized, "Only the owner can delete this playlist");

        _library.DeleteItem(pl, new MediaBrowser.Controller.Library.DeleteOptions { DeleteFileLocation = true });
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── star / unstar ────────────────────────────────────────────────────────

    private IActionResult Star(User user, QueryParams p, string format, bool star)
    {
        var ids = Request.Query["id"].Concat(Request.Query["albumId"]).Concat(Request.Query["artistId"])
            .Select(s => s ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();

        foreach (var id in ids)
        {
            if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) continue;
            var item = _library.GetItemById<BaseItem>(guid, user);
            if (item == null) continue;
            var data = _userData.GetUserData(user, item);
            if (data == null) continue;
            data.IsFavorite = star;
            _userData.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
        }
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── setRating ────────────────────────────────────────────────────────────

    private IActionResult SetRating(User user, QueryParams p, string format)
    {
        var id = p.Id;
        var rating = p.GetInt("rating", 0);
        if (string.IsNullOrEmpty(id)) return ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing id");
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        var item = _library.GetItemById<BaseItem>(guid, user);
        if (item == null) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        var data = _userData.GetUserData(user, item);
        if (data == null) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
        data.Rating = rating > 0 ? rating : null;
        _userData.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── scrobble ─────────────────────────────────────────────────────────────

    private async Task<IActionResult> Scrobble(AuthResult auth, User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        var item = _library.GetItemById<Audio>(guid, user);
        if (item == null) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        var submissionParam = Request.Query["submission"].ToString();
        var isSubmission = !string.Equals(submissionParam, "false", StringComparison.OrdinalIgnoreCase);

        var timeParam = Request.Query["time"].ToString();
        long? positionTicks = long.TryParse(timeParam, out var ms) ? ms * 10_000L : null;

        if (isSubmission)
        {
            var data = _userData.GetUserData(user, item);
            if (data != null)
            {
                data.PlayCount++;
                data.LastPlayedDate = DateTimeOffset.UtcNow.UtcDateTime;
                _userData.SaveUserData(user, item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
            }
        }

        // Items Jellyfin keeps a resume point for (AudioBook — podcast episodes in a Books library).
        // Most clients scrobble without `time`, and reporting progress at a made-up 0 would erase
        // the user's resume point in every Jellyfin client. Only report a position we were given.
        var resumable = item.SupportsPositionTicksResume;
        var reportPosition = positionTicks.HasValue || !resumable;

        try
        {
            var session = await SubsonicSession(auth, user);

            // A playback start counts a play in Jellyfin. Clients repeat now-playing scrobbles
            // within one play (Tempus: on every stream/seek) and follow them with the submission
            // scrobble, so only start when this client's session isn't already playing the item.
            if (session.NowPlayingItem?.Id != guid)
                await _sessions.OnPlaybackStart(new PlaybackStartInfo
                {
                    ItemId = guid,
                    SessionId = session.Id,
                    PositionTicks = positionTicks ?? (resumable ? _userData.GetUserData(user, item)?.PlaybackPositionTicks ?? 0L : 0L),
                    PlayMethod = PlayMethod.DirectPlay,
                    IsPaused = false,
                    CanSeek = true
                });

            if (isSubmission && reportPosition)
            {
                await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                {
                    ItemId = guid,
                    SessionId = session.Id,
                    PositionTicks = positionTicks ?? 0L,
                    IsPaused = false
                });
                await _sessions.OnPlaybackStopped(new PlaybackStopInfo
                {
                    ItemId = guid,
                    SessionId = session.Id,
                    PositionTicks = positionTicks ?? 0L,
                    Failed = false
                });
                _logger.LogInformation("[Subfin] scrobble: sent start+progress+stop (submission)");
            }
            else if (reportPosition)
            {
                _ = _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                {
                    ItemId = guid,
                    SessionId = session.Id,
                    PositionTicks = positionTicks ?? 0L,
                    IsPaused = false
                });
                _logger.LogInformation("[Subfin] scrobble: sent start+progress (now playing)");
            }
            else
            {
                // Resume position arrives via savePlayQueue; Jellyfin marks the item played itself
                // once reported progress reaches the end.
                _logger.LogInformation("[Subfin] scrobble: resumable item without time — sent start only");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Subfin] scrobble: session reporting failed (non-fatal)");
        }

        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── getNowPlaying ────────────────────────────────────────────────────────

    private IActionResult GetNowPlaying(User user, string format)
    {
        // Only audio the caller is allowed to see — never other users' video, or items from
        // libraries outside the caller's access.
        var sessions = _sessions.Sessions
            .Where(s => s.NowPlayingItem != null
                && _library.GetItemById<Audio>(s.NowPlayingItem.Id, user) != null)
            .ToList();
        var entries = sessions.Select(s =>
        {
            var item = s.NowPlayingItem;
            if (item == null) return null;
            var itemId = item.Id.ToString("N");
            var song = new Dictionary<string, object?>
            {
                ["id"] = itemId,
                ["title"] = item.Name ?? "",
                ["parent"] = item.ParentId?.ToString("N") ?? "",
                ["isDir"] = false,
                ["isVideo"] = false,
                ["type"] = "music",
                ["mediaType"] = "song",
                ["duration"] = ItemMapper.TicksToSeconds(item.RunTimeTicks),
                ["artist"] = item.Artists?.FirstOrDefault() ?? "",
                ["album"] = item.Album ?? "",
                ["coverArt"] = itemId,
            };
            var minutesAgo = (int)(DateTime.UtcNow - s.LastActivityDate).TotalMinutes;
            return new NowPlayingXml(song, s.UserName ?? "", minutesAgo, s.Id, s.DeviceName ?? "");
        }).Where(e => e != null).Cast<NowPlayingXml>().ToList();

        var json = SubsonicEnvelope.Ok(new()
        {
            ["nowPlaying"] = new Dictionary<string, object>
            {
                ["entry"] = entries.Select(e => e.Song).ToList()
            }
        });
        return Respond(format, json, XmlBuilder.NowPlaying(entries));
    }

    // ── savePlayQueue / getPlayQueue ─────────────────────────────────────────

    private async Task<IActionResult> SavePlayQueue(AuthResult auth, User user, QueryParams p, string format)
    {
        var ids = Request.Query["id"].Select(s => s ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();
        var current = p.Get("current");
        var position = p.GetLong("position", 0);
        var previous = SubsonicStore.GetPlayQueue(auth.SubsonicUsername);
        SubsonicStore.SavePlayQueue(auth.SubsonicUsername, ids, current, 0, position, "");

        // Clients save the queue periodically while playing (Airsonic-Refix every 10 s). For items
        // with a Jellyfin resume point, report the position as playback progress so it resumes in
        // Jellyfin clients too; Jellyfin applies its own rules (e.g. near the end → played).
        // Only when playback actually moved: a save caused by editing the queue in a paused (maybe
        // stale) client must not overwrite a newer position set in another client.
        var validPosition = long.TryParse(Request.Query["position"].ToString(), out var pos) && pos >= 0 && pos < long.MaxValue / 10_000L;
        var moved = previous == null || previous.CurrentId != current || previous.PositionMs != position;
        if (validPosition && moved && current != null && Guid.TryParse(ItemMapper.StripPrefix(current), out var cg)
            && _library.GetItemById<Audio>(cg, user) is { SupportsPositionTicksResume: true })
        {
            try
            {
                var session = await SubsonicSession(auth, user);
                await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                {
                    ItemId = cg,
                    SessionId = session.Id,
                    PositionTicks = pos * 10_000L,
                    IsPaused = false
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Subfin] savePlayQueue: progress reporting failed (non-fatal)");
            }
        }
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    /// <summary>
    /// Play-queue position, unless a Jellyfin client left a resume point on the current (resumable)
    /// item after the queue was saved. A Jellyfin position of 0 never wins: it is what our own
    /// near-the-end progress report produces (played → position reset), not a user's resume point.
    /// The 2 s slack ignores the progress written by the savePlayQueue request itself.
    /// </summary>
    private long ResumePositionMs(PlayQueueRecord pq, User user)
    {
        if (pq.CurrentId == null || !Guid.TryParse(ItemMapper.StripPrefix(pq.CurrentId), out var curGuid)) return pq.PositionMs;
        if (_library.GetItemById<Audio>(curGuid, user) is not { SupportsPositionTicksResume: true } item) return pq.PositionMs;
        if (_userData.GetUserData(user, item) is not { PlaybackPositionTicks: > 0 } ud || ud.LastPlayedDate is not DateTime lastPlayed) return pq.PositionMs;
        if (!DateTime.TryParse(pq.ChangedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var changed)) return pq.PositionMs;
        return IsNewerResume(lastPlayed, changed) ? ud.PlaybackPositionTicks / 10_000L : pq.PositionMs;
    }

    internal static bool IsNewerResume(DateTime jellyfinLastPlayedUtc, DateTime queueChangedUtc) =>
        jellyfinLastPlayedUtc.ToUniversalTime() > queueChangedUtc.ToUniversalTime().AddSeconds(2);

    /// <summary>The Jellyfin session representing this Subsonic client (device), for playback reporting.</summary>
    private Task<SessionInfo> SubsonicSession(AuthResult auth, User user)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        var clientName = Request.Query["c"].ToString() is { Length: > 0 } cn ? cn : (auth.JellyfinDeviceName ?? "Subfin");
        var clientVersion = Request.Query["v"].ToString() is { Length: > 0 } cv ? cv : "1.0.0";
        return _sessions.LogSessionActivity(
            clientName, clientVersion,
            auth.JellyfinDeviceId ?? "subfin-unknown",
            auth.JellyfinDeviceName ?? "Subfin Device",
            remoteIp, user);
    }

    private IActionResult GetPlayQueue(AuthResult auth, User user, string format)
    {
        var pq = SubsonicStore.GetPlayQueue(auth.SubsonicUsername);
        if (pq == null) return Respond(format, SubsonicEnvelope.Ok(new() { ["playQueue"] = new Dictionary<string, object>() }),
            XmlBuilder.OkEnvelope(w => { w.WriteStartElement("playQueue", "http://subsonic.org/restapi"); w.WriteEndElement(); }));

        var songs = pq.EntryIds.Select(id =>
        {
            if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return null;
            var audio = _library.GetItemById<Audio>(guid, user);
            return audio != null ? ToSongWithArtist(audio) : null;
        }).Where(s => s != null).Cast<Dictionary<string, object?>>().ToList();

        var positionMs = ResumePositionMs(pq, user);

        var json = SubsonicEnvelope.Ok(new()
        {
            ["playQueue"] = new Dictionary<string, object>
            {
                ["current"] = pq.CurrentId ?? "",
                ["position"] = positionMs,
                ["changed"] = pq.ChangedAt ?? "",
                ["changedBy"] = pq.ChangedBy,
                ["entry"] = songs,
            }
        });
        return Respond(format, json, XmlBuilder.PlayQueue(pq.CurrentId, pq.CurrentIndex, positionMs, pq.ChangedAt, pq.ChangedBy, songs));
    }

    // ── Shares ───────────────────────────────────────────────────────────────

    private IActionResult GetShares(AuthResult auth, User user, string format)
    {
        var shares = SubsonicStore.GetSharesForJellyfinUser(auth.JellyfinUserId);
        var baseUrl = Urls.PublicBase(Request);
        var xmlShares = shares.Select(s => BuildShareXml(s, baseUrl, user)).ToList();
        var json = SubsonicEnvelope.Ok(new() { ["shares"] = new Dictionary<string, object> { ["share"] = xmlShares.Select(ShareToJson).ToList() } });
        return Respond(format, json, XmlBuilder.Shares(xmlShares));
    }

    private IActionResult CreateShare(AuthResult auth, User user, QueryParams p, string format)
    {
        var ids = Request.Query["id"].Select(s => s ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList();
        var desc = p.Get("description");
        var expiresParam = p.Get("expires");
        string? expiresAt = null;
        if (!string.IsNullOrEmpty(expiresParam) && long.TryParse(expiresParam, out var ms) && ms > 0)
            expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("o");

        var device = ResolveAuthDevice(auth);
        if (device == null) return ErrorResponse(format, ErrorCode.Generic, "No linked device found. Link a device first.");

        // Expand IDs to a flat list of audio track GUIDs.
        // Artist IDs are bare GUIDs; album IDs use al- prefix; playlist IDs use pl- prefix.
        var flatIds = LibraryQueries.ExpandShareIds(_library, user, ids);
        if (flatIds.Count == 0) return ErrorResponse(format, ErrorCode.NotFound, "Nothing to share: no playable songs found for the given ids.");

        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace("+", "-").Replace("/", "_").Replace("=", "");
        var uid = SubsonicStore.InsertShare(device.Id, ids, flatIds, desc, expiresAt, secret);

        var share = SubsonicStore.GetShare(uid)!;
        var baseUrl = Urls.PublicBase(Request);
        var xmlShare = BuildShareXml(share, baseUrl, user);
        var json = SubsonicEnvelope.Ok(new() { ["shares"] = new Dictionary<string, object> { ["share"] = new[] { ShareToJson(xmlShare) } } });
        return Respond(format, json, XmlBuilder.ShareCreated(xmlShare));
    }

    private IActionResult UpdateShare(AuthResult auth, QueryParams p, string format)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing id");
        if (!ShareOwnedBy(id, auth)) return ErrorResponse(format, ErrorCode.NotFound, "Share not found");
        // Omitted params leave the stored value unchanged (editing only the description must
        // not wipe — and thereby revive — an expiry). expires=0 removes the expiry.
        var setDesc = Request.Query.ContainsKey("description");
        var desc = p.Get("description");
        var setExp = Request.Query.ContainsKey("expires");
        string? expiresAt = null;
        if (setExp && long.TryParse(p.Get("expires"), out var ms) && ms > 0)
            expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("o");
        SubsonicStore.UpdateShare(id, setDesc, desc, setExp, expiresAt);
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    private IActionResult DeleteShare(AuthResult auth, QueryParams p, string format)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing id");
        if (!ShareOwnedBy(id, auth)) return ErrorResponse(format, ErrorCode.NotFound, "Share not found");
        SubsonicStore.DeleteShare(id);
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    /// <summary>
    /// The linked device the request authenticated with (AuthResult.JellyfinDeviceId is
    /// "subfin-&lt;id&gt;"), falling back to any non-web-share device of the same Jellyfin user.
    /// </summary>
    private static LinkedDevice? ResolveAuthDevice(AuthResult auth)
    {
        var devId = auth.JellyfinDeviceId;
        if (devId != null && devId.StartsWith("subfin-", StringComparison.Ordinal)
            && long.TryParse(devId.AsSpan(7), out var id))
        {
            var d = SubsonicStore.GetDeviceById(id);
            if (d != null && string.Equals(d.JellyfinUserId, auth.JellyfinUserId, StringComparison.OrdinalIgnoreCase))
                return d;
        }
        return SubsonicStore.GetDevicesByJellyfinUserId(auth.JellyfinUserId)
            .FirstOrDefault(d => d.JellyfinDeviceId != SubsonicStore.WebShareDeviceSentinel);
    }

    /// <summary>True when the share was created by (a device linked to) the authenticated Jellyfin user.</summary>
    private static bool ShareOwnedBy(string shareUid, AuthResult auth)
    {
        var share = SubsonicStore.GetShare(shareUid);
        if (share == null) return false;
        var device = SubsonicStore.GetDeviceById(share.LinkedDeviceId);
        return device != null && string.Equals(device.JellyfinUserId, auth.JellyfinUserId, StringComparison.OrdinalIgnoreCase);
    }

    private ShareXml BuildShareXml(ShareRecord s, string baseUrl, User user)
    {
        var secret = SubsonicStore.GetShareSecret(s.ShareUid) ?? "";
        var url = $"{baseUrl}/subfin/share/{s.ShareUid}?secret={Uri.EscapeDataString(secret)}";
        var createdDt = DateTime.Parse(s.CreatedAt, CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        var created = createdDt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var expires = s.ExpiresAt != null
            ? ToShareDateTime(s.ExpiresAt)
            : createdDt.AddYears(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var songs = s.EntryIdsFlat.Select(id =>
        {
            if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return null;
            var audio = _library.GetItemById<Audio>(guid, user);
            return audio != null ? ToSongWithArtist(audio) : null;
        }).Where(x => x != null).Cast<Dictionary<string, object?>>().ToList();

        return new ShareXml(s.ShareUid, url, s.Description, user.Username, created, expires, s.VisitCount, songs);
    }

    private static string ToShareDateTime(string sqliteOrIsoDateTime) =>
        DateTime.Parse(sqliteOrIsoDateTime, CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal)
            .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static Dictionary<string, object> ShareToJson(ShareXml s) => new()
    {
        ["id"] = s.Id, ["url"] = s.Url, ["description"] = s.Description ?? "",
        ["username"] = s.Username, ["created"] = s.Created, ["expires"] = s.Expires,
        ["visitCount"] = s.VisitCount, ["songCount"] = s.Songs.Count,
        ["entry"] = s.Songs,
    };

    // ── getStarred / getStarred2 ─────────────────────────────────────────────

    private IActionResult GetStarred(User user, string format, bool v2)
    {
        var artists = _library.GetItemList(new InternalItemsQuery(user)
        { IncludeItemTypes = [BaseItemKind.MusicArtist], IsFavorite = true, Recursive = true })
            .OfType<MusicArtist>().Select(a => new Dictionary<string, object?> { ["id"] = a.Id.ToString("N"), ["name"] = a.Name ?? "" }).ToList();
        var albums = _library.GetItemList(new InternalItemsQuery(user)
        { IncludeItemTypes = [BaseItemKind.MusicAlbum], IsFavorite = true, Recursive = true })
            .OfType<MusicAlbum>().Select(ToAlbumWithArtist).ToList();
        var songs = _library.GetItemList(new InternalItemsQuery(user)
        { IncludeItemTypes = [BaseItemKind.Audio], IsFavorite = true, Recursive = true })
            .OfType<Audio>().Select(ToSongWithArtist).ToList();

        var json = SubsonicEnvelope.Ok(new()
        {
            [v2 ? "starred2" : "starred"] = new Dictionary<string, object> { ["artist"] = artists, ["album"] = albums, ["song"] = songs }
        });
        return Respond(format, json, XmlBuilder.Starred(artists, albums, songs, v2));
    }

    // ── getUser / getUsers ───────────────────────────────────────────────────

    private IActionResult GetUser(User user, string format)
    {
        // Clients (DSub etc.) hide the podcast tab unless podcastRole is set, so it means
        // "can read podcasts" here; management endpoints are separately admin-gated.
        var podcastRole = ResolvePodcastLibrary(user) != null;
        var userDict = new Dictionary<string, object>
        {
            ["username"] = user.Username,
            ["email"] = "",
            ["scrobblingEnabled"] = false,
            ["adminRole"] = false,
            ["settingsRole"] = false,
            ["downloadRole"] = user.HasPermission(PermissionKind.EnableContentDownloading),
            ["uploadRole"] = false,
            ["playlistRole"] = true,
            ["coverArtRole"] = false,
            ["commentRole"] = false,
            ["podcastRole"] = podcastRole,
            ["streamRole"] = user.HasPermission(PermissionKind.EnableMediaPlayback),
            ["jukeboxRole"] = false,
            ["shareRole"] = false,
            ["videoConversionRole"] = false,
        };
        var json = SubsonicEnvelope.Ok(new() { ["user"] = userDict });
        return Respond(format, json, XmlBuilder.User(user.Username,
            downloadRole: user.HasPermission(PermissionKind.EnableContentDownloading),
            streamRole: user.HasPermission(PermissionKind.EnableMediaPlayback),
            podcastRole: podcastRole));
    }

    // ── getScanStatus ────────────────────────────────────────────────────────

    private IActionResult GetScanStatus(string format)
    {
        var json = SubsonicEnvelope.Ok(new()
        { ["scanStatus"] = new Dictionary<string, object> { ["scanning"] = false, ["count"] = 0 } });
        return Respond(format, json, XmlBuilder.ScanStatus());
    }

    // ── getArtistInfo / getArtistInfo2 ───────────────────────────────────────

    private async Task<IActionResult> GetArtistInfo(AuthResult auth, User user, QueryParams p, string format, bool v2)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var artist = _library.GetItemById<MusicArtist>(guid, user);
        if (artist == null) return ErrorResponse(format, ErrorCode.NotFound, "Artist not found");

        var mbid = artist.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.MusicBrainzArtist);
        var info = await FetchLastFmArtistInfo(mbid, artist.Name);

        var similarArtistDicts = new List<Dictionary<string, object?>>();
        if (info != null)
        {
            foreach (var name in info.SimilarNames)
            {
                var similar = _library.GetArtist(name);
                if (similar == null) continue;
                similarArtistDicts.Add(new Dictionary<string, object?>
                {
                    ["id"] = similar.Id.ToString("N"),
                    ["name"] = similar.Name ?? name,
                    ["albumCount"] = 0,
                });
            }
        }

        var bio = info?.Bio;
        var mbidResult = info?.Mbid ?? mbid;
        var url = info?.Url;

        // Build the artist image URL pointing to Jellyfin's image endpoint.
        // Jellyfin stores artist images on the scanned entity; this URL serves it directly.
        var artistImageUrl = $"{Urls.PublicBase(Request)}/Items/{artist.Id:N}/Images/Primary";

        var jsonKey = v2 ? "artistInfo2" : "artistInfo";
        var jsonInfo = new Dictionary<string, object>
        {
            ["smallImageUrl"] = artistImageUrl,
            ["mediumImageUrl"] = artistImageUrl,
            ["largeImageUrl"] = artistImageUrl,
            ["similarArtist"] = similarArtistDicts.Select(s => (object)s).ToList(),
        };
        if (bio != null) jsonInfo["biography"] = bio;
        if (mbidResult != null) jsonInfo["musicBrainzId"] = mbidResult;
        if (url != null) jsonInfo["lastFmUrl"] = url;
        var json = SubsonicEnvelope.Ok(new() { [jsonKey] = jsonInfo });
        return Respond(format, json, XmlBuilder.ArtistInfo(bio, mbidResult, url, artistImageUrl, similarArtistDicts, v2));
    }

    // ── getAlbumInfo / getAlbumInfo2 ─────────────────────────────────────────

    private async Task<IActionResult> GetAlbumInfo(AuthResult auth, User user, QueryParams p, string format, bool v2)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var album = _library.GetItemById<MusicAlbum>(guid, user);
        if (album == null) return ErrorResponse(format, ErrorCode.NotFound, "Album not found");

        var mbid = album.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.MusicBrainzAlbum);
        var artistName = album.AlbumArtist ?? album.AlbumArtists.FirstOrDefault();
        var info = await FetchLastFmAlbumInfo(artistName, album.Name, mbid);

        var notes = info?.Notes;
        var mbidResult = info?.Mbid ?? mbid;
        var url = info?.Url;

        // Spec: getAlbumInfo2 returns <albumInfo> (unlike getArtistInfo2, which returns <artistInfo2>)
        const string jsonKey = "albumInfo";
        var jsonInfo = new Dictionary<string, object>();
        if (notes != null) jsonInfo["notes"] = notes;
        if (mbidResult != null) jsonInfo["musicBrainzId"] = mbidResult;
        if (url != null) jsonInfo["lastFmUrl"] = url;
        var json = SubsonicEnvelope.Ok(new() { [jsonKey] = jsonInfo });
        return Respond(format, json, XmlBuilder.AlbumInfo(notes, mbidResult, url, v2));
    }

    // ── getSimilarSongs / getSimilarSongs2 ───────────────────────────────────

    private IActionResult GetSimilarSongs(User user, QueryParams p, string format, bool v2)
    {
        var id = p.Id;
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var count = p.GetInt("count", 50);
        var dtoOptions = new DtoOptions();
        IReadOnlyList<BaseItem> results;

        var item = _library.GetItemById<BaseItem>(guid, user);
        if (item == null) return ErrorResponse(format, ErrorCode.NotFound, "Item not found");
        if (item is MusicArtist ma)
            results = _musicManager.GetInstantMixFromArtist(ma, user, dtoOptions);
        else
            results = _musicManager.GetInstantMixFromItem(item, user, dtoOptions);

        var songs = results.Take(count).OfType<Audio>().Select(ToSongWithArtist).ToList();
        var jsonKey = v2 ? "similarSongs2" : "similarSongs";
        var json = SubsonicEnvelope.Ok(new() { [jsonKey] = new Dictionary<string, object> { ["song"] = songs } });
        return Respond(format, json, XmlBuilder.SimilarSongs(songs, v2));
    }

    // ── getTopSongs ──────────────────────────────────────────────────────────

    private IActionResult GetTopSongs(User user, QueryParams p, string format)
    {
        var artistName = p.Get("artist");
        if (string.IsNullOrEmpty(artistName))
            return Respond(format, SubsonicEnvelope.Ok(new() { ["topSongs"] = new Dictionary<string, object> { ["song"] = new List<object>() } }), XmlBuilder.TopSongs([]));

        var count = p.GetInt("count", 50);
        var tagArtist = _library.GetArtist(artistName);
        if (tagArtist == null)
            return Respond(format, SubsonicEnvelope.Ok(new() { ["topSongs"] = new Dictionary<string, object> { ["song"] = new List<object>() } }), XmlBuilder.TopSongs([]));

        var songs = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            AlbumArtistIds = [tagArtist.Id],
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = count,
            Recursive = true,
        }).OfType<Audio>().Select(a => ItemMapper.ToSong(a, artistId: tagArtist.Id.ToString("N"))).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["topSongs"] = new Dictionary<string, object> { ["song"] = songs } });
        return Respond(format, json, XmlBuilder.TopSongs(songs));
    }

    // ── Last.fm helpers ──────────────────────────────────────────────────────

    private record LastFmArtistInfo(string? Bio, string? Url, string? Mbid, List<string> SimilarNames);
    private record LastFmAlbumInfo(string? Notes, string? Url, string? Mbid);

    private async Task<LastFmArtistInfo?> FetchLastFmArtistInfo(string? mbid, string? artistName)
    {
        var apiKey = SubsonicPlugin.Instance?.Configuration?.LastFmApiKey;
        if (string.IsNullOrEmpty(apiKey)) return null;

        var cacheKey = !string.IsNullOrEmpty(mbid)
            ? $"lastfm:artist:mbid:{mbid}"
            : $"lastfm:artist:name:{(artistName ?? "").ToLowerInvariant()}";

        var cached = SubsonicStore.GetDerivedCache(cacheKey);
        if (cached != null && (DateTime.UtcNow - DateTime.Parse(cached.CachedAt)).TotalDays < 30)
        {
            try { return JsonSerializer.Deserialize<LastFmArtistInfo>(cached.ValueJson); } catch { }
        }

        try
        {
            var url = !string.IsNullOrEmpty(mbid)
                ? $"https://ws.audioscrobbler.com/2.0/?method=artist.getinfo&mbid={Uri.EscapeDataString(mbid)}&api_key={apiKey}&format=json"
                : $"https://ws.audioscrobbler.com/2.0/?method=artist.getinfo&artist={Uri.EscapeDataString(artistName ?? "")}&api_key={apiKey}&format=json";

            var client = _httpClientFactory.CreateClient();
            var resp = await client.GetStringAsync(url);
            var doc = JsonNode.Parse(resp);
            var a = doc?["artist"];
            if (a == null) return null;

            var bio = a["bio"]?["summary"]?.GetValue<string>();
            var lastFmUrl = a["url"]?.GetValue<string>();
            var artistMbid = a["mbid"]?.GetValue<string>();
            var similar = a["similar"]?["artist"]?.AsArray()
                .Select(n => n?["name"]?.GetValue<string>()).Where(n => n != null).Cast<string>().ToList() ?? [];

            var info = new LastFmArtistInfo(bio, lastFmUrl, artistMbid, similar);
            SubsonicStore.SetDerivedCache(cacheKey, JsonSerializer.Serialize(info), null);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Subfin] Last.fm artist lookup failed for {Name}", artistName);
            return null;
        }
    }

    private async Task<LastFmAlbumInfo?> FetchLastFmAlbumInfo(string? artistName, string? albumName, string? mbid)
    {
        var apiKey = SubsonicPlugin.Instance?.Configuration?.LastFmApiKey;
        if (string.IsNullOrEmpty(apiKey)) return null;

        var cacheKey = !string.IsNullOrEmpty(mbid)
            ? $"lastfm:album:mbid:{mbid}"
            : $"lastfm:album:{(artistName ?? "").ToLowerInvariant()}:{(albumName ?? "").ToLowerInvariant()}";

        var cached = SubsonicStore.GetDerivedCache(cacheKey);
        if (cached != null && (DateTime.UtcNow - DateTime.Parse(cached.CachedAt)).TotalDays < 30)
        {
            try { return JsonSerializer.Deserialize<LastFmAlbumInfo>(cached.ValueJson); } catch { }
        }

        try
        {
            var url = !string.IsNullOrEmpty(mbid)
                ? $"https://ws.audioscrobbler.com/2.0/?method=album.getinfo&mbid={Uri.EscapeDataString(mbid)}&api_key={apiKey}&format=json"
                : $"https://ws.audioscrobbler.com/2.0/?method=album.getinfo&artist={Uri.EscapeDataString(artistName ?? "")}&album={Uri.EscapeDataString(albumName ?? "")}&api_key={apiKey}&format=json";

            var client = _httpClientFactory.CreateClient();
            var resp = await client.GetStringAsync(url);
            var doc = JsonNode.Parse(resp);
            var al = doc?["album"];
            if (al == null) return null;

            var notes = al["wiki"]?["summary"]?.GetValue<string>();
            var lastFmUrl = al["url"]?.GetValue<string>();
            var albumMbid = al["mbid"]?.GetValue<string>();

            var info = new LastFmAlbumInfo(notes, lastFmUrl, albumMbid);
            SubsonicStore.SetDerivedCache(cacheKey, JsonSerializer.Serialize(info), null);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Subfin] Last.fm album lookup failed for {Name}", albumName);
            return null;
        }
    }

    private async Task<IActionResult> GetLyrics(User user, QueryParams p, string format)
    {
        var artist = p.Get("artist") ?? "";
        var title = p.Get("title") ?? "";
        Audio? song = null;

        // Prefer lookup by id if provided (more reliable than artist/title matching)
        var id = p.Id;
        if (!string.IsNullOrEmpty(id) && Guid.TryParse(ItemMapper.StripPrefix(id), out var guid))
            song = _library.GetItemById<Audio>(guid, user);

        // Fall back to searching by title
        if (song == null && !string.IsNullOrEmpty(title))
        {
            var results = _library.GetItemList(new InternalItemsQuery(user)
            {
                SearchTerm = title,
                IncludeItemTypes = [BaseItemKind.Audio],
                Limit = 10,
                Recursive = true,
            }).OfType<Audio>();

            // Match artist too if provided
            song = string.IsNullOrEmpty(artist)
                ? results.FirstOrDefault()
                : results.FirstOrDefault(s => s.Artists.Any(a => string.Equals(a, artist, StringComparison.OrdinalIgnoreCase)));
        }

        string lyricsText = "";
        string resolvedArtist = artist;
        string resolvedTitle = title;

        if (song != null)
        {
            resolvedArtist = song.Artists.FirstOrDefault() ?? artist;
            resolvedTitle = song.Name ?? title;
            var dto = await _lyricManager.GetLyricsAsync(song, CancellationToken.None);
            if (dto?.Lyrics != null)
                lyricsText = string.Join("\n", dto.Lyrics.Select(l => l.Text ?? ""));
        }

        var json = SubsonicEnvelope.Ok(new()
        {
            ["lyrics"] = new Dictionary<string, object?>
            {
                ["artist"] = resolvedArtist,
                ["title"] = resolvedTitle,
                ["value"] = lyricsText,
            }
        });

        return Respond(format, json, XmlBuilder.OkEnvelope(w =>
        {
            w.WriteStartElement("lyrics", "http://subsonic.org/restapi");
            w.WriteAttributeString("artist", resolvedArtist);
            w.WriteAttributeString("title", resolvedTitle);
            if (!string.IsNullOrEmpty(lyricsText))
                w.WriteString(lyricsText);
            w.WriteEndElement();
        }));
    }

    private async Task<IActionResult> GetLyricsBySongId(User user, QueryParams p, string format)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing id");
        if (!TryParseItemId(id, format, out var guid, out var err)) return err!;

        var song = _library.GetItemById<Audio>(guid, user);
        if (song == null) return ErrorResponse(format, ErrorCode.NotFound, "Song not found");

        var dto = await _lyricManager.GetLyricsAsync(song, CancellationToken.None);

        var structuredLyrics = new List<object>();
        if (dto?.Lyrics != null && dto.Lyrics.Count > 0)
        {
            // Mark synced if metadata says so OR every line has a non-zero timestamp (LRC files
            // don't always set IsSynced). Require ALL lines to have timestamps — Tempus crashes
            // (NPE) on auto-unbox if any synced line is missing start.
            var allHaveTimestamps = dto.Lyrics.All(l => l.Start.HasValue && l.Start.Value > 0);
            var synced = (dto.Metadata?.IsSynced == true || allHaveTimestamps) && dto.Lyrics.All(l => l.Start.HasValue);
            var lang = "und"; // undetermined — Jellyfin doesn't expose language per lyric set
            var displayArtist = song.Artists.FirstOrDefault() ?? "";
            var displayTitle = song.Name ?? "";

            var lines = dto.Lyrics.Select(l =>
            {
                // Always include start (even for unsynced) — Navic's Line.start is non-nullable Int.
                // For unsynced lines or lines without a timestamp, default to 0.
                var startMs = synced && l.Start.HasValue ? (int)(l.Start.Value / 10000L) : 0;
                return (object)new Dictionary<string, object> { ["start"] = startMs, ["value"] = l.Text ?? "" };
            }).ToList();

            structuredLyrics.Add(new Dictionary<string, object>
            {
                ["lang"] = lang,
                ["synced"] = synced,
                ["displayArtist"] = displayArtist,
                ["displayTitle"] = displayTitle,
                ["line"] = lines,
            });
        }

        var json = SubsonicEnvelope.Ok(new()
        {
            ["lyricsList"] = new Dictionary<string, object> { ["structuredLyrics"] = structuredLyrics }
        });

        return Respond(format, json, XmlBuilder.OkEnvelope(w =>
        {
            w.WriteStartElement("lyricsList", "http://subsonic.org/restapi");
            foreach (var entry in structuredLyrics.Cast<Dictionary<string, object>>())
            {
                var isSynced = (bool)entry["synced"];
                var entryLang = (string)entry["lang"];
                w.WriteStartElement("structuredLyrics", "http://subsonic.org/restapi");
                w.WriteAttributeString("lang", entryLang);
                w.WriteAttributeString("synced", isSynced ? "true" : "false");
                w.WriteAttributeString("displayArtist", (string)entry["displayArtist"]);
                w.WriteAttributeString("displayTitle", (string)entry["displayTitle"]);
                foreach (var lineObj in ((List<object>)entry["line"]).Cast<Dictionary<string, object>>())
                {
                    w.WriteStartElement("line", "http://subsonic.org/restapi");
                    w.WriteAttributeString("start", lineObj["start"].ToString());
                    w.WriteAttributeString("value", lineObj["value"]?.ToString() ?? "");
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }));
    }

    // ── stream / download ────────────────────────────────────────────────────

    private const string PluginApiKeyName = "Subsonic-Plugin-Internal";

    private async Task<string?> GetOrCreatePluginApiKey()
    {
        const string cacheKey = "plugin-api-key";
        const double CacheDays = 30;

        var cached = SubsonicStore.GetDerivedCache(cacheKey);
        if (cached != null)
        {
            var ageDays = (DateTimeOffset.UtcNow - DateTimeOffset.Parse(cached.CachedAt)).TotalDays;
            if (ageDays < CacheDays)
                return cached.ValueJson;
        }

        var keys = await _authManager.GetApiKeys();
        var existing = keys.FirstOrDefault(k => k.AppName == PluginApiKeyName);

        if (existing == null)
        {
            await _authManager.CreateApiKey(PluginApiKeyName);
            keys = await _authManager.GetApiKeys();
            existing = keys.FirstOrDefault(k => k.AppName == PluginApiKeyName);
        }

        if (existing?.AccessToken == null) return null;

        SubsonicStore.SetDerivedCache(cacheKey, existing.AccessToken, null);
        return existing.AccessToken;
    }

    private static string FileMimeType(Audio item) =>
        ItemMapper.AudioMimeType(ItemMapper.AudioSuffix(item.Container, item.Path));

    private static (string container, string audioCodec, string mimeType) MapTranscodeFormat(string? format) =>
        (format ?? "mp3") switch
        {
            "mp3"  => ("mp3",  "mp3",    "audio/mpeg"),
            "aac"  => ("aac",  "aac",    "audio/aac"),
            "ogg"  => ("ogg",  "vorbis", "audio/ogg"),
            "opus" => ("webm", "opus",   "audio/webm"),
            "flac" => ("flac", "flac",   "audio/flac"),
            _      => ("mp3",  "mp3",    "audio/mpeg"),
        };

    private async Task<IActionResult> Stream(AuthResult auth, User user, QueryParams p)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return BadRequest();
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return NotFound();

        // Check share allowlist
        if (auth.ShareAllowedIds != null && !auth.ShareAllowedIds.Contains(guid.ToString("N")))
            return StatusCode(403);
        if (!user.HasPermission(PermissionKind.EnableMediaPlayback))
            return StatusCode(403);

        var item = _library.GetItemById<Audio>(guid, user);
        if (item?.Path == null) return NotFound();

        var format  = p.Format;
        var bitRate = p.MaxBitRate;   // kbps; 0 = unspecified
        var timeOff = p.TimeOffset;   // seconds; 0 = from start

        bool needsTranscode = (format != null && format != "raw") || bitRate > 0 || timeOff > 0;

        _logger.LogInformation("[Subfin] stream id={Id} format={Format} bitRate={BitRate} timeOff={TimeOff} needsTranscode={NeedsTranscode}",
            id, format, bitRate, timeOff, needsTranscode);

        if (!needsTranscode)
            return PhysicalFile(item.Path, FileMimeType(item), null, true);

        var apiKey = await GetOrCreatePluginApiKey();
        if (string.IsNullOrEmpty(apiKey))
        {
            _logger.LogWarning("[Subfin] Could not obtain plugin API key — serving direct");
            return PhysicalFile(item.Path, FileMimeType(item), null, true);
        }

        var (container, audioCodec, mimeType) = MapTranscodeFormat(format);
        var qs = $"audioCodec={audioCodec}&static=false" +
                 $"&userId={auth.JellyfinUserId}" +
                 $"&deviceId={Uri.EscapeDataString(auth.JellyfinDeviceId ?? "subfin")}";
        if (bitRate > 0) qs += $"&audioBitRate={bitRate * 1000}";
        if (timeOff > 0) qs += $"&startTimeTicks={(long)timeOff * 10_000_000L}";
        // Jellyfin names (and reuses) progressive transcode output by item + device + play session.
        // Without a session id, a request with a new timeOffset or maxBitRate was served the earlier
        // transcode of the same song (full length, old bitrate). Derive the session id from every
        // parameter that changes the output, so identical requests (e.g. Range retries) still
        // share one transcode while a seek or bitrate change gets a fresh one.
        qs += $"&playSessionId={TranscodeSessionId(guid, auth.JellyfinDeviceId, container, audioCodec, bitRate, timeOff)}";

        // Proxy to Jellyfin itself. Candidates, in order:
        //  1. explicit loopback on the HTTP port (+BaseUrl) — works behind reverse proxies, mapped
        //     ports and public names the server can't resolve, and ignores published-URL overrides;
        //  2. Jellyfin's own local-access URL (bind address) — for setups not listening on loopback;
        //  3. the client-facing URL — last resort (e.g. RequireHttps setups that redirect plain HTTP).
        // Redirects are not followed (they would drop the Authorization header); a 3xx or a
        // connection failure moves on to the next candidate.
        var path = $"/Audio/{guid:N}/stream.{container}?{qs}";
        var candidates = new[]
            {
                $"http://127.0.0.1:{_appHost.HttpPort}{Urls.BasePath(Request)}",
                _appHost.GetApiUrlForLocalAccess(allowHttps: false),
                Urls.PublicBase(Request),
            }
            .Select(b => b.TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        HttpResponseMessage? resp = null;
        foreach (var baseUrl in candidates)
        {
            var url = baseUrl + path;
            _logger.LogInformation("[Subfin] stream proxy → {Url}", url);
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{apiKey}\"");
            var rangeHeader = Request.Headers["Range"].ToString();
            if (!string.IsNullOrEmpty(rangeHeader))
                req.Headers.TryAddWithoutValidation("Range", rangeHeader);
            try
            {
                var r = await _proxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
                if ((int)r.StatusCode is >= 300 and < 400)
                {
                    _logger.LogInformation("[Subfin] stream proxy: {Url} redirected ({Status}), trying next", url, (int)r.StatusCode);
                    r.Dispose();
                    continue;
                }
                resp = r;
                break;
            }
            catch (HttpRequestException ex)
            {
                _logger.LogInformation("[Subfin] stream proxy: {Url} unreachable ({Message}), trying next", url, ex.Message);
            }
        }
        if (resp == null)
            return StatusCode(502);
        Response.RegisterForDispose(resp);
        Response.StatusCode = (int)resp.StatusCode;

        if (resp.Content.Headers.ContentLength.HasValue)
            Response.Headers["Content-Length"] = resp.Content.Headers.ContentLength.Value.ToString();
        if (resp.Content.Headers.ContentRange != null)
            Response.Headers["Content-Range"] = resp.Content.Headers.ContentRange.ToString();

        // Use our known mimeType — Jellyfin may return "video/webm" for audio-only WebM which confuses clients
        return new FileStreamResult(await resp.Content.ReadAsStreamAsync(), mimeType);
    }

    internal static string TranscodeSessionId(Guid itemId, string? deviceId, string container, string audioCodec, int bitRateKbps, int timeOffsetSeconds)
    {
        var key = $"{itemId:N}|{deviceId}|{container}|{audioCodec}|{bitRateKbps}|{timeOffsetSeconds}";
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)), 0, 16).ToLowerInvariant();
    }

    private IActionResult Download(AuthResult auth, User user, QueryParams p)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return BadRequest();
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return NotFound();

        // Share logins may only download the shared tracks
        if (auth.ShareAllowedIds != null && !auth.ShareAllowedIds.Contains(guid.ToString("N")))
            return StatusCode(403);
        if (!user.HasPermission(PermissionKind.EnableContentDownloading))
            return StatusCode(403);

        var item = _library.GetItemById<Audio>(guid, user);
        if (item?.Path == null) return NotFound();

        return PhysicalFile(item.Path, FileMimeType(item), Path.GetFileName(item.Path), true);
    }

    // ── getCoverArt / getAvatar ──────────────────────────────────────────────

    private IActionResult GetCoverArt(QueryParams p)
    {
        var id = p.Id;
        if (string.IsNullOrEmpty(id)) return BadRequest();
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out var guid)) return NotFound();
        return Redirect($"{Urls.BasePath(Request)}/Items/{guid:N}/Images/Primary");
    }

    private IActionResult GetAvatar(User user) =>
        Redirect($"{Urls.BasePath(Request)}/Users/{user.Id}/Images/Primary");

    // ── Cache helpers ────────────────────────────────────────────────────────

    // Stale-while-revalidate cache helper.
    // fresh hit (ageMs < ttl) → return deserialized value immediately
    // stale hit (ageMs >= ttl) → return stale value + fire background rebuild
    // miss                     → build synchronously, cache, return
    private T GetOrRefreshCache<T>(
        string cacheKey, long ttlMs,
        Func<T> build,
        Func<string, T?> deserialize,
        Func<T, string> serialize)
        where T : class
    {
        var cached = SubsonicStore.GetDerivedCache(cacheKey);
        if (cached != null)
        {
            var ageMs = (DateTimeOffset.UtcNow - DateTimeOffset.Parse(cached.CachedAt)).TotalMilliseconds;
            var value = deserialize(cached.ValueJson);
            if (value != null)
            {
                if (ageMs >= ttlMs)
                    FireBackgroundRefresh(cacheKey, build, serialize);
                return value;
            }
        }
        var built = build();
        SubsonicStore.SetDerivedCache(cacheKey, serialize(built), null);
        return built;
    }

    private void FireBackgroundRefresh<T>(string cacheKey, Func<T> build, Func<T, string> serialize) where T : class
    {
        if (!_refreshInProgress.TryAdd(cacheKey, 0)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var v = build();
                SubsonicStore.SetDerivedCache(cacheKey, serialize(v), null);
                _logger.LogInformation("[Subfin] BG cache refresh done: {Key}", cacheKey);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Subfin] BG cache refresh failed: {Key}", cacheKey);
            }
            finally
            {
                _refreshInProgress.TryRemove(cacheKey, out _);
            }
        });
    }

    // Jellyfin only sets LastPlayedDate on Audio (track) entities, not MusicAlbum.
    // Derive recently-played album order from track play history; returns album GUIDs (N-format).
    private List<string> BuildRecentAlbumIds(User user, List<string>? folderIds, int offset, int size)
    {
        var trackLimit = Math.Max(200, (offset + size) * 10);
        var trackQuery = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = trackLimit,
            Recursive = true,
        };
        ApplyFolderScoping(trackQuery, folderIds);

        var seenAlbums = new HashSet<Guid>();
        var albumIds = new List<Guid>();
        foreach (var track in _library.GetItemList(trackQuery).OfType<Audio>())
        {
            if (track.ParentId != Guid.Empty && seenAlbums.Add(track.ParentId))
                albumIds.Add(track.ParentId);
        }
        return albumIds.Skip(offset).Take(size).Select(id => id.ToString("N")).ToList();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    // Converts a Jellyfin music folder GUID string to a stable positive integer for JSON responses.
    // subsonic-kotlin (Navic) types MusicFolder.id as Int, not String.
    internal static int FolderIdToInt(string guidStr) =>
        (int)(BitConverter.ToUInt32(Guid.Parse(guidStr).ToByteArray(), 0) & 0x7FFFFFFF);

    // Returns false and sets error if id is null/empty or fails Guid parse; sets guid on success.
    private bool TryParseItemId(string? id, string format, out Guid guid, out IActionResult? error)
    {
        if (string.IsNullOrEmpty(id))
        {
            guid = default;
            error = ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing id");
            return false;
        }
        // Guid.Empty: no such item, and Jellyfin's GetItemById throws on it
        if (!Guid.TryParse(ItemMapper.StripPrefix(id), out guid) || guid == Guid.Empty)
        {
            error = ErrorResponse(format, ErrorCode.NotFound, "Not found");
            return false;
        }
        error = null;
        return true;
    }

    private static void ApplyFolderScoping(InternalItemsQuery query, List<string>? folderIds)
    {
        if (folderIds != null)
            query.AncestorIds = folderIds.Select(Guid.Parse).ToArray();
    }

    private Dictionary<string, object?> ToSongWithArtist(Audio s) =>
        ItemMapper.ToSong(s, artistId: ResolveArtistTagId(s.AlbumArtists.FirstOrDefault() ?? s.Artists.FirstOrDefault()));

    private Dictionary<string, object?> ToAlbumWithArtist(MusicAlbum a) =>
        ItemMapper.ToAlbumShort(a, ResolveArtistTagId(a.AlbumArtist ?? a.AlbumArtists.FirstOrDefault()));

    // A Music-type podcast library is never part of music browsing / search / random queries.
    private List<string>? GetEffectiveFolderIds(AuthResult auth, User user, string? clientParam) =>
        ScopeFolderIds(_library, user, GetRequestedFolderIds(auth, clientParam), clientRequested: !string.IsNullOrEmpty(clientParam));

    private List<string>? GetRequestedFolderIds(AuthResult auth, string? clientParam)
    {
        if (!string.IsNullOrEmpty(clientParam))
        {
            // Clients like Navic send musicFolderId as an integer (matching the int id we emit
            // in JSON). Map it back to the GUID string used internally.
            if (int.TryParse(clientParam, out var intId))
            {
                var match = _library.GetVirtualFolders()
                    .Where(f => f.CollectionType == MediaBrowser.Model.Entities.CollectionTypeOptions.music)
                    .FirstOrDefault(f => FolderIdToInt(f.ItemId) == intId);
                // Unknown int → nothing (falling back to "all" would ignore the client's choice)
                return [match?.ItemId ?? NoMatchFolderId];
            }
            return [clientParam];
        }
        var saved = SubsonicStore.GetUserLibrarySettings(auth.SubsonicUsername);
        return saved.Count == 0 ? null : saved;
    }
}

/// <summary>Thin wrapper over IQueryCollection for convenient param extraction.</summary>
public class QueryParams
{
    private readonly Microsoft.AspNetCore.Http.IQueryCollection _q;
    public QueryParams(Microsoft.AspNetCore.Http.IQueryCollection q) => _q = q;
    public string? Id => Get("id") ?? Get("playlistId");
    public string? MusicFolderId => Get("musicFolderId");
    public string? Format => Get("format");
    public int MaxBitRate => GetInt("maxBitRate", 0) > 0 ? GetInt("maxBitRate", 0) : GetInt("bitRate", 0);
    public int TimeOffset => GetInt("timeOffset", 0);
    public string? Get(string key) { var v = _q[key].ToString(); return string.IsNullOrEmpty(v) ? null : v; }
    public int GetInt(string key, int def) => int.TryParse(_q[key], out var v) ? v : def;
    public long GetLong(string key, long def) => long.TryParse(_q[key], out var v) ? v : def;
}
