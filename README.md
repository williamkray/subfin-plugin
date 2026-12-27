> **This project has moved.** Its home is now <https://git.mssj.me/wreck/subfin-plugin>. This GitHub repository is a mirror of that one; please go there for the latest code and releases.

# Subfin — Subsonic plugin for Jellyfin

Exposes an [OpenSubsonic](https://opensubsonic.netlify.app/)-compatible REST API directly from Jellyfin. Subsonic and Navidrome clients connect to your existing Jellyfin server — no separate process, no proxy.

## Requirements

- Jellyfin **10.11.x** or **12.x**

Each release ships one build per Jellyfin line (`10.11.X.Y` for 10.11.x, `12.0.X.Y` for 12.x).
Installing from the plugin repository picks the right one automatically.

## Building

```bash
dotnet build                              # Jellyfin 10.11 (.NET 9) — default
dotnet build -p:JellyfinTarget=12         # Jellyfin 12.x (.NET 10 SDK required)
dotnet test  -p:JellyfinTarget=12
```

### Integration tests

`tests/integration/` starts a throwaway Jellyfin (Docker) with the plugin and a generated,
copyright-free fixture library (multi-disc album, loose files, two libraries, a restricted
user), then checks endpoint behaviour, security scoping and streaming. CI runs it against
the latest Jellyfin 10.11 and 12 images.

```bash
dotnet publish -c Release Jellyfin.Plugin.Subsonic
tests/integration/setup-jellyfin.sh jellyfin/jellyfin:10.11 \
  Jellyfin.Plugin.Subsonic/bin/Release/net9.0/publish/Jellyfin.Plugin.Subsonic.dll 10.11.5.7 10.11.0.0
tests/integration/checks.sh            # requires curl, jq, ffmpeg
docker rm -f subfin-it
```

## Installation

1. In Jellyfin, go to **Dashboard → Plugins → Repositories** and add:
   ```
   https://raw.githubusercontent.com/williamkray/subfin-plugin/main/jellyfin-plugin-subfin-manifest.json
   ```
2. Go to **Catalog**, find **Subfin**, and install it.
3. Restart Jellyfin.

## Client setup

Each Subsonic client needs its own app password. This is separate from your Jellyfin password.

1. Open **`http://<your-jellyfin>/subfin/`** in a browser (you must be logged in to Jellyfin).
2. Optionally enter a label (e.g. "DSub on Phone"), then click **Link Device**.
3. Copy the generated **username** and **password** — the password won't be shown again.
4. In your Subsonic client, configure the server:
   - **Server URL:** `http://<your-jellyfin>`
   - **Username / Password:** from step 3

To revoke a client's access, return to the device manager and click **Unlink**.

## Admin features

Admin settings are in **Dashboard → Plugins → Subfin** (the Jellyfin plugin config page).

### Last.fm

Enter a Last.fm API key to enable artist biographies and images in clients that request them (`getArtistInfo`, `getArtistInfo2`). Leave blank to skip that data.

### Sharing

Any user can create shareable links via their Subsonic client (`createShare`). Shares are accessible at `/subfin/share/<uid>` — no Jellyfin login required.

**Managing shares** — the device manager at `/subfin/` shows:
- Your own shares (all users)
- All shares across all users (Jellyfin admins only)

Admins can delete any share from that page. Non-admins can only delete their own.

### Library selection

Each user can choose which Jellyfin music libraries are visible through Subsonic clients. Open the device manager and use the **Library Selection** section. Deselecting all libraries shows everything (no restriction).

### Podcasts (Jellyfin 12.x)

Subfin serves podcasts to Subsonic clients through the podcast endpoints (`getPodcasts`,
`getNewestPodcasts`, `getPodcastEpisode`, `refreshPodcasts`). Subfin doesn't download feeds
itself; it serves a library that something else fills:

- **[JellyPodcast](https://github.com/StevanFreeborn/JellyPodcast)** (recommended): a Jellyfin
  plugin that subscribes to feeds and downloads episodes. Subfin reads its per-show
  `.podcast_state.json` for the feed URL and exact publish dates, and `refreshPodcasts` runs its
  refresh task.
- **Any other downloader** that writes files into the library. Subfin works from the library
  alone. When JellyPodcast isn't installed, `refreshPodcasts` rescans the podcast library so new
  downloads show up (at most once every 30 s). Otherwise Jellyfin's library monitor or scheduled
  scan picks them up.

Setup: create a **Books** library for the podcast folder, then choose it under **Podcast library**
in the plugin settings. Use a Books library rather than a Music library: Jellyfin keeps playback
positions for Books items, so episodes resume across Subsonic and Jellyfin clients.

Folder layout expected:

```
<podcast library>/
  <Show name>/            one folder per show = one podcast channel
    cover.jpg             show artwork (optional)
    <episode files>       one file per episode, directly inside the show folder
```

Publish dates come from the first available of:
1. JellyPodcast's state file.
2. A date in the file name: `2026-11-02 - Title.mp3`, `2026_11_02`, `2026.11.02` or `20261102`.
   The first date in the name is used, so put it at the start.
3. The file's modified time. That only works if the downloader sets it to the publish date, and
   copies keep it (`cp -p`, `rsync -t`).
4. The file's creation date as recorded by Jellyfin.

With another downloader, name files with a date prefix so episodes sort correctly. Episode show
notes come from the file's comment tag.

**Resuming across clients.** Positions are stored as Jellyfin resume points, through
`createBookmark`, `savePlayQueue` and `scrobble`. They show up in clients as bookmarks, the saved
play queue, and each episode's `bookmarkPosition`.
- **DSub2000** offers to resume when you start an episode.
- **Tempus** resumes from Home → *Continue listening*. Episodes started from the podcast screen
  play from the beginning.
- **Airsonic-Refix** resumes through its saved play queue.
