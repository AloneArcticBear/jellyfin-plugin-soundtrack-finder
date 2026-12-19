// #claude
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SoundtrackFinder.Services;

/// <summary>
/// Looks up the original release year of a song on MusicBrainz (https://musicbrainz.org/doc/MusicBrainz_API).
/// Shazam often reports the year of a compilation or remaster, MusicBrainz knows the earliest release.
/// Requests are throttled to one per second as MusicBrainz requires, and answers are cached on disk.
/// </summary>
public sealed class MusicBrainzClient
{
    private const string Endpoint = "https://musicbrainz.org/ws/2/recording";
    private const string ContactUrl = "https://github.com/AloneArcticBear/jellyfin-plugin-soundtrack-finder";

    // a title/artist search result must score at least this much (0-100) to count
    private const int MinScore = 90;

    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(1100);
    private static readonly TimeSpan NotFoundTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);

    private static readonly Regex IsrcPattern = new(
        @"^[A-Z]{2}[A-Z0-9]{3}\d{7}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingYear = new(
        @"^\s*(\d{4})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // "(Remastered 2009)", "[Live]"
    private static readonly Regex Brackets = new(
        @"\([^)]*\)|\[[^\]]*\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // " - Remastered 2011", " - Single Version" (only when the tail looks like a version note)
    private static readonly Regex VersionTail = new(
        @"\s[-–—]\s.*(remaster|version|mix|edit|live|mono|stereo|single|radio|demo|take).*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Spaces = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string UserAgent = BuildUserAgent();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<MusicBrainzClient> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cacheLock = new();
    private readonly ConcurrentDictionary<string, DateTime> _failedUntil = new();
    private DateTime _nextAllowed = DateTime.MinValue;
    private Dictionary<string, CacheEntry>? _cache;

    /// <summary>Initializes a new instance of the <see cref="MusicBrainzClient"/> class.</summary>
    /// <param name="httpClientFactory">Http client factory.</param>
    /// <param name="logger">Logger.</param>
    public MusicBrainzClient(IHttpClientFactory httpClientFactory, ILogger<MusicBrainzClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static string CachePath
    {
        get
        {
            var dir = Plugin.Instance?.DataFolderPath ?? Path.GetTempPath();
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "soundtrackfinder_musicbrainz.json");
        }
    }

    /// <summary>
    /// Finds the earliest release year MusicBrainz knows for the song. Never throws (except when cancelled):
    /// a failed lookup returns null, so callers simply keep Shazam's year.
    /// </summary>
    /// <param name="match">The Shazam match (its track key is the cache key).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The year, or null if MusicBrainz doesn't know the song or couldn't be reached.</returns>
    internal async Task<int?> GetOriginalYearAsync(ShazamMatch match, CancellationToken ct)
    {
        var key = match.Key;
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (TryGetCached(key, out var cached))
        {
            return cached;
        }

        if (_failedUntil.TryGetValue(key, out var until) && until > DateTime.UtcNow)
        {
            return null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCached(key, out cached))
            {
                return cached;
            }

            var (ok, year) = await LookupAsync(match, ct).ConfigureAwait(false);
            if (!ok)
            {
                _failedUntil[key] = DateTime.UtcNow + FailureCooldown;
                return null;
            }

            StoreCached(key, year);
            return year;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MusicBrainz-Abfrage fehlgeschlagen");
            _failedUntil[key] = DateTime.UtcNow + FailureCooldown;
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string BuildUserAgent()
    {
        var v = typeof(MusicBrainzClient).Assembly.GetName().Version;
        var version = v == null ? "1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        return $"JellyfinSoundtrackFinder/{version} ( {ContactUrl} )";
    }

    // ---------- lookup ----------

    private async Task<(bool Ok, int? Year)> LookupAsync(ShazamMatch match, CancellationToken ct)
    {
        // 1. ISRC identifies one recording exactly (when Shazam provides it)
        var isrc = NormalizeIsrc(match.Isrc);
        if (isrc != null)
        {
            var byIsrc = await SearchAsync("isrc:" + isrc, 10, ct).ConfigureAwait(false);
            if (byIsrc == null)
            {
                return (false, null);
            }

            var year = Earliest(byIsrc);
            if (year.HasValue)
            {
                return (true, year);
            }
        }

        // 2. otherwise search by title and artist and only trust results that really are the same song
        var title = StripDecorations(match.Title);
        var artist = StripDecorations(match.Artist);
        if (title.Length == 0 || artist.Length == 0)
        {
            return (true, null);
        }

        var query = $"recording:\"{EscapePhrase(title)}\" AND artist:\"{EscapePhrase(artist)}\"";
        var found = await SearchAsync(query, 25, ct).ConfigureAwait(false);
        if (found == null)
        {
            return (false, null);
        }

        var normTitle = Normalize(match.Title);
        var artistTokens = Tokens(Normalize(match.Artist));
        var best = Earliest(found.Where(r =>
            r.Score >= MinScore
            && Normalize(r.Title) == normTitle
            && ArtistsMatch(artistTokens, Tokens(Normalize(r.Artist)))));
        return (true, best);
    }

    /// <summary>Runs one search. Returns null if MusicBrainz couldn't be reached or answered with an error.</summary>
    private async Task<List<Recording>?> SearchAsync(string query, int limit, CancellationToken ct)
    {
        var url = $"{Endpoint}?query={Uri.EscapeDataString(query)}&fmt=json&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var wait = _nextAllowed - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            _nextAllowed = DateTime.UtcNow + MinInterval;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");

                var client = _httpClientFactory.CreateClient("SoundtrackFinder");
                client.Timeout = TimeSpan.FromSeconds(20);
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.ServiceUnavailable || resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // MusicBrainz answers 503 while we are over the rate limit: back off
                    var backoff = TimeSpan.FromSeconds(10 * (attempt + 1));
                    _logger.LogWarning("MusicBrainz antwortet {Status}, warte {Seconds}s", (int)resp.StatusCode, backoff.TotalSeconds);
                    _nextAllowed = DateTime.UtcNow + backoff;
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("MusicBrainz-Fehler {Status}", (int)resp.StatusCode);
                    return null;
                }

                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return ParseRecordings(json);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "MusicBrainz nicht erreichbar");
                return null;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("MusicBrainz antwortet nicht (Zeitüberschreitung)");
                return null;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "MusicBrainz-Antwort nicht lesbar");
                return null;
            }
        }

        return null;
    }

    private static List<Recording> ParseRecordings(string json)
    {
        var list = new List<Recording>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("recordings", out var recs) || recs.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var r in recs.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            int score = 0;
            if (r.TryGetProperty("score", out var scoreEl))
            {
                // the search API sends the score as a string ("100"); accept a number too
                if (scoreEl.ValueKind == JsonValueKind.Number)
                {
                    scoreEl.TryGetInt32(out score);
                }
                else if (scoreEl.ValueKind == JsonValueKind.String)
                {
                    int.TryParse(scoreEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out score);
                }
            }

            var credit = new StringBuilder();
            if (r.TryGetProperty("artist-credit", out var ac) && ac.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in ac.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = Str(c, "name");
                    if (name == null && c.TryGetProperty("artist", out var artistEl) && artistEl.ValueKind == JsonValueKind.Object)
                    {
                        name = Str(artistEl, "name");
                    }

                    credit.Append(name).Append(Str(c, "joinphrase"));
                }
            }

            list.Add(new Recording(Str(r, "title") ?? string.Empty, credit.ToString(), score, ParseYear(Str(r, "first-release-date"))));
        }

        return list;
    }

    private static string? Str(JsonElement el, string property)
        => el.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // first-release-date is "1999", "1999-05" or "1999-05-12" (or empty)
    private static int? ParseYear(string? date)
    {
        var m = LeadingYear.Match(date ?? string.Empty);
        if (!m.Success)
        {
            return null;
        }

        var y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return y is >= 1850 and <= 2200 ? y : null;
    }

    private static int? Earliest(IEnumerable<Recording> recordings)
    {
        int? best = null;
        foreach (var r in recordings)
        {
            if (r.Year.HasValue && (best == null || r.Year.Value < best.Value))
            {
                best = r.Year;
            }
        }

        return best;
    }

    // ---------- matching helpers ----------

    private static string? NormalizeIsrc(string? isrc)
    {
        var s = (isrc ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        return IsrcPattern.IsMatch(s) ? s : null;
    }

    private static string EscapePhrase(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>Removes "(Remastered 2009)", "[Live]" and " - Single Version" style notes.</summary>
    private static string StripDecorations(string? text)
    {
        var s = Brackets.Replace(text ?? string.Empty, " ");
        s = VersionTail.Replace(s, " ");
        return Spaces.Replace(s, " ").Trim();
    }

    /// <summary>Lower-case, without accents and punctuation, decorations removed.</summary>
    private static string Normalize(string? text)
    {
        var stripped = StripDecorations(text);
        if (stripped.Length == 0)
        {
            return string.Empty;
        }

        var decomposed = stripped.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }

        return Spaces.Replace(sb.ToString(), " ").Trim();
    }

    private static HashSet<string> Tokens(string normalized)
        => normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    // "the beatles" matches "beatles", "queen" matches "queen david bowie", "al" does not match "alan jackson"
    private static bool ArtistsMatch(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        return a.Count <= b.Count ? a.IsSubsetOf(b) : b.IsSubsetOf(a);
    }

    // ---------- cache ----------

    private bool TryGetCached(string key, out int? year)
    {
        lock (_cacheLock)
        {
            if (LoadCache().TryGetValue(key, out var e)
                && (e.Year.HasValue || DateTime.UtcNow - e.CheckedAt < NotFoundTtl))
            {
                year = e.Year;
                return true;
            }
        }

        year = null;
        return false;
    }

    private void StoreCached(string key, int? year)
    {
        lock (_cacheLock)
        {
            var cache = LoadCache();
            cache[key] = new CacheEntry { Year = year, CheckedAt = DateTime.UtcNow };
            try
            {
                var tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cache));
                File.Move(tmp, CachePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "MusicBrainz-Zwischenspeicher konnte nicht gespeichert werden");
            }
        }
    }

    // callers hold _cacheLock
    private Dictionary<string, CacheEntry> LoadCache()
    {
        if (_cache != null)
        {
            return _cache;
        }

        try
        {
            if (File.Exists(CachePath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(CachePath));
                if (loaded != null)
                {
                    _cache = new Dictionary<string, CacheEntry>(loaded, StringComparer.Ordinal);
                    return _cache;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "MusicBrainz-Zwischenspeicher ist unlesbar und wird neu angelegt");
        }

        _cache = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        return _cache;
    }

    /// <summary>One cached answer.</summary>
    public class CacheEntry
    {
        /// <summary>Gets or sets the earliest release year (null = MusicBrainz doesn't know the song).</summary>
        public int? Year { get; set; }

        /// <summary>Gets or sets when the answer was fetched ("not found" answers expire after 30 days).</summary>
        public DateTime CheckedAt { get; set; }
    }

    private sealed record Recording(string Title, string Artist, int Score, int? Year);
}
