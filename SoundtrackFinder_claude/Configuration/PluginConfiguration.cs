// #claude
using System;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SoundtrackFinder.Configuration;

/// <summary>
/// Plugin settings.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the library ids to scan (empty = all movie/series libraries).</summary>
    public string[] LibraryIds { get; set; } = System.Array.Empty<string>();

    /// <summary>Gets or sets the ids (N format) of series whose episodes are not analyzed automatically.</summary>
    public string[] ExcludedSeriesIds { get; set; } = System.Array.Empty<string>();

    /// <summary>
    /// Gets or sets a value indicating whether the fast mode is on: shorter pause between Shazam
    /// requests (<see cref="FastRequestDelayMs"/>) and two titles analyzed at the same time.
    /// </summary>
    public bool FastMode { get; set; }

    /// <summary>Gets or sets the pause between two Shazam requests in fast mode (milliseconds).</summary>
    public int FastRequestDelayMs { get; set; } = 1500;

    /// <summary>Gets or sets the minimum distance between two Shazam snippets in seconds.</summary>
    public int SnippetSpacingSeconds { get; set; } = 25;

    /// <summary>Gets or sets the snippet length in seconds.</summary>
    public int SnippetLengthSeconds { get; set; } = 12;

    /// <summary>Gets or sets the pause between two Shazam requests in milliseconds.</summary>
    public int RequestDelayMs { get; set; } = 4000;

    /// <summary>Gets or sets the maximum number of Shazam requests per title.</summary>
    public int MaxRequestsPerItem { get; set; } = 250;

    /// <summary>Gets or sets the music detection sensitivity (1 = strict, 10 = everything is music).</summary>
    public int MusicSensitivity { get; set; } = 5;

    /// <summary>
    /// Gets or sets a value indicating whether recognized songs that were released after the movie or episode
    /// are dropped (a song from 2003 cannot be in a film from 1999).
    /// </summary>
    public bool CheckReleaseYear { get; set; } = true;

    /// <summary>Gets or sets how many years a song may be newer than the title before it is dropped.</summary>
    public int ReleaseYearToleranceYears { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether MusicBrainz is asked for the original release year of a song
    /// before it is dropped for being too new (Shazam often reports the year of a compilation or re-release).
    /// Sends artist and title of those songs to musicbrainz.org.
    /// </summary>
    public bool UseMusicBrainz { get; set; } = true;

    /// <summary>
    /// Gets or sets how many seconds a recognized song must be heard (first to last recognized sample) to be listed.
    /// Shorter songs are hidden, not deleted, so the setting can be changed back and forth.
    /// Songs the user added or edited are never hidden. 0 = off.
    /// </summary>
    public int MinSongSeconds { get; set; } = 0;

    /// <summary>Gets or sets a value indicating whether the song list is written into the overview.</summary>
    public bool WriteToOverview { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a link to the Soundtracks page is added under the song list.</summary>
    public bool OverviewLink { get; set; } = true;

    /// <summary>
    /// Gets or sets the public address of Jellyfin (for the link in the overview), e.g. https://jellyfin.example.com.
    /// Defaults to JELLYFIN_PublishedServerUrl; empty = relative link (works in the Jellyfin web app).
    /// </summary>
    public string PublicUrl { get; set; } = Environment.GetEnvironmentVariable("JELLYFIN_PublishedServerUrl") ?? string.Empty;

    /// <summary>Gets or sets a value indicating whether "Jetzt läuft" pop-ups are shown while watching (users can switch it off for themselves).</summary>
    public bool NowPlayingEnabled { get; set; } = true;

    /// <summary>Gets or sets how long a "Jetzt läuft" pop-up is shown (seconds).</summary>
    public int NowPlayingSeconds { get; set; } = 6;

    /// <summary>Gets or sets the maximum number of titles per nightly run (0 = unlimited).</summary>
    public int MaxItemsPerRun { get; set; } = 0;

    /// <summary>Gets or sets the folder (path inside the container) songs are saved to for a Jellyfin music library.</summary>
    public string MusicExportPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the fade in/out length of saved songs in seconds.</summary>
    public double ExportFadeSeconds { get; set; } = 1;

    /// <summary>Gets or sets the MP3 bitrate of saved songs.</summary>
    public int ExportBitrateKbps { get; set; } = 192;

    /// <summary>
    /// Gets or sets the exclusion list: recognized songs whose "artist – title" contains one of these
    /// texts (case-insensitive) are ignored, e.g. sound-effect libraries or cover factories.
    /// </summary>
    public string[] ExcludePatterns { get; set; } =
    {
        "Sound Ideas", "ASMR", "Sound Effects", "Soundeffekte", "White Noise", "Karaoke", "TV Theme Tune Factory"
    };

    /// <summary>Gets or sets the album artist tag of saved songs.</summary>
    public string ExportAlbumArtist { get; set; } = "Soundtracks";

    /// <summary>
    /// Gets or sets the language of texts written into Jellyfin (link in the description, scheduled task,
    /// folders/comments of saved songs): "de", "en", "fr", "es", "it", or empty = Jellyfin's server language.
    /// Null only in configurations saved by versions before 1.4 (they get "de", the language they used).
    /// </summary>
    public string? TextLanguage { get; set; }
}
