using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Subsonic.Store;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Subsonic.Playback;

/// <summary>
/// Records when a user's resume position on a resumable audio item (AudioBook: podcast episodes in
/// a Books library, audiobooks) changes, from any client — Jellyfin's own apps included, since
/// every play-state change goes through <see cref="IUserDataManager.UserDataSaved"/>. getBookmarks
/// reports it as the bookmark's created/changed time.
/// </summary>
public sealed class ResumeTracker : IHostedService
{
    private readonly IUserDataManager _userData;
    private readonly ILogger<ResumeTracker> _logger;

    public ResumeTracker(IUserDataManager userData, ILogger<ResumeTracker> logger)
    {
        _userData = userData;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!SubsonicStore.IsInitialized)
        {
            _logger.LogWarning("[Subfin] store not initialized — bookmark timestamps will not be recorded");
            return Task.CompletedTask;
        }
        _userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            if (e.Item is not Audio audio || !audio.SupportsPositionTicksResume || e.UserData == null) return;
            // Repeats of the same position (Jellyfin web re-reports a paused one every 10 s) are a
            // no-op in the upsert
            SubsonicStore.RecordResumePosition(e.UserId, audio.Id, Math.Max(0L, e.UserData.PlaybackPositionTicks), DateTime.UtcNow);
        }
        catch (Exception ex)   // never break Jellyfin's save path
        {
            _logger.LogWarning(ex, "[Subfin] could not record resume position change");
        }
    }
}
