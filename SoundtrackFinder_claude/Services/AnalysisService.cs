// #claude
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SoundtrackFinder.Services;

/// <summary>
/// Runs analyses (nightly task and manual queue) and keeps the overview in sync.
/// </summary>
public sealed class AnalysisService : IHostedService, IDisposable
{
    /// <summary>Header line of the block in the overview.</summary>
    public const string Marker = "🎵 Songs";

    // header line of the block: "🎵 Songs" (since 1.2.1) or "🎵 Songs:" (1.0 – 1.2), at the start of a line
    private static readonly Regex BlockStart = new(@"(?<=^|\n)🎵 Songs(:|[ \t]*(\r?\n|$))", RegexOptions.Compiled);

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IApplicationPaths _paths;
    private readonly ShazamClient _shazam;
    private readonly MusicBrainzClient _musicBrainz;
    private readonly ResultStore _store;
    private readonly MusicExporter _exporter;
    private readonly ILogger<AnalysisService> _logger;

    // at most two analyses at once (fast mode); outside fast mode they also need the exclusive lock
    private const int MaxParallel = 2;
    private readonly SemaphoreSlim _runLock = new(MaxParallel, MaxParallel);
    private readonly SemaphoreSlim _exclusiveLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, RunInfo> _running = new();
    private readonly SemaphoreSlim _maintenanceLock = new(1, 1);
    private readonly ConcurrentQueue<Guid> _queue = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly ConcurrentDictionary<Guid, byte> _selfUpdates = new();
    private CancellationTokenSource _stopCts = new();
    private CancellationTokenSource? _workerCts;
    private Task[] _workers = Array.Empty<Task>();

    /// <summary>Initializes a new instance of the <see cref="AnalysisService"/> class.</summary>
    public AnalysisService(ILibraryManager libraryManager, IMediaEncoder mediaEncoder, IApplicationPaths paths, ShazamClient shazam, MusicBrainzClient musicBrainz, ResultStore store, MusicExporter exporter, ILogger<AnalysisService> logger, IServerConfigurationManager? serverConfig = null)
    {
        if (serverConfig != null)
        {
            Loc.ServerCulture = () => serverConfig.Configuration.UICulture;
        }

        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _paths = paths;
        _shazam = shazam;
        _musicBrainz = musicBrainz;
        _store = store;
        _exporter = exporter;
        _logger = logger;
    }

    /// <summary>Gets the name(s) of the title(s) currently analyzed (two in fast mode, joined with " + ").</summary>
    public string? CurrentItem
    {
        get
        {
            var runs = Runs();
            return runs.Count == 0 ? null : string.Join(" + ", runs.Select(r => r.Name));
        }
    }

    /// <summary>Gets the current phase of the oldest running analysis (text key: phase.idle / phase.music / phase.shazam).</summary>
    public string Phase => Runs().FirstOrDefault()?.Phase ?? "phase.idle";

    /// <summary>Gets the number of Shazam samples of the oldest running analysis (for phase.shazam).</summary>
    public int PhaseCount => Runs().FirstOrDefault()?.PhaseCount ?? 0;

    /// <summary>Gets the progress of the running analyses (0..1, average if two run at once).</summary>
    public double CurrentProgress
    {
        get
        {
            var runs = Runs();
            return runs.Count == 0 ? 0 : runs.Average(r => r.Progress);
        }
    }

    /// <summary>Gets the running analyses, oldest first.</summary>
    public IReadOnlyList<RunInfo> Runs() => _running.Values.OrderBy(r => r.Started).ToList();

    /// <summary>Gets a value indicating whether the nightly task is running.</summary>
    public bool TaskRunning { get; private set; }

    /// <summary>Gets the number of queued manual analyses.</summary>
    public int QueueLength => _queue.Count;

    /// <summary>Gets the ffmpeg path.</summary>
    public string FfmpegPath => _mediaEncoder.EncoderPath;

    /// <summary>Gets the temp path.</summary>
    public string TempPath => _paths.TempDirectory;

    /// <summary>Gets the folder for cached preview images (Jellyfin's cache folder).</summary>
    public string ThumbCachePath => System.IO.Path.Combine(string.IsNullOrEmpty(_paths.CachePath) ? _paths.TempDirectory : _paths.CachePath, "soundtrackfinder-thumbs");

    private static Configuration.PluginConfiguration Config => Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();

    /// <summary>Returns all eligible movies/episodes of the configured libraries (only those the user may see, if given).</summary>
    /// <param name="user">User whose library access and parental control apply (null = everything).</param>
    public IReadOnlyList<BaseItem> GetEligibleItems(Jellyfin.Database.Implementations.Entities.User? user = null)
    {
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            IsVirtualItem = false,
            Recursive = true
        };
        var ids = Config.LibraryIds.Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
        if (ids.Length > 0)
        {
            query.AncestorIds = ids;
        }

        return _libraryManager.GetItemList(query).Where(i => !string.IsNullOrEmpty(i.Path)).ToList();
    }

    /// <summary>Ids of the series switched off in the settings.</summary>
    private static HashSet<Guid> ExcludedSeries()
        => (Config.ExcludedSeriesIds ?? Array.Empty<string>())
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToHashSet();

    /// <summary>Gets a value indicating whether an item belongs to a series that is not analyzed automatically.</summary>
    public static bool IsSkipped(BaseItem item) => IsSkipped(item, ExcludedSeries());

    private static bool IsSkipped(BaseItem item, HashSet<Guid> excluded)
        => excluded.Count > 0 && item is Episode ep && excluded.Contains(ep.SeriesId);

    /// <summary>Eligible items minus the episodes of switched-off series (what the nightly task and "analyze all" work on).</summary>
    public IReadOnlyList<BaseItem> GetAnalyzableItems()
    {
        var excluded = ExcludedSeries();
        return GetEligibleItems().Where(i => !IsSkipped(i, excluded)).ToList();
    }

    /// <summary>All series with eligible episodes, for the settings (name, episode count, analyzed, switched off).</summary>
    public IReadOnlyList<SeriesInfo> GetSeries()
    {
        var excluded = ExcludedSeries();
        var analyzed = _store.All().Where(r => r.Analyzed).Select(r => r.ItemId).ToHashSet();
        return GetEligibleItems()
            .OfType<Episode>()
            .Where(e => e.SeriesId != Guid.Empty)
            .GroupBy(e => e.SeriesId)
            .Select(g => new SeriesInfo
            {
                Id = g.Key,
                Name = g.First().SeriesName ?? g.Key.ToString("N", System.Globalization.CultureInfo.InvariantCulture),
                Episodes = g.Count(),
                Analyzed = g.Count(e => analyzed.Contains(e.Id)),
                Excluded = excluded.Contains(g.Key)
            })
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Gets a display name for an item.</summary>
    public static string DisplayName(BaseItem item)
    {
        if (item is Episode ep)
        {
            return $"{ep.SeriesName} S{ep.ParentIndexNumber ?? 0:00}E{ep.IndexNumber ?? 0:00} – {ep.Name}";
        }

        return item.ProductionYear.HasValue ? $"{item.Name} ({item.ProductionYear})" : item.Name;
    }

    /// <summary>Queues all eligible titles for a new analysis (manual songs are kept); returns how many were queued.</summary>
    public int EnqueueAll(bool includeAnalyzed)
    {
        var done = includeAnalyzed ? new HashSet<Guid>() : _store.All().Where(r => r.Analyzed).Select(r => r.ItemId).ToHashSet();
        var queued = _queue.ToHashSet();
        int n = 0;
        foreach (var i in GetAnalyzableItems().Where(i => !done.Contains(i.Id)))
        {
            if (queued.Add(i.Id))
            {
                _queue.Enqueue(i.Id);
                _queueSignal.Release();
                n++;
            }
        }

        if (includeAnalyzed && n > 0)
        {
            _logger.LogInformation("Soundtrack Finder: {Count} Titel werden neu analysiert", n);
        }

        return n;
    }

    /// <summary>Queues a manual analysis.</summary>
    public void Enqueue(Guid id)
    {
        if (!_queue.Contains(id))
        {
            _queue.Enqueue(id);
            _queueSignal.Release();
        }
    }

    /// <summary>Stops the running analysis and clears the queue.</summary>
    public void StopAll()
    {
        while (_queue.TryDequeue(out _))
        {
        }

        var old = _stopCts;
        _stopCts = new CancellationTokenSource();
        old.Cancel();
        old.Dispose();
    }

    /// <summary>Nightly task body.</summary>
    public async Task RunScheduledAsync(IProgress<double> progress, CancellationToken ct)
    {
        var done = _store.All().Where(r => r.Analyzed).Select(r => r.ItemId).ToHashSet();
        var todo = GetAnalyzableItems().Where(i => !done.Contains(i.Id)).ToList();
        if (Config.MaxItemsPerRun > 0)
        {
            todo = todo.Take(Config.MaxItemsPerRun).ToList();
        }

        TaskRunning = true;
        int finished = 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        try
        {
            // fast mode: two titles at once (AnalyzeAsync limits the total to two, queue included)
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Config.FastMode ? MaxParallel : 1,
                CancellationToken = linked.Token
            };
            await Parallel.ForEachAsync(todo, options, async (item, token) =>
            {
                await AnalyzeAsync(item, token).ConfigureAwait(false);
                progress.Report(100.0 * Interlocked.Increment(ref finished) / todo.Count);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // stopped by user
        }
        finally
        {
            TaskRunning = false;
        }
    }

    /// <summary>Analyzes one item (exclusive).</summary>
    public async Task AnalyzeAsync(BaseItem item, CancellationToken ct)
    {
        var cfg = Config;
        bool exclusive = false;
        await _runLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!cfg.FastMode)
            {
                await _exclusiveLock.WaitAsync(ct).ConfigureAwait(false);
                exclusive = true;
            }
        }
        catch
        {
            _runLock.Release();
            throw;
        }

        // the same title twice at once (nightly task + queue) would write the same result twice
        var run = new RunInfo { Name = DisplayName(item), Phase = "phase.music" };
        if (!_running.TryAdd(item.Id, run))
        {
            if (exclusive)
            {
                _exclusiveLock.Release();
            }

            _runLock.Release();
            return;
        }

        var sw = Stopwatch.StartNew();
        int requests = 0;
        int delayMs = cfg.FastMode ? Math.Clamp(cfg.FastRequestDelayMs, 500, Math.Max(500, cfg.RequestDelayMs)) : cfg.RequestDelayMs;
        try
        {
            _logger.LogInformation("Soundtrack Finder analysiert {Name}{Fast}", run.Name, cfg.FastMode ? " (Schnell-Modus)" : string.Empty);

            double duration = item.RunTimeTicks.HasValue ? TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalSeconds : 0;
            int len = Math.Clamp(cfg.SnippetLengthSeconds, 4, 14);
            var scan = await AudioScanner.ScanAsync(
                FfmpegPath, item.Path, len, Math.Max(5, cfg.SnippetSpacingSeconds), cfg.MusicSensitivity, duration, p => run.Progress = p * 0.4, ct).ConfigureAwait(false);
            var snippets = scan.Snippets;

            // too many candidates -> take an even subset
            if (cfg.MaxRequestsPerItem > 0 && snippets.Count > cfg.MaxRequestsPerItem)
            {
                double step = (double)snippets.Count / cfg.MaxRequestsPerItem;
                snippets = Enumerable.Range(0, cfg.MaxRequestsPerItem).Select(i => snippets[(int)(i * step)]).ToList();
            }

            run.PhaseCount = snippets.Count;
            run.Phase = "phase.shazam";
            var hits = new List<(double Time, ShazamMatch Match)>();
            var snippetInfos = new List<SnippetInfo>();
            int? mediaYear = cfg.CheckReleaseYear ? GetMediaYear(item) : null;
            var rejectedKeys = new HashSet<string>();
            var correctedKeys = new HashSet<string>();
            for (int i = 0; i < snippets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var m = await _shazam.RecognizeAsync(snippets[i].SignatureUri, snippets[i].SampleMs, delayMs, ct).ConfigureAwait(false);
                    requests++;
                    bool excluded = m != null && IsExcluded(m.Artist, m.Title);
                    int? songYear = m?.ReleaseYear;
                    int? shazamYear = null;
                    bool yearRejected = m != null && !excluded && IsReleasedAfter(songYear, mediaYear, cfg.ReleaseYearToleranceYears);
                    if (yearRejected && cfg.UseMusicBrainz && m != null)
                    {
                        // Shazam often reports a compilation's or re-release's year: ask MusicBrainz for the earliest release.
                        // It can only lower the year, so it can rescue a song but never get one dropped.
                        var mbYear = await _musicBrainz.GetOriginalYearAsync(m, ct).ConfigureAwait(false);
                        if (mbYear.HasValue && songYear.HasValue && mbYear.Value < songYear.Value)
                        {
                            shazamYear = songYear;
                            songYear = mbYear;
                            yearRejected = IsReleasedAfter(songYear, mediaYear, cfg.ReleaseYearToleranceYears);
                            if (correctedKeys.Add(m.Key))
                            {
                                _logger.LogInformation(
                                    "Soundtrack Finder: \"{Song}\": Shazam nannte {ShazamYear}, MusicBrainz kennt {MusicBrainzYear}",
                                    m.Artist + " – " + m.Title,
                                    shazamYear,
                                    songYear);
                            }
                        }
                    }

                    snippetInfos.Add(new SnippetInfo
                    {
                        Start = snippets[i].StartSeconds,
                        Matched = m != null,
                        Excluded = excluded,
                        ReleaseYear = songYear,
                        ShazamYear = shazamYear,
                        YearRejected = yearRejected,
                        Label = m == null ? null : (string.IsNullOrEmpty(m.Artist) ? m.Title : m.Artist + " – " + m.Title)
                    });
                    if (yearRejected && m != null && rejectedKeys.Add(m.Key))
                    {
                        _logger.LogInformation(
                            "Soundtrack Finder: \"{Song}\" ({SongYear}) verworfen – erschien nach {Name} ({MediaYear})",
                            m.Artist + " – " + m.Title,
                            songYear,
                            CurrentItem,
                            mediaYear);
                    }

                    if (m != null && !excluded && !yearRejected)
                    {
                        hits.Add((snippets[i].StartSeconds, m));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Shazam-Anfrage fehlgeschlagen");
                }

                run.Progress = 0.4 + (0.6 * (i + 1) / Math.Max(1, snippets.Count));
            }

            var auto = MergeHits(hits, len, Math.Max(5, cfg.SnippetSpacingSeconds));
            var orphanFiles = new List<string>();
            var result = _store.Update(item.Id, r =>
            {
                r.Name = DisplayName(item);
                r.Analyzed = true;
                r.AnalyzedAt = DateTime.UtcNow;
                r.AnalysisSeconds = sw.Elapsed.TotalSeconds;
                r.Requests = requests;
                r.Error = null;
                r.MusicSegments = scan.Segments;
                r.Snippets = snippetInfos;

                var keep = r.Songs.Where(s => s.Manual).ToList();
                var oldAuto = r.Songs.Where(s => !s.Manual).ToList();
                foreach (var a in auto)
                {
                    // never override what the user corrected or deleted at that position
                    if (keep.Any(m => Overlaps(m, a) && (m.Key == a.Key || (!m.Deleted && OverlapRatio(a, m) >= 0.5))))
                    {
                        continue;
                    }

                    // keep id + export state of the same song found before (stable ids for the UI, no orphaned files)
                    var prev = oldAuto.FirstOrDefault(o => o.Key == a.Key && Overlaps(o, a));
                    if (prev != null)
                    {
                        oldAuto.Remove(prev);
                        a.Id = prev.Id;
                        a.ExportedPath = prev.ExportedPath;
                        a.ExportedSignature = prev.ExportedSignature;
                    }

                    keep.Add(a);
                }

                orphanFiles.AddRange(oldAuto.Where(o => !string.IsNullOrEmpty(o.ExportedPath)).Select(o => o.ExportedPath!));
                r.Songs = keep;
            });

            foreach (var f in orphanFiles)
            {
                _exporter.DeleteFile(f);
            }

            await ApplyOverviewAsync(item, result, ct).ConfigureAwait(false);
            _logger.LogInformation("Soundtrack Finder: {Name} fertig, {Count} Songs", run.Name, result.VisibleSongs.Count());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Soundtrack Finder: Fehler bei {Name}", item.Name);
            _store.Update(item.Id, r =>
            {
                r.Name = DisplayName(item);
                r.Analyzed = true;
                r.AnalyzedAt = DateTime.UtcNow;
                r.Error = ex.Message;
                r.Requests = requests;
            });
        }
        finally
        {
            _running.TryRemove(item.Id, out _);
            if (exclusive)
            {
                _exclusiveLock.Release();
            }

            _runLock.Release();
        }
    }

    /// <summary>Gets the year the movie or episode came out (premiere date first, production year as fallback), or null if unknown.</summary>
    /// <param name="item">Movie or episode.</param>
    public static int? GetMediaYear(BaseItem item)
    {
        int? year = item.PremiereDate?.Year ?? item.ProductionYear;
        return year is >= 1850 ? year : null;
    }

    /// <summary>
    /// Checks whether a song came out too long after the title to be part of it. Unknown years never reject.
    /// </summary>
    /// <param name="songYear">Release year Shazam reported.</param>
    /// <param name="mediaYear">Year of the movie or episode.</param>
    /// <param name="toleranceYears">How many years newer the song may be.</param>
    public static bool IsReleasedAfter(int? songYear, int? mediaYear, int toleranceYears)
        => songYear.HasValue && mediaYear.HasValue && songYear.Value > mediaYear.Value + Math.Max(0, toleranceYears);

    private static bool Overlaps(SongEntry a, SongEntry b)
        => a.StartSeconds < b.EndSeconds && b.StartSeconds < a.EndSeconds;

    private static double OverlapRatio(SongEntry a, SongEntry b)
    {
        double len = Math.Max(1, a.EndSeconds - a.StartSeconds);
        double ov = Math.Min(a.EndSeconds, b.EndSeconds) - Math.Max(a.StartSeconds, b.StartSeconds);
        return Math.Max(0, ov) / len;
    }

    private static List<SongEntry> MergeHits(List<(double Time, ShazamMatch Match)> hits, int len, int spacing)
    {
        var result = new List<SongEntry>();
        var open = new Dictionary<string, SongEntry>();
        foreach (var (time, m) in hits.OrderBy(h => h.Time))
        {
            if (open.TryGetValue(m.Key, out var e) && time <= e.EndSeconds + (spacing * 3))
            {
                e.EndSeconds = time + len;
                e.Hits++;
                continue;
            }

            e = new SongEntry
            {
                Key = m.Key,
                Artist = m.Artist,
                Title = m.Title,
                AppleMusicUrl = m.AppleMusicUrl,
                ShazamUrl = m.ShazamUrl,
                StartSeconds = time,
                EndSeconds = time + len,
                Hits = 1
            };
            open[m.Key] = e;
            result.Add(e);
        }

        return result;
    }

    /// <summary>
    /// Builds the song block for the overview. Jellyfin's web client renders the overview as Markdown,
    /// so the songs are a Markdown list (one song per line there); in plain-text clients like Streamyfin
    /// the same text is a readable list. Repeats of the same song directly after each other share a line.
    /// </summary>
    public static string BuildBlock(ItemResult r)
    {
        var songs = r.VisibleSongs.ToList();
        if (songs.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<(List<double> Times, string Name)>();
        foreach (var s in songs)
        {
            var name = CleanForOverview(string.IsNullOrWhiteSpace(s.Artist) ? s.Title : s.Artist + " – " + s.Title);
            if (lines.Count > 0 && lines[^1].Name == name)
            {
                lines[^1].Times.Add(s.StartSeconds);
            }
            else
            {
                lines.Add((new List<double> { s.StartSeconds }, name));
            }
        }

        var sb = new StringBuilder();
        sb.Append(Marker);
        if (Config.OverviewLink)
        {
            // right under the heading: Jellyfin-Web only shows the first 6 lines of a description before "Mehr".
            // Opens exactly this title on the Soundtracks page (new tab); rendered as "🎵 Songs ▶ anhören & bearbeiten".
            sb.Append("\n[").Append(Loc.T("srv.overviewLink")).Append("](").Append(AppUrl(r.ItemId)).Append(')');
        }

        sb.Append('\n');
        foreach (var (times, name) in lines)
        {
            sb.Append("\n- ").Append(string.Join(", ", times.Select(AudioScanner.FormatTime))).Append(" · ").Append(name);
        }

        return sb.ToString();
    }

    /// <summary>Address of the Soundtracks page, optionally opening one title.</summary>
    public static string AppUrl(Guid? itemId = null)
    {
        var baseUrl = (Config.PublicUrl ?? string.Empty).Trim().TrimEnd('/');
        var url = baseUrl + "/SoundtrackFinder/App";
        return itemId.HasValue ? url + "?item=" + itemId.Value.ToString("N", System.Globalization.CultureInfo.InvariantCulture) : url;
    }

    private static string CleanForOverview(string text)
    {
        // one line, and no characters the web client would read as HTML
        var t = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
        return t.Replace('<', '‹').Replace('>', '›');
    }

    /// <summary>Removes an existing song block (current or 1.0/1.1 format) from an overview.</summary>
    public static string StripBlock(string? overview)
    {
        if (string.IsNullOrEmpty(overview))
        {
            return string.Empty;
        }

        var m = BlockStart.Match(overview);
        return m.Success ? overview[..m.Index].TrimEnd() : overview;
    }

    /// <summary>Writes (or removes) the block into the item's overview.</summary>
    public async Task ApplyOverviewAsync(BaseItem item, ItemResult? r, CancellationToken ct)
    {
        string baseText = StripBlock(item.Overview);
        string block = r != null && Config.WriteToOverview ? BuildBlock(r) : string.Empty;
        string newText = string.IsNullOrEmpty(block) ? baseText : (string.IsNullOrEmpty(baseText) ? block : baseText + "\n\n" + block);
        if (string.Equals(newText, item.Overview ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        item.Overview = newText;
        _selfUpdates[item.Id] = 0;
        try
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = Task.Delay(5000, CancellationToken.None).ContinueWith(_ => _selfUpdates.TryRemove(item.Id, out byte _), TaskScheduler.Default);
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        var item = e.Item;
        if (item == null || _selfUpdates.ContainsKey(item.Id) || !Config.WriteToOverview)
        {
            return;
        }

        var r = _store.Get(item.Id);
        if (r == null || !r.VisibleSongs.Any())
        {
            return;
        }

        if (item.Overview != null && item.Overview.Contains(BuildBlock(r), StringComparison.Ordinal))
        {
            return;
        }

        // metadata refresh replaced the overview -> put the block back
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000).ConfigureAwait(false);
                var fresh = _libraryManager.GetItemById(item.Id) ?? item;
                await ApplyOverviewAsync(fresh, r, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Songliste konnte nicht wieder eingefügt werden");
            }
        });
    }

    /// <summary>Checks a song against the exclusion list (case-insensitive part of "artist – title").</summary>
    public static bool IsExcluded(string? artist, string? title)
    {
        var text = (artist ?? string.Empty) + " – " + (title ?? string.Empty);
        foreach (var raw in Config.ExcludePatterns ?? Array.Empty<string>())
        {
            var p = raw?.Trim();
            if (!string.IsNullOrEmpty(p) && !p.StartsWith('#') && text.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes automatically recognized songs that match the exclusion list from all titles
    /// (songs the user added or edited are kept), deletes their saved files and updates the overviews.
    /// </summary>
    /// <returns>Number of removed songs.</returns>
    public async Task<int> ApplyExclusionsAsync(CancellationToken ct)
    {
        await _maintenanceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int removed = 0;
            foreach (var r in _store.All())
            {
                var hit = r.Songs.Where(s => !s.Manual && !s.Deleted && IsExcluded(s.Artist, s.Title)).Select(s => s.Id).ToHashSet();
                var snippetHit = r.Snippets.Any(x => x.Matched && !x.Excluded && x.Label != null && IsExcluded(x.Label, null));
                if (hit.Count == 0 && !snippetHit)
                {
                    continue;
                }

                var files = new List<string>();
                var updated = _store.Update(r.ItemId, x =>
                {
                    foreach (var s in x.Songs.Where(s => hit.Contains(s.Id) && !s.Manual).ToList())
                    {
                        if (!string.IsNullOrEmpty(s.ExportedPath))
                        {
                            files.Add(s.ExportedPath);
                        }

                        x.Songs.Remove(s);
                    }

                    foreach (var sn in x.Snippets.Where(sn => sn.Matched && sn.Label != null))
                    {
                        sn.Excluded = IsExcluded(sn.Label, null);
                    }
                });
                removed += hit.Count;
                files.ForEach(f => _exporter.DeleteFile(f));

                var item = _libraryManager.GetItemById(r.ItemId);
                if (item != null && hit.Count > 0)
                {
                    await ApplyOverviewAsync(item, updated, ct).ConfigureAwait(false);
                }
            }

            if (removed > 0)
            {
                _logger.LogInformation("Soundtrack Finder: {Count} Songs wegen der Ausschlussliste entfernt", removed);
            }

            return removed;
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }

    /// <summary>
    /// Deletes the saved MP3 files of songs that the minimum song length now hides, so they don't stay in the
    /// music folder. The songs themselves are kept; after lowering the setting they can be saved again.
    /// </summary>
    /// <returns>Number of removed files.</returns>
    private async Task<int> RemoveHiddenExportsAsync(CancellationToken ct)
    {
        await _maintenanceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int removed = 0;
            foreach (var r in _store.All())
            {
                var hidden = r.Songs.Where(s => !s.Deleted && s.TooShort && !string.IsNullOrEmpty(s.ExportedPath)).Select(s => s.Id).ToHashSet();
                if (hidden.Count == 0)
                {
                    continue;
                }

                var files = new List<string>();
                _store.Update(r.ItemId, x =>
                {
                    foreach (var s in x.Songs.Where(s => hidden.Contains(s.Id)))
                    {
                        if (!string.IsNullOrEmpty(s.ExportedPath))
                        {
                            files.Add(s.ExportedPath);
                        }

                        s.ExportedPath = null;
                        s.ExportedSignature = null;
                    }
                });
                files.ForEach(f => _exporter.DeleteFile(f));
                removed += files.Count;
            }

            if (removed > 0)
            {
                _logger.LogInformation("Soundtrack Finder: {Count} gespeicherte Dateien zu kurzer Songs entfernt", removed);
            }

            return removed;
        }
        finally
        {
            _maintenanceLock.Release();
        }
    }

    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
        => _ = Task.Run(() => RefreshAllOverviewsAsync(TimeSpan.FromSeconds(2), CancellationToken.None));

    /// <summary>
    /// Applies the exclusion list and brings all overviews in line with the current format and setting
    /// (shortly after start and after every settings change). Only items whose text changes are written.
    /// </summary>
    private async Task RefreshAllOverviewsAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            await ApplyExclusionsAsync(ct).ConfigureAwait(false);
            await RemoveHiddenExportsAsync(ct).ConfigureAwait(false);
            int changed = 0;
            foreach (var r in _store.All().Where(r => r.Songs.Count > 0))
            {
                ct.ThrowIfCancellationRequested();
                var item = _libraryManager.GetItemById(r.ItemId);
                if (item == null)
                {
                    continue;
                }

                var before = item.Overview;
                await ApplyOverviewAsync(item, r, ct).ConfigureAwait(false);
                if (!string.Equals(before, item.Overview, StringComparison.Ordinal))
                {
                    changed++;
                }
            }

            if (changed > 0)
            {
                _logger.LogInformation("Soundtrack Finder: Songliste in {Count} Beschreibungen aktualisiert", changed);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Soundtrack Finder: Beschreibungen konnten nicht aktualisiert werden");
        }
    }

    private async Task WorkerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _queueSignal.WaitAsync(ct).ConfigureAwait(false);
            if (!_queue.TryDequeue(out var id))
            {
                continue;
            }

            var item = _libraryManager.GetItemById(id);
            if (item == null)
            {
                continue;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
            try
            {
                await AnalyzeAsync(item, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogInformation("Soundtrack Finder: Analyse abgebrochen");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Soundtrack Finder: Fehler in der Warteschlange");
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemUpdated += OnItemUpdated;
        _workerCts = new CancellationTokenSource();
        // two workers: in fast mode both analyze at once, otherwise the second waits for the exclusive lock
        var token = _workerCts.Token;
        _workers = Enumerable.Range(0, MaxParallel).Select(_ => Task.Run(() => WorkerLoop(token), CancellationToken.None)).ToArray();
        _ = Task.Run(() => RefreshAllOverviewsAsync(TimeSpan.FromSeconds(60), _workerCts.Token), CancellationToken.None);
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemUpdated -= OnItemUpdated;
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        _workerCts?.Cancel();
        _stopCts.Cancel();
        foreach (var w in _workers)
        {
            try
            {
                await w.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _workerCts?.Dispose();
        _stopCts.Dispose();
        _runLock.Dispose();
        _exclusiveLock.Dispose();
        _maintenanceLock.Dispose();
        _queueSignal.Dispose();
    }
}

/// <summary>State of one running analysis (for the progress display).</summary>
public sealed class RunInfo
{
    /// <summary>Gets or sets the display name of the title.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the phase (text key).</summary>
    public string Phase { get; set; } = "phase.idle";

    /// <summary>Gets or sets the number of Shazam samples.</summary>
    public int PhaseCount { get; set; }

    /// <summary>Gets or sets the progress (0..1).</summary>
    public double Progress { get; set; }

    /// <summary>Gets the start time.</summary>
    public DateTime Started { get; } = DateTime.UtcNow;
}

/// <summary>A series in the settings list.</summary>
public sealed class SeriesInfo
{
    /// <summary>Gets or sets the series id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the series name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of episodes.</summary>
    public int Episodes { get; set; }

    /// <summary>Gets or sets the number of analyzed episodes.</summary>
    public int Analyzed { get; set; }

    /// <summary>Gets or sets a value indicating whether the series is switched off.</summary>
    public bool Excluded { get; set; }
}
