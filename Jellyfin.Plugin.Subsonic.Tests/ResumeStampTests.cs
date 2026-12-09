using System;
using System.IO;
using Jellyfin.Plugin.Subsonic.Store;
using Xunit;

namespace Jellyfin.Plugin.Subsonic.Tests;

/// <summary>Bookmark created/changed timestamps recorded per (user, item) resume position.</summary>
[Collection("GlobalStoreAndCrypto")]   // Crypto.SetSalt / SubsonicStore.Initialize are process-wide
public class ResumeStampTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 20, 0, 0, DateTimeKind.Utc);

    private static void InitStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "subfin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        SubsonicStore.Initialize(Path.Combine(dir, "subsonic.db"), Convert.ToBase64String(new byte[32]));
    }

    [Fact]
    public void ChangedMovesOnlyWhenPositionChanges_CreatedResetsAfterClear()
    {
        InitStore();
        Guid user = Guid.NewGuid(), other = Guid.NewGuid(), item = Guid.NewGuid();

        SubsonicStore.RecordResumePosition(user, item, 100, T0);
        Assert.Equal((100L, T0, T0), SubsonicStore.GetResumeStamps(user)[item]);

        // Same position re-reported (a paused player): nothing moves
        SubsonicStore.RecordResumePosition(user, item, 100, T0.AddMinutes(1));
        Assert.Equal((100L, T0, T0), SubsonicStore.GetResumeStamps(user)[item]);

        // Position moved: changed advances, created stays
        SubsonicStore.RecordResumePosition(user, item, 200, T0.AddMinutes(2));
        Assert.Equal((200L, T0, T0.AddMinutes(2)), SubsonicStore.GetResumeStamps(user)[item]);

        // Cleared (played / deleteBookmark): no bookmark
        SubsonicStore.RecordResumePosition(user, item, 0, T0.AddMinutes(3));
        Assert.False(SubsonicStore.GetResumeStamps(user).ContainsKey(item));

        // A new position after a clear is a new bookmark: created resets
        SubsonicStore.RecordResumePosition(user, item, 300, T0.AddMinutes(4));
        Assert.Equal((300L, T0.AddMinutes(4), T0.AddMinutes(4)), SubsonicStore.GetResumeStamps(user)[item]);

        // Per user
        Assert.Empty(SubsonicStore.GetResumeStamps(other));
        SubsonicStore.RecordResumePosition(other, item, 50, T0.AddMinutes(5));
        Assert.Equal(300L, SubsonicStore.GetResumeStamps(user)[item].PositionTicks);
        Assert.Equal(50L, SubsonicStore.GetResumeStamps(other)[item].PositionTicks);
    }

    [Fact]
    public void StampsAreUtc()
    {
        InitStore();
        Guid user = Guid.NewGuid(), item = Guid.NewGuid();
        SubsonicStore.RecordResumePosition(user, item, 10, T0);
        var st = SubsonicStore.GetResumeStamps(user)[item];
        Assert.Equal(DateTimeKind.Utc, st.ChangedUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, st.CreatedUtc.Kind);
    }
}
