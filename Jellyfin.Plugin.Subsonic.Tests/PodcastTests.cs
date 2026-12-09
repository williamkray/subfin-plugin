using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Jellyfin.Plugin.Subsonic.Mappers;
using Jellyfin.Plugin.Subsonic.Response;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using Xunit;

namespace Jellyfin.Plugin.Subsonic.Tests;

public class PodcastTests : IDisposable
{
    private static readonly XNamespace Ns = "http://subsonic.org/restapi";
    private readonly List<string> _temps = new();

    public PodcastTests() => PodcastStateCache.Clear();

    public void Dispose()
    {
        foreach (var d in _temps)
        {
            try { Directory.Delete(d, true); } catch { }
        }
    }

    private string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "subfin-pod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        _temps.Add(d);
        return d;
    }

    private const string FullJson = """
    { "FeedId": "feed1", "FeedUrl": "https://example.com/feed.xml", "Extra": 5,
      "Episodes": {
        "g1": { "Guid": "g1", "FileName": "2026-12-04 - Title.mp3", "PubDate": "2026-12-04T22:35:02+02:00",
                "DownloadedAtUtc": "2026-12-05T00:00:00Z", "PlayedByUsersUtc": {}, "Unknown": [1,2] }
      },
      "DismissedEpisodes": { "g2": { "Guid": "g2", "Reason": "UserDeleted", "DismissedAtUtc": "2026-12-05T00:00:00Z" } } }
    """;

    // ── Parse ──

    [Fact]
    public void Parse_ValidFull()
    {
        var s = PodcastState.Parse(FullJson);
        Assert.True(s.Ok);
        Assert.Equal("feed1", s.FeedId);
        Assert.Equal("https://example.com/feed.xml", s.FeedUrl);
        var e = s.FindEpisode("2026-12-04 - Title.mp3");
        Assert.NotNull(e);
        Assert.Equal("g1", e!.Guid);
        Assert.Equal(new DateTime(2026, 12, 4, 20, 35, 2, DateTimeKind.Utc), e.PubDateUtc);
        Assert.Equal(DateTimeKind.Utc, e.PubDateUtc!.Value.Kind);
    }

    [Fact]
    public void FindEpisode_MatchesFileNameOfFullPath_CaseInsensitive()
    {
        var s = PodcastState.Parse(FullJson);
        Assert.NotNull(s.FindEpisode("/media/pods/Show/2026-12-04 - TITLE.MP3"));
        Assert.Null(s.FindEpisode("/media/pods/Show/other.mp3"));
        Assert.Null(s.FindEpisode(null));
        Assert.Null(s.FindEpisode(""));
    }

    [Fact]
    public void Parse_EmptyObject_OkNoEpisodes()
    {
        var s = PodcastState.Parse("{}");
        Assert.True(s.Ok);
        Assert.Empty(s.EpisodesByFileName);
        Assert.Null(s.FeedUrl);
    }

    [Fact]
    public void Parse_WrongTypes_AreSkipped()
    {
        var s = PodcastState.Parse("""
        { "FeedUrl": 5, "Episodes": { "a": "str", "b": { "FileName": 7 }, "c": { "FileName": "c.mp3", "PubDate": "garbage" } } }
        """);
        Assert.True(s.Ok);
        Assert.Null(s.FeedUrl);
        Assert.Single(s.EpisodesByFileName);
        Assert.Null(s.FindEpisode("c.mp3")!.PubDateUtc);

        var s2 = PodcastState.Parse("""{ "Episodes": [1,2] }""");
        Assert.True(s2.Ok);
        Assert.Empty(s2.EpisodesByFileName);
    }

    [Fact]
    public void Parse_DefaultPubDate_IsNull()
    {
        var s = PodcastState.Parse("""{ "Episodes": { "a": { "FileName": "a.mp3", "PubDate": "0001-01-01T00:00:00" } } }""");
        Assert.Null(s.FindEpisode("a.mp3")!.PubDateUtc);
    }

    [Fact]
    public void Parse_MissingGuid_FallsBackToKey()
    {
        var s = PodcastState.Parse("""{ "Episodes": { "the-key": { "FileName": "a.mp3" } } }""");
        Assert.Equal("the-key", s.FindEpisode("a.mp3")!.Guid);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("\"str\"")]
    public void Parse_Invalid_NotOk(string json)
    {
        var s = PodcastState.Parse(json);
        Assert.False(s.Ok);
        Assert.False(string.IsNullOrEmpty(s.Error));
    }

    [Fact]
    public void Parse_LowercaseProperties()
    {
        var s = PodcastState.Parse("""{ "feedUrl": "https://x/y", "episodes": { "g": { "guid": "gg", "fileName": "a.mp3", "pubDate": "2026-01-02T03:04:05Z" } } }""");
        Assert.Equal("https://x/y", s.FeedUrl);
        Assert.Equal("gg", s.FindEpisode("a.mp3")!.Guid);
        Assert.NotNull(s.FindEpisode("a.mp3")!.PubDateUtc);
    }

    // ── Cache ──

    // A show downloaded by another tool has no state file: served normally, not as an error
    [Fact]
    public void Cache_MissingFile_IsOkWithoutError()
    {
        var s = PodcastStateCache.LoadForFolder(TempDir());
        Assert.True(s.Ok);
        Assert.Null(s.Error);
        Assert.Null(s.FeedUrl);
        Assert.Empty(s.EpisodesByFileName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Cache_NullOrEmptyPath_IsMissing(string? path)
    {
        Assert.Same(PodcastState.Missing, PodcastStateCache.LoadForFolder(path));
    }

    // ── Publish date from file name (shows without a provider state file) ──

    [Theory]
    [InlineData("/p/Show/2026-11-02 - Title.mp3", "2026-11-02")]
    [InlineData("/p/Show/2026_11_02_title.mp3", "2026-11-02")]
    [InlineData("/p/Show/2026.11.02 Title.m4a", "2026-11-02")]
    [InlineData("/p/Show/20261102-title.mp3", "2026-11-02")]
    [InlineData("/p/Show/Title (2024-02-29).mp3", "2024-02-29")]
    [InlineData("/p/2019-01-01 Show/2026-11-02 - Title.mp3", "2026-11-02")]   // directory names ignored
    [InlineData("/p/Show/Ep 12 2023-02-30 then 2023-03-01.mp3", "2023-03-01")] // invalid date skipped
    public void DateFromFileName_Parses(string path, string expected)
    {
        Assert.Equal(DateTime.Parse(expected + "T12:00:00Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal),
            PodcastMapper.DateFromFileName(path));
        Assert.Equal(DateTimeKind.Utc, PodcastMapper.DateFromFileName(path)!.Value.Kind);
    }

    [Theory]
    [InlineData("/p/Show/01 - Episode 1.mp3")]
    [InlineData("/p/Show/2026-1102 mixed separators.mp3")]
    [InlineData("/p/Show/id 120261102 inside a number.mp3")]
    [InlineData("/p/Show/2026-13-01 bad month.mp3")]
    [InlineData("/p/Show/1850-01-01 too old.mp3")]
    [InlineData("")]
    [InlineData(null)]
    public void DateFromFileName_NoDate(string? path)
    {
        Assert.Null(PodcastMapper.DateFromFileName(path));
    }

    [Fact]
    public void Cache_ValidFile_Parsed_AndRewriteReloads()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, PodcastState.FileName);
        File.WriteAllText(file, FullJson);
        var s1 = PodcastStateCache.LoadForFolder(dir);
        Assert.True(s1.Ok);
        Assert.Equal("feed1", s1.FeedId);
        Assert.Same(s1, PodcastStateCache.LoadForFolder(dir));

        File.WriteAllText(file, """{ "FeedId": "second-feed-with-longer-content", "FeedUrl": "https://other" }""");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
        var s2 = PodcastStateCache.LoadForFolder(dir);
        Assert.Equal("second-feed-with-longer-content", s2.FeedId);
    }

    [Fact]
    public void Cache_Corrupt_NotOk_NoThrow()
    {
        var dir = TempDir();
        File.WriteAllText(Path.Combine(dir, PodcastState.FileName), "{{{ corrupt");
        var s = PodcastStateCache.LoadForFolder(dir);
        Assert.False(s.Ok);
        Assert.False(string.IsNullOrEmpty(s.Error));
    }

    // ── FormatDate ──

    [Fact]
    public void FormatDate_AllKinds()
    {
        const string expected = "2026-12-04T10:20:30.000Z";
        Assert.Equal(expected, PodcastMapper.FormatDate(new DateTime(2026, 12, 4, 10, 20, 30, DateTimeKind.Utc)));
        Assert.Equal(expected, PodcastMapper.FormatDate(new DateTime(2026, 12, 4, 10, 20, 30, DateTimeKind.Unspecified)));
        var local = new DateTime(2026, 12, 4, 10, 20, 30, DateTimeKind.Utc).ToLocalTime();
        Assert.Equal(DateTimeKind.Local, local.Kind);
        Assert.Equal(expected, PodcastMapper.FormatDate(local));
    }

    // ── ToChannel ──

    [Fact]
    public void ToChannel_Ok()
    {
        var id = Guid.NewGuid();
        var folder = new Folder { Id = id, Name = "My Show" };
        var d = PodcastMapper.ToChannel(folder, PodcastState.Parse(FullJson), null);
        Assert.Equal("pc-" + id.ToString("N"), d["id"]);
        Assert.Equal("pc-" + id.ToString("N"), d["coverArt"]);
        Assert.Equal("https://example.com/feed.xml", d["url"]);
        Assert.Equal("My Show", d["title"]);
        Assert.Equal("completed", d["status"]);
        Assert.False(d.ContainsKey("errorMessage"));
        Assert.False(d.ContainsKey("episode"));
    }

    [Fact]
    public void ToChannel_Error_AndEpisodes()
    {
        var folder = new Folder { Id = Guid.NewGuid(), Name = "Show" };
        var list = new List<Dictionary<string, object?>>();
        var corrupt = PodcastState.Parse("{not json");
        var d = PodcastMapper.ToChannel(folder, corrupt, list);
        Assert.Equal("error", d["status"]);
        Assert.Equal("", d["url"]);
        Assert.Equal(corrupt.Error, d["errorMessage"]);
        Assert.Same(list, d["episode"]);
    }

    [Fact]
    public void ToChannel_NoStateFile_IsCompleted()
    {
        var folder = new Folder { Id = Guid.NewGuid(), Name = "Show" };
        var d = PodcastMapper.ToChannel(folder, PodcastState.Missing, null);
        Assert.Equal("completed", d["status"]);
        Assert.Equal("", d["url"]);
        Assert.False(d.ContainsKey("errorMessage"));
    }

    // ── ToEpisode / PublishDate ──

    // ToEpisode is not tested: ItemMapper.ToSong calls BaseItem.GetMediaStreams(), which needs
    // Jellyfin static services (NullReferenceException without a running server).

    [Fact]
    public void PublishDate_FallsBackToDateCreated()
    {
        var created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var item = new Audio { Id = Guid.NewGuid(), Path = "/pods/Show/unknown.mp3", DateCreated = created };
        Assert.Equal(created, PodcastMapper.PublishDate(item, PodcastState.Parse(FullJson)));
        Assert.Equal(created, PodcastMapper.PublishDate(item, PodcastState.Missing));
    }

    // Precedence for shows without (or not listed in) a state file: file name → mtime → DateCreated
    [Fact]
    public void PublishDate_Precedence()
    {
        var created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var modified = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var named = new Audio { Id = Guid.NewGuid(), Path = "/pods/Show/2026-11-02 - Title.mp3", DateCreated = created, DateModified = modified };
        Assert.Equal(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc), PodcastMapper.PublishDate(named, PodcastState.Missing));
        var undated = new Audio { Id = Guid.NewGuid(), Path = "/pods/Show/Undated.mp3", DateCreated = created, DateModified = modified };
        Assert.Equal(modified, PodcastMapper.PublishDate(undated, PodcastState.Missing));
        var bare = new Audio { Id = Guid.NewGuid(), Path = "/pods/Show/Undated.mp3", DateCreated = created };
        Assert.Equal(created, PodcastMapper.PublishDate(bare, PodcastState.Missing));
    }

    [Fact]
    public void PublishDate_UsesStateFileDate()
    {
        var item = new Audio { Id = Guid.NewGuid(), Path = "/pods/Show/2026-12-04 - Title.mp3", DateCreated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Assert.Equal(new DateTime(2026, 12, 4, 20, 35, 2, DateTimeKind.Utc), PodcastMapper.PublishDate(item, PodcastState.Parse(FullJson)));
    }

    // ── XmlBuilder ──

    private static Dictionary<string, object?> Ep(string id) => new()
    {
        ["id"] = id, ["title"] = "T", ["status"] = "completed", ["isDir"] = false,
    };

    [Fact]
    public void Xml_Podcasts_AttributeStyleWithNestedEpisodes()
    {
        var chans = new List<Dictionary<string, object?>>
        {
            new() { ["id"] = "pc-1", ["url"] = "https://x", ["title"] = "Show", ["status"] = "completed",
                    ["episode"] = new List<Dictionary<string, object?>> { Ep("pe-1"), Ep("pe-2") } },
        };
        var doc = XDocument.Parse(XmlBuilder.Podcasts(chans));
        var ch = doc.Root!.Element(Ns + "podcasts")!.Element(Ns + "channel")!;
        Assert.Equal("pc-1", (string?)ch.Attribute("id"));
        Assert.Equal("Show", (string?)ch.Attribute("title"));
        Assert.Null(ch.Attribute("episode"));
        var eps = ch.Elements(Ns + "episode").ToList();
        Assert.Equal(2, eps.Count);
        Assert.Equal("pe-1", (string?)eps[0].Attribute("id"));
        Assert.Empty(eps[0].Elements());
    }

    [Fact]
    public void Xml_NewestPodcasts()
    {
        var doc = XDocument.Parse(XmlBuilder.NewestPodcasts(new() { Ep("pe-1") }));
        var e = doc.Root!.Element(Ns + "newestPodcasts")!.Element(Ns + "episode")!;
        Assert.Equal("pe-1", (string?)e.Attribute("id"));
    }

    [Fact]
    public void Xml_PodcastEpisode()
    {
        var doc = XDocument.Parse(XmlBuilder.PodcastEpisode(Ep("pe-9")));
        var e = doc.Root!.Element(Ns + "podcastEpisode")!;
        Assert.Equal("pe-9", (string?)e.Attribute("id"));
    }

    [Fact]
    public void Xml_User_PodcastRole()
    {
        var on = XDocument.Parse(XmlBuilder.User("bob", podcastRole: true)).Root!.Element(Ns + "user")!;
        Assert.Equal("true", (string?)on.Attribute("podcastRole"));
        var off = XDocument.Parse(XmlBuilder.User("bob")).Root!.Element(Ns + "user")!;
        Assert.Equal("false", (string?)off.Attribute("podcastRole"));
    }

    [Fact]
    public void Xml_OpenSubsonicExtensions_Default()
    {
        var doc = XDocument.Parse(XmlBuilder.OpenSubsonicExtensions());
        var names = doc.Root!.Element(Ns + "openSubsonicExtensions")!.Elements(Ns + "extension")
            .Select(x => (string?)x.Attribute("name")).ToList();
        Assert.Contains("template", names);
        Assert.Contains("transcodeOffset", names);
        Assert.Contains("songLyrics", names);
    }
}

public class PodcastHtmlToTextTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("Plain notes", "Plain notes")]
    [InlineData("<p>One</p><p>Two</p>", "One\nTwo")]
    [InlineData("a<br>b<br/>c", "a\nb\nc")]
    [InlineData("Tom &amp; Jerry &lt;3 &nbsp;x", "Tom & Jerry <3 x")]
    [InlineData("<p>Read <a href=\"https://x\"><strong>this</strong></a> now</p>", "Read this now")]
    [InlineData("<ul><li>A</li><li>B</li></ul>", "• A\n• B")]
    [InlineData("<p>x</p><script>alert(1)</script><style>p{}</style><p>y</p>", "x\ny")]
    [InlineData("<p>a</p>\n\n\n\n<p>b</p>", "a\n\nb")]
    public void Converts(string? html, string expected) =>
        Assert.Equal(expected, Jellyfin.Plugin.Subsonic.Mappers.PodcastMapper.HtmlToText(html));
}

public class PodcastResumeTests
{
    private static readonly DateTime Changed = new(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);

    [Fact] public void NativeResumeLaterWins() => Assert.True(Jellyfin.Plugin.Subsonic.Controllers.SubsonicController.IsNewerResume(Changed.AddMinutes(5), Changed));
    [Fact] public void SameRequestProgressDoesNotWin() => Assert.False(Jellyfin.Plugin.Subsonic.Controllers.SubsonicController.IsNewerResume(Changed.AddMilliseconds(900), Changed));
    [Fact] public void OlderResumeLoses() => Assert.False(Jellyfin.Plugin.Subsonic.Controllers.SubsonicController.IsNewerResume(Changed.AddMinutes(-5), Changed));

    [Fact]
    public void HostileUnclosedScriptIsFast()
    {
        var hostile = string.Concat(Enumerable.Repeat("<script>aaaa", 10_000));   // ~120 KB
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Jellyfin.Plugin.Subsonic.Mappers.PodcastMapper.HtmlToText(hostile);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }
}
