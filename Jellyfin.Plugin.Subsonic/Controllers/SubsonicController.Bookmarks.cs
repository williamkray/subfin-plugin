using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Subsonic.Auth;
using Jellyfin.Plugin.Subsonic.Mappers;
using Jellyfin.Plugin.Subsonic.Response;
using Jellyfin.Plugin.Subsonic.Store;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Subsonic.Controllers;

/// <summary>
/// Subsonic bookmarks backed by Jellyfin's native per-user resume point, so a position saved in a
/// Subsonic client (Tempus: every 15 s while playing, and on pause) resumes in Jellyfin clients and
/// vice versa. Only items Jellyfin keeps a resume point for (<c>SupportsPositionTicksResume</c>:
/// AudioBook — podcast episodes in a Books library, audiobooks) are stored; bookmarks on music
/// tracks are accepted and ignored, because reporting a mid-track position for music makes
/// Jellyfin mark the track played.
/// </summary>
public partial class SubsonicController
{
    // ── createBookmark ───────────────────────────────────────────────────────

    private async Task<IActionResult> CreateBookmark(AuthResult auth, User user, QueryParams p, string format)
    {
        if (!TryParseItemId(p.Id, format, out var guid, out var error)) return error!;
        if (!long.TryParse(Request.Query["position"].ToString(), out var positionMs) || positionMs < 0 || positionMs >= long.MaxValue / 10_000L)
            return ErrorResponse(format, ErrorCode.RequiredParameterMissing, "Missing or invalid position");

        var item = _library.GetItemById<Audio>(guid, user);
        if (item == null) return ErrorResponse(format, ErrorCode.NotFound, "Not found");

        if (!item.SupportsPositionTicksResume) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        // Playback progress (not a direct UserData write) applies Jellyfin's own rules
        // (< MinAudiobookResume → not stored; within MaxAudiobookResume of the end → played).
        var ticks = positionMs * 10_000L;
        try
        {
            var session = await SubsonicSession(auth, user);
            var playing = session.NowPlayingItem?.Id == guid;
            await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
            {
                ItemId = guid, SessionId = session.Id, PositionTicks = ticks, IsPaused = false
            });
            // Not part of a started playback (no scrobble start): stop at once, so the session does
            // not linger as "now playing" and Jellyfin's idle-session cleanup cannot later re-stop
            // at this position over a newer one saved from another client.
            if (!playing && item.RunTimeTicks is > 0)
                await _sessions.OnPlaybackStopped(new PlaybackStopInfo
                {
                    ItemId = guid, SessionId = session.Id, PositionTicks = ticks, Failed = false
                });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Subfin] createBookmark: could not report position for {Id}", guid);
            return ErrorResponse(format, ErrorCode.Generic, "Could not save bookmark.");
        }
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── deleteBookmark ───────────────────────────────────────────────────────

    private async Task<IActionResult> DeleteBookmark(AuthResult auth, User user, QueryParams p, string format)
    {
        if (!TryParseItemId(p.Id, format, out var guid, out var error)) return error!;
        var item = _library.GetItemById<Audio>(guid, user);
        if (item == null) return ErrorResponse(format, ErrorCode.NotFound, "Not found");
        if (!item.SupportsPositionTicksResume) return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());

        // Tempus deletes the bookmark when an episode plays to completion. By then its last
        // createBookmark (≤ 15 s before the end) has made Jellyfin mark it played and reset the
        // position. If this client's session is still on the item, end it at the current position
        // (no state change, and no idle-session stop resurrecting an old position later); a session
        // that has moved on to another item is left alone. Then clear any position still left.
        try
        {
            var session = await SubsonicSession(auth, user);
            // Without a known duration Jellyfin marks any stopped item played — skip the stop
            if (session.NowPlayingItem?.Id == guid && item.RunTimeTicks is > 0)
                await _sessions.OnPlaybackStopped(new PlaybackStopInfo
                {
                    ItemId = guid,
                    SessionId = session.Id,
                    PositionTicks = _userData.GetUserData(user, item)?.PlaybackPositionTicks ?? 0L,
                    Failed = false
                });
            var data = _userData.GetUserData(user, item);
            if (data != null && data.PlaybackPositionTicks > 0)
            {
                data.PlaybackPositionTicks = 0;
                _userData.SaveUserData(user, item, data, UserDataSaveReason.PlaybackProgress, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Subfin] deleteBookmark: could not clear position for {Id}", guid);
            return ErrorResponse(format, ErrorCode.Generic, "Could not delete bookmark.");
        }
        return Respond(format, SubsonicEnvelope.Ok(), XmlBuilder.Ping());
    }

    // ── getBookmarks ─────────────────────────────────────────────────────────

    private IActionResult GetBookmarks(User user, string format)
    {
        var items = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.AudioBook],
            IsResumable = true,
            Recursive = true,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = 200,
        }).OfType<Audio>().ToList();

        // Podcast episodes are returned as episodes (pe- id, type podcast, streamId) so clients
        // match them with the episode ids they bookmarked and play them as podcasts.
        var lib = items.Count > 0 ? ResolvePodcastLibrary(user) : null;
        var stamps = items.Count > 0 ? SubsonicStore.GetResumeStamps(user.Id) : [];
        var bookmarks = new List<(DateTime Changed, Dictionary<string, object?> Bookmark)>();
        foreach (var item in items)
        {
            var data = _userData.GetUserData(user, item);
            if (data == null || data.PlaybackPositionTicks <= 0) continue;
            var channel = lib == null ? null : TryGetPodcastChannel(user, lib, item);
            Dictionary<string, object?> entry;
            if (channel != null) entry = EpisodeDict(user, channel, item);
            else
            {
                entry = ToSongWithArtist(item);
                entry["type"] = "audiobook";
                // Same as episodes: path leaks the server layout; albumId is a plain Folder in Books libraries
                entry.Remove("path");
                entry.Remove("albumId");
                entry["bookmarkPosition"] = data.PlaybackPositionTicks / 10_000L;
            }
            // When the position last changed, from any client (ResumeTracker); positions saved
            // before Subfin recorded them fall back to Jellyfin's last-played date
            DateTime created, changed;
            var fallback = data.LastPlayedDate ?? item.DateCreated;
            if (!stamps.TryGetValue(item.Id, out var st))
                created = changed = fallback;
            else if (st.PositionTicks == data.PlaybackPositionTicks)
                (created, changed) = (st.CreatedUtc, st.ChangedUtc);
            else
            {
                // The current position was not recorded (a save racing this request, or a change
                // made while untracked): it is newer than the stamp, so never report an older time
                created = st.CreatedUtc;
                changed = st.ChangedUtc > fallback.ToUniversalTime() ? st.ChangedUtc : fallback;
            }
            bookmarks.Add((changed, new Dictionary<string, object?>
            {
                ["position"] = data.PlaybackPositionTicks / 10_000L,
                ["username"] = user.Username,
                ["comment"] = "",
                ["created"] = PodcastMapper.FormatDate(created),
                ["changed"] = PodcastMapper.FormatDate(changed),
                ["entry"] = entry,
            }));
        }
        var ordered = bookmarks.OrderByDescending(b => b.Changed).Select(b => b.Bookmark).ToList();

        var json = SubsonicEnvelope.Ok(new() { ["bookmarks"] = new Dictionary<string, object> { ["bookmark"] = ordered } });
        return Respond(format, json, XmlBuilder.Bookmarks(ordered));
    }
}
