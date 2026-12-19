<!-- #claude -->
# Changelog

All versions target Jellyfin 12.4 (ABI `12.4.0.0`). Downloads (in [`releases_claude`](releases_claude) and in the Jellyfin catalog) are available for 1.0.0.0, 1.2.2.0, 1.2.3.0, 1.3.0.0, 1.3.1.0, 1.3.2.0, 1.4.0.0, 1.5.0.0 and 1.6.0.0 (1.1.x and 1.2.0–1.2.1 are lost); the source code in this repository is the current version.

## 1.6.0.0 – 2026-12-17
- Choose which series are analyzed: new "Series" list in the settings with the number of analyzed episodes. Unchecked series are skipped by the nightly run and by "Analyze all open titles now"; they are marked "series switched off" in the title list and left out of the progress count. New series are included automatically, and single episodes can still be analyzed by hand.
- Fast mode: two titles at once and a shorter pause between Shazam requests (setting, 1500 ms by default). Uses more CPU; Shazam may throttle. The progress shows both running titles.

## Unreleased
- Release-year check: a recognized song is dropped when Shazam reports a release year more than N years after the movie's or episode's own year (default 1), so a 2003 song can no longer end up in a 1999 film. Dropped samples show as grey dots on the timeline with the song's year in the tooltip. New settings "Drop songs that were released after the movie or episode" and "Tolerance in years". Unknown years never drop a song; songs added or edited by hand are not checked.
- MusicBrainz lookup (setting "Look up original year on MusicBrainz", on by default): before a song is dropped for being too new, the plugin asks MusicBrainz for its earliest release year (by ISRC if Shazam provides one, otherwise by artist and title) and keeps the song if that year fits. Shazam often reports the year of a compilation or re-release. Only songs that would be dropped are looked up, at most one request per second, and answers are cached in the plugin's data folder. Artist and title of those songs are sent to musicbrainz.org.
- Minimum song length (slider, off by default): hides songs that were heard for less than the chosen number of seconds, which removes most one-sample false positives such as sound effects and background snippets. It is a filter, not a deletion: songs come back when the slider is lowered, and it applies to already analyzed titles without re-analysis (descriptions are rewritten after saving). Songs added or edited by hand are never hidden. Saved MP3 files of hidden songs are removed from the music folder. A live preview next to the slider shows how many songs a value would hide.

## 1.5.0.0 – 2026-11-22
- Preview images from the movie above the timeline, so you see which scene is playing. Cut once with ffmpeg and cached; can be turned off ("Preview images").
- "Search on Spotify" and "Search on YouTube" next to the Apple Music link.

## 1.4.0.0 – 2026-11-22
- Interface in English, German, French, Spanish and Italian. The pages follow the user's Jellyfin language (or the browser's) and have a language picker; error messages come in the same language.
- New setting "Language of texts in Jellyfin" for the link in descriptions, the scheduled task, and folder names and comments of saved songs. Existing installations keep German.
- "Re-analyze all" (admins): queues every title for a new analysis; songs added or edited by hand are kept.
- "Remove from Jellyfin": deletes saved MP3s of one song or a whole title; the songs stay on the timeline.
- "Scene as MP3" now has the song's tags (title, artist, album, track, year, genre, scene) and the poster as cover. Before, players such as Apple Music showed the movie file's own title. Tags and chapters of the movie file are no longer copied into saved songs either.

## 1.3.2.0 – 2026-11-22
- "Now playing" pop-ups now reach every open Jellyfin Web tab or window of a browser. Jellyfin itself only sends messages to the most recently active connection, and all tabs of one browser share a session, so pop-ups often landed in the wrong tab.
- Pop-up timing uses only the player's own position reports. Jellyfin's per-second estimates were sometimes a second ahead.
- Clearer diagnostics when a browser hasn't re-reported pop-up support after a server restart; the status shows how many tabs are open.
- Builds from NuGet (`Jellyfin.Controller`/`Jellyfin.Model` 12.4) or offline from local assemblies.
- Plugin repository manifest for installing and updating through the Jellyfin catalog.

## 1.3.1.0 – 2026-11-22
- "Now playing" shows 🎵 in the text, because Jellyfin Web displays only the message text.
- Timing accurate to the second.
- Diagnostics: live status per device (title, app, position, pop-up support, current and next song), a "send test pop-up" button, and a log line for every pop-up.

## 1.3.0.0 – 2026-11-22
- "Now playing" pop-up while watching, switchable globally by admins and per user.
- Search across all titles by song or artist, plus statistics (top artists, songs used in the most titles).

## 1.2.3.0 – 2026-11-22
- Link "▶ anhören & bearbeiten" in every song list in the description opens the title on the Soundtracks page.
- Settings for the link and the public Jellyfin URL; `?item=<id>` deep links; page address with copy button in the dashboard.

## 1.2.2.0 – 2026-11-22
- Exclusion list for false matches (sound-effect libraries, cover factories), applied to already analyzed titles as well.
- Admin button to always exclude an artist. Manually edited songs are never removed.

## 1.2.1.0 – 2026-11-22
- Song list in the description is a proper Markdown list.
- Every timeline edit rewrites the description immediately.

## 1.2.0.0 – 2026-11-22
- Soundtracks page (`/SoundtrackFinder/App`) for all signed-in users, using their Jellyfin sign-in and library access.
- Users can edit and save songs; changes are recorded with their name; undo is protected against overwriting someone else's changes.

## 1.1.1.0 – 2026-11-22
- Playback streams until stopped; "follow" mode; dragging empty space scrolls; Space plays from the cursor.
- Saved songs appear in Jellyfin automatically (the music library is rescanned).

## 1.1.0.0 – 2026-11-22
- Timeline editor: move, resize, add, delete, rename, split and merge songs; music sections and Shazam samples shown; preview playback.
- Save songs to a Jellyfin music library as tagged MP3s with cover art.

## 1.0.0.0 – 2026-11-21
- First version: Shazam recognition in a nightly task, song list appended to the description, dashboard page with corrections, Apple Music link, scene as MP3.
