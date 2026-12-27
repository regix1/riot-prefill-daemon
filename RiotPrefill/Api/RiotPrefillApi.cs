#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace RiotPrefill.Api;

/// <summary>
/// High-level programmatic API for Riot Prefill operations.
///
/// Riot content (League of Legends + VALORANT) is served anonymously from Riot's public CDN —
/// there is NO account login, no credentials, and no concept of an "owned" library. "Owned games"
/// is therefore the fixed set of Riot patchlines the upstream tool knows how to prefill.
///
/// This wraps the upstream <see cref="ManifestHandler"/> / <see cref="DownloadHandler"/> in-process
/// and routes their Spectre console output to <see cref="IPrefillProgress"/> via
/// <see cref="ApiConsoleAdapter"/>.
/// </summary>
public sealed class RiotPrefillApi : IDisposable
{
    private static readonly TimeSpan CacheStatusResponseReserve = TimeSpan.FromSeconds(2);
    private readonly IPrefillProgress _progress;
    private readonly IAnsiConsole _console;

    private bool _isInitialized;
    private bool _isDisposed;

    private int _isPrefilling;
    private readonly SemaphoreSlim _sizePassLock = new(1, 1);
    private readonly ConcurrentDictionary<(string AppId, string Version), long> _downloadSizeCache = new();
    private readonly ItemClaims _claims = new();
    private readonly RequestBudget _budget;
    internal RequestBudget Budget => _budget;
    private readonly Func<HttpClient> _createClient;
    private readonly string? _lancacheAddress;
    private readonly DownloadSettings _settings;
    private readonly string _configDirectory;
    private readonly Action<string, string>? _replace;
    private readonly TimeProvider _clock;

    public bool IsPrefilling => Volatile.Read(ref _isPrefilling) != 0;

    public RiotPrefillApi(IPrefillProgress? progress = null, TimeProvider? clock = null)
        : this(progress, PrefillProtocol.FromEnvironment(128), () => new HttpClient(), AppConfig.CacheDir,
            AppConfig.ConfigDir, null, null, clock)
    {
    }

    internal RiotPrefillApi(IPrefillProgress? progress, PrefillProtocol protocol,
        Func<HttpClient> createClient, string cacheDirectory, string configDirectory, string? lancacheAddress,
        Action<string, string>? replace = null, TimeProvider? clock = null)
    {
        _progress = progress ?? NullProgress.Instance;
        _console = new ApiConsoleAdapter(_progress);
        _budget = new RequestBudget(protocol.MaxConcurrentRequests);
        _createClient = createClient;
        _lancacheAddress = lancacheAddress;
        _settings = new DownloadSettings(false, true, AppConfig.NoLocalCache, cacheDirectory);
        _configDirectory = configDirectory;
        _replace = replace;
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(cacheDirectory);
    }

    public bool IsInitialized => _isInitialized;

    public string? DisplayName => "Riot";

    /// <summary>
    /// Initializes the API. Riot is anonymous, so there is no login step — this only
    /// marks the API as ready. Kept async to mirror the daemon contract used by the manager.
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_isInitialized)
            return Task.CompletedTask;

        _progress.OnOperationStarted("Initializing Riot prefill");
        _isInitialized = true;
        _progress.OnOperationCompleted("Initializing Riot prefill", TimeSpan.Zero);
        _progress.OnLog(LogLevel.Info, "Riot prefill ready (anonymous - no login required)");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the fixed Riot patchline catalog. Riot has no per-account library, so this is every
    /// product the prefill tool supports: { AppId = patchline slug, Name = display name }.
    /// </summary>
    public Task<List<OwnedGame>> GetOwnedGamesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var result = AllPatchlines
            .Select(p => new OwnedGame { AppId = p.Value, Name = DisplayNameFor(p) })
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _progress.OnLog(LogLevel.Info, $"Returning {result.Count} Riot products");
        return Task.FromResult(result);
    }

    public List<string> GetSelectedApps()
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        string? json;
        lock (SelectedAppsLock)
        {
            try
            {
                json = File.ReadAllText(SelectedAppsPath);
            }
            // Only a missing file or folder means no selection was saved.
            catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
            {
                json = null;
            }
        }

        if (json != null)
        {
            List<string> saved = JsonSerializer.Deserialize(json, SerializationContext.Default.ListString)
                ?? throw new InvalidDataException("Selected products must be a JSON array.");
            _progress.OnLog(LogLevel.Info, $"GetSelectedApps: Returning {saved.Count} saved apps");
            return saved;
        }

        // Until a selection is saved, the full catalog counts as selected so a fresh daemon still has something to
        // prefill / size.
        var all = AllPatchlines.Select(p => p.Value).ToList();
        _progress.OnLog(LogLevel.Info, $"GetSelectedApps: No selection set, defaulting to all {all.Count} products");
        return all;
    }

    public void SetSelectedApps(IEnumerable<string> appIds)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var appIdList = appIds
            .Where(id => ResolvePatchline(id) != null)
            .ToList();
        string json = JsonSerializer.Serialize(appIdList, SerializationContext.Default.ListString);
        lock (SelectedAppsLock)
        {
            // A reader sees the old file or the new one whole, never a half-written one.
            string tempPath = SelectedAppsPath + ".tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, SelectedAppsPath, overwrite: true);
            }
            catch
            {
                // A failed save leaves no partial copy in the config folder.
                if (File.Exists(tempPath)) File.Delete(tempPath);
                throw;
            }
        }
        _progress.OnLog(LogLevel.Info, $"Set {appIdList.Count} apps for prefill");
    }

    // The config folder outlives a container recreate; the cache folder does not.
    private string SelectedAppsPath => Path.Combine(_configDirectory, "selectedAppsToPrefill.json");

    // The socket server handles clients concurrently, so saves and reads of the selection file take turns.
    private static readonly object SelectedAppsLock = new object();

    /// <summary>
    /// Reports cache status by comparing the Manager's stored revision with the current live
    /// manifest revision and the picked languages for each requested product.
    /// </summary>
    [SuppressMessage("Design", "CA1068:CancellationToken parameters must come last",
        Justification = "Optional cache-status fields follow the existing cancellation parameter to preserve callers.")]
    public async Task<CacheStatusResult> CheckCacheStatusAsync(
        List<CachedAppInput> cachedApps,
        IReadOnlyList<string> languages,
        CancellationToken cancellationToken = default,
        DateTimeOffset? expiresAtUtc = null,
        int? cacheStatusVersion = null)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (cacheStatusVersion is not null and not 2)
            throw new ArgumentException("cacheStatusVersion must be 2.", nameof(cacheStatusVersion));

        var useV2 = cacheStatusVersion == 2;
        if (useV2)
        {
            if (!expiresAtUtc.HasValue)
                throw new ArgumentException("expiresAtUtc is required for cache status version 2.", nameof(expiresAtUtc));
            if (cachedApps.Any(app => app is null || string.IsNullOrWhiteSpace(app.AppId)))
                throw new ArgumentException("cachedApps must contain nonempty appId values.", nameof(cachedApps));
            if (cachedApps.Select(app => app.AppId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != cachedApps.Count)
                throw new ArgumentException("cachedApps must contain unique appId values.", nameof(cachedApps));
        }

        if (cachedApps.Count == 0)
        {
            return new CacheStatusResult
            {
                Version = useV2 ? 2 : null,
                Apps = new List<AppCacheStatus>(),
                Message = useV2 ? null : "No app IDs provided"
            };
        }

        var requestedApps = useV2
            ? cachedApps
            : cachedApps.DistinctBy(app => app.AppId, StringComparer.OrdinalIgnoreCase).ToList();
        var apps = new List<AppCacheStatus>();

        if (DeadlineReached(expiresAtUtc))
        {
            if (useV2) AddDeadlineRows(apps, requestedApps, 0);
            return new CacheStatusResult
            {
                Version = useV2 ? 2 : null,
                Apps = apps,
                Message = useV2 ? null : $"Checked {apps.Count} apps"
            };
        }

        CancellationTokenSource? deadline = null;
        CancellationTokenSource? inspection = null;
        try
        {
            var inspectionToken = cancellationToken;
            if (expiresAtUtc.HasValue)
            {
                var remaining = expiresAtUtc.Value - CacheStatusResponseReserve - _clock.GetUtcNow();
                var inspectionTime = remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining;
                deadline = new CancellationTokenSource(inspectionTime, _clock);
                inspection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                inspectionToken = inspection.Token;
            }

            bool markerErrorLogged = false;
            for (var index = 0; index < requestedApps.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DeadlineReached(expiresAtUtc))
                {
                    if (useV2) AddDeadlineRows(apps, requestedApps, index);
                    break;
                }

                var cachedApp = requestedApps[index];
                var patchline = ResolvePatchline(cachedApp.AppId);
                if (patchline == null)
                {
                    if (useV2) apps.Add(CreateUnknown(cachedApp, CacheReason.MissingApp));
                    continue;
                }

                try
                {
                    string? storedRevision = cachedApp.Revision;
                    if (string.IsNullOrWhiteSpace(storedRevision))
                    {
                        try
                        {
                            storedRevision = ReadPrefillMarker(cachedApp.AppId);
                        }
                        catch (Exception exception)
                        {
                            // One line for the whole answer: a folder that cannot be read refuses every mark in it.
                            if (!markerErrorLogged)
                            {
                                _progress.OnLog(LogLevel.Warning, $"The mark of a finished game could not be read: {exception.Message}");
                            }
                            markerErrorLogged = true;
                            if (useV2) apps.Add(CreateUnknown(cachedApp, CacheReason.InspectionFailed));
                            continue;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(storedRevision))
                    {
                        if (useV2) apps.Add(CreateUnknown(cachedApp, CacheReason.NoCacheEvidence));
                        continue;
                    }

                    var currentRevision = await GetCurrentRevisionAsync(patchline, inspectionToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DeadlineReached(expiresAtUtc))
                    {
                        if (useV2) AddDeadlineRows(apps, requestedApps, index);
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(currentRevision))
                    {
                        if (useV2) apps.Add(CreateUnknown(cachedApp, CacheReason.ManifestUnavailable));
                        continue;
                    }

                    CachedVersion stored = CachedVersion.Parse(storedRevision);
                    bool isUpToDate = stored.Manifest == currentRevision && stored.Covers(languages);
                    apps.Add(new AppCacheStatus
                    {
                        AppId = cachedApp.AppId,
                        Name = DisplayNameFor(patchline),
                        IsUpToDate = isUpToDate,
                        Outcome = useV2 ? isUpToDate ? CacheOutcome.Current : CacheOutcome.Outdated : null
                    });
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && inspectionToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (useV2) AddDeadlineRows(apps, requestedApps, index);
                    break;
                }
                catch (Exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DeadlineReached(expiresAtUtc))
                    {
                        if (useV2) AddDeadlineRows(apps, requestedApps, index);
                        break;
                    }
                    if (useV2) apps.Add(CreateUnknown(cachedApp, CacheReason.InspectionFailed));
                }
            }

            return new CacheStatusResult
            {
                Version = useV2 ? 2 : null,
                Apps = apps,
                Message = useV2 ? null : $"Checked {apps.Count} apps"
            };
        }
        finally
        {
            inspection?.Dispose();
            deadline?.Dispose();
        }
    }

    private bool DeadlineReached(DateTimeOffset? expiresAtUtc)
        => expiresAtUtc.HasValue && expiresAtUtc.Value - _clock.GetUtcNow() <= CacheStatusResponseReserve;

    private static void AddDeadlineRows(List<AppCacheStatus> apps, IReadOnlyList<CachedAppInput> requestedApps, int startIndex)
    {
        for (var index = startIndex; index < requestedApps.Count; index++)
            apps.Add(CreateUnknown(requestedApps[index], CacheReason.DeadlineReached));
    }

    private static AppCacheStatus CreateUnknown(CachedAppInput cachedApp, CacheReason reason)
    {
        var patchline = ResolvePatchline(cachedApp.AppId);
        return new AppCacheStatus
        {
            AppId = cachedApp.AppId,
            Name = patchline == null ? cachedApp.AppId : DisplayNameFor(patchline),
            IsUpToDate = false,
            Outcome = CacheOutcome.Unknown,
            Reason = reason
        };
    }

    /// <summary>
    /// Status of the currently selected apps, including the per-product download size. The size is
    /// computed by building the download queue (manifest discovery + parse + coalesce) WITHOUT
    /// transferring any bytes — this is exactly what the CLI prints as "Total download size".
    /// </summary>
    public async Task<SelectedAppsStatus> GetSelectedAppsStatusAsync(IReadOnlyList<CachedAppInput>? cachedApps,
        IReadOnlyList<string> languages, CancellationToken cancellationToken = default)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();

        var selectedAppIds = GetSelectedApps();
        if (selectedAppIds.Count == 0)
        {
            return new SelectedAppsStatus
            {
                Apps = new List<AppStatus>(),
                TotalDownloadSize = 0,
                Message = "No apps selected"
            };
        }

        var apps = new List<AppStatus>();
        long totalDownloadSize = 0;
        // Each read of a server that never answers costs a whole request limit, so after the first one nothing more
        // is asked, and every later game that needs a read has no size.
        bool noAnswer = false;
        bool markerErrorLogged = false;

        foreach (var appId in selectedAppIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var patchline = ResolvePatchline(appId);
            // A manager request carries the list the run decides from, empty included; only a request from an
            // older manager has no list, and then the languages in the container's own marker decide.  A new
            // container has no markers.  Without a list no version is fetched, so that request costs what it did.
            bool isUpToDate = false;
            bool markerUnread = false;
            if (cachedApps == null)
            {
                try
                {
                    isUpToDate = CachedVersion.Parse(ReadPrefillMarker(appId)).Covers(languages);
                }
                catch (Exception exception)
                {
                    // One line for the whole answer: a folder that cannot be read refuses every mark in it.
                    if (!markerErrorLogged)
                    {
                        _progress.OnLog(LogLevel.Warning, $"The mark of a finished game could not be read: {exception.Message}");
                    }
                    markerErrorLogged = true;
                    markerUnread = true;
                }
            }
            long? downloadSize = null;

            if (patchline != null)
            {
                var currentVersion = string.Empty;
                if (cachedApps != null && !noAnswer)
                {
                    try
                    {
                        currentVersion = await GetCurrentRevisionAsync(patchline, cancellationToken);
                        CachedVersion stored = CachedVersion.Parse(cachedApps.FirstOrDefault(cached => string.Equals(
                            cached.AppId, patchline.Value, StringComparison.OrdinalIgnoreCase))?.Revision);
                        isUpToDate = stored.Manifest == currentVersion && stored.Covers(languages);
                    }
                    catch (Exception ex)
                    {
                        // An unreadable version is not proof the game is current; the size is still reported.
                        cancellationToken.ThrowIfCancellationRequested();
                        noAnswer = ex is TimeoutException or OperationCanceledException;
                    }
                }

                // Only run the (network-touching) size pass for products that still need downloading.
                if (!isUpToDate && !noAnswer && !markerUnread)
                {
                    try
                    {
                        downloadSize = await GetCachedDownloadSizeAsync(patchline, currentVersion, languages, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        noAnswer = ex is TimeoutException or OperationCanceledException;
                        _progress.OnLog(LogLevel.Warning, $"Failed to get size for {DisplayNameFor(patchline)}: {ex.Message}");
                    }
                }
            }

            bool sizeFailed = downloadSize == null && !isUpToDate;
            totalDownloadSize += downloadSize ?? 0;
            apps.Add(new AppStatus
            {
                AppId = appId,
                Name = patchline != null ? DisplayNameFor(patchline) : appId,
                DownloadSize = downloadSize ?? 0,
                IsUpToDate = isUpToDate,
                UnavailableReason = sizeFailed ? "Failed to calculate size" : null,
                UnavailableReasonCode = sizeFailed ? "size-failed" : null
            });
        }

        return new SelectedAppsStatus
        {
            Apps = apps,
            TotalDownloadSize = totalDownloadSize
        };
    }

    // Without the version that was read for the "current" check the key finds nothing, and the size is counted anew.
    private async Task<long> GetCachedDownloadSizeAsync(Patchline patchline, string manifestNames,
        IReadOnlyList<string> languages, CancellationToken cancellationToken)
    {
        (string AppId, string Version) key = DownloadSizeKey(patchline, manifestNames, languages);
        if (_downloadSizeCache.TryGetValue(key, out long size)) return size;
        await _sizePassLock.WaitAsync(cancellationToken);
        try
        {
            if (_downloadSizeCache.TryGetValue(key, out size)) return size;
            (manifestNames, size) = await ComputeDownloadSizeAsync(patchline, languages, cancellationToken);
            _downloadSizeCache[DownloadSizeKey(patchline, manifestNames, languages)] = size;
            return size;
        }
        finally { _sizePassLock.Release(); }
    }

    // A size counts only for the version and the languages it was counted for.
    private static (string AppId, string Version) DownloadSizeKey(Patchline patchline, string manifestNames,
        IReadOnlyList<string> languages)
        => (patchline.Value, new CachedVersion(manifestNames, languages).ToString());

    private async Task<(string ManifestNames, long Size)> ComputeDownloadSizeAsync(Patchline patchline,
        IReadOnlyList<string> languages, CancellationToken cancellationToken)
    {
        using var manifestHandler = new ManifestHandler(_console, _createClient(),
            _budget, "size", 1, _settings with { SkipDownloads = true }, _replace);
        IReadOnlyList<ReleasePart> parts = await manifestHandler.FindPatchlineReleaseAsync(patchline, cancellationToken);
        (IReadOnlyList<Bundle> bundles, List<Request> downloadQueue) =
            await manifestHandler.ReadPartsAsync(parts, languages, cancellationToken);
        return (CachedVersion.ManifestNames(parts), BuildRequests(bundles, downloadQueue, null).Sum(e => e.TotalBytes2));
    }

    private async Task<string> GetCurrentRevisionAsync(Patchline patchline, CancellationToken cancellationToken)
    {
        using var manifestHandler = new ManifestHandler(_console, _createClient(),
            _budget, "cache-status", 1, _settings with { SkipDownloads = true }, _replace);
        return CachedVersion.ManifestNames(await manifestHandler.FindPatchlineReleaseAsync(patchline, cancellationToken));
    }

    /// <summary>
    /// Runs the prefill operation, emitting structured progress events per product.
    /// </summary>
    internal async Task<PrefillResult> PrefillAsync(PrefillRun? run, long? pieceBytes, IReadOnlyList<string> languages,
        CancellationToken cancellationToken)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        var progress = (IPrefillProgress?)run ?? _progress;
        var force = run?.Options.Force ?? false;
        var operationId = run?.Progress.Snapshot.OperationId ?? "legacy";
        var maxConcurrency = run?.Options.MaxConcurrency ?? _budget.MaxConcurrentRequests;
        var selected = run?.Options.AppIds ?? GetSelectedApps().ToArray();
        if (run?.Options.Selection == "all") selected = AllPatchlines.Select(p => p.Value).ToArray();
        var products = selected.Select(id => ResolvePatchline(id)
            ?? throw new ArgumentException($"Unknown Riot patchline: {id}")).Distinct().ToArray();
        if (run != null && !run.Progress.Snapshot.SelectionResolved)
            run.Progress.ResolveSelection(products.Select(p => p.Value));
        if (products.Length == 0)
            return new PrefillResult { Success = false, ErrorMessage = "No apps selected for prefill" };

        var timer = Stopwatch.StartNew();
        var updated = 0;
        var alreadyUpToDate = 0;
        var failed = 0;
        long totalBytesTransferred = 0;
        Interlocked.Increment(ref _isPrefilling);
        progress.OnOperationStarted("Prefill operation");
        try
        {
            foreach (var patchline in products)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var app = new AppDownloadInfo { AppId = patchline.Value, Name = DisplayNameFor(patchline) };
                var claim = _claims.TryClaim(operationId, new[] { patchline.Value });
                if (claim == null)
                {
                    progress.OnAppCompleted(app, AppDownloadResult.Skipped);
                    continue;
                }
                using var legacyClaim = run == null ? claim : null;
                run?.Hold(claim);
                progress.OnAppStarted(app);
                try
                {
                    var versionBefore = run == null
                        ? ReadPrefillMarker(patchline.Value)
                        : run.Options.CachedApps.FirstOrDefault(cached => string.Equals(
                            cached.AppId, patchline.Value, StringComparison.OrdinalIgnoreCase))?.Revision;
                    var outcome = await PrefillPatchlineAsync(patchline, app, versionBefore,
                        force, progress, operationId, maxConcurrency, pieceBytes, languages, cancellationToken);
                    totalBytesTransferred += outcome.Bytes;
                    cancellationToken.ThrowIfCancellationRequested();
                    var completedApp = new AppDownloadInfo
                    {
                        AppId = app.AppId,
                        Name = app.Name,
                        TotalBytes = app.TotalBytes,
                        ChunkCount = app.ChunkCount,
                        CacheRevision = outcome.LiveVersion
                    };
                    if (outcome.Skipped)
                    {
                        alreadyUpToDate++;
                        progress.OnAppCompleted(completedApp, AppDownloadResult.AlreadyUpToDate);
                    }
                    else if (outcome.Success)
                    {
                        if (!string.IsNullOrWhiteSpace(outcome.LiveVersion))
                        {
                            if (!await WritePrefillMarkerAsync(completedApp, outcome.LiveVersion, run, cancellationToken)) break;
                        }
                        else if (run != null && !run.OnAppCompleted(completedApp, AppDownloadResult.Success, null))
                        {
                            break;
                        }
                        updated++;
                        if (run == null) progress.OnAppCompleted(completedApp, AppDownloadResult.Success);
                    }
                    else
                    {
                        failed++;
                        progress.OnAppCompleted(app, AppDownloadResult.Failed);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    progress.OnLog(LogLevel.Warning, $"Prefill failed for {app.Name}: {ex.Message}");
                    progress.OnAppCompleted(app, AppDownloadResult.Failed);
                }
                finally
                {
                    foreach ((string AppId, string Version) key in _downloadSizeCache.Keys.Where(key => key.AppId == patchline.Value))
                        _downloadSizeCache.TryRemove(key, out _);
                }
            }
            progress.OnPrefillCompleted(new PrefillSummary
            {
                TotalApps = products.Length,
                UpdatedApps = updated,
                AlreadyUpToDate = alreadyUpToDate,
                FailedApps = failed,
                TotalBytesTransferred = totalBytesTransferred,
                TotalTime = timer.Elapsed
            });
            return new PrefillResult
            {
                Success = failed == 0,
                ErrorMessage = failed == 0 ? null : $"{failed} product(s) failed to prefill",
                TotalTime = timer.Elapsed
            };
        }
        finally
        {
            Interlocked.Decrement(ref _isPrefilling);
        }
    }

    private async Task<PrefillPatchlineOutcome> PrefillPatchlineAsync(Patchline patchline, AppDownloadInfo appInfo,
        string? versionBefore, bool force, IPrefillProgress progress, string operationId, int maxConcurrency,
        long? pieceBytes, IReadOnlyList<string> languages, CancellationToken cancellationToken)
    {
        var console = new ApiConsoleAdapter(progress);
        using var manifestHandler = new ManifestHandler(console, _createClient(), _budget,
            operationId, maxConcurrency, _settings, _replace);
        IReadOnlyList<ReleasePart> parts = await manifestHandler.FindPatchlineReleaseAsync(patchline, cancellationToken);
        string manifestNames = CachedVersion.ManifestNames(parts);
        CachedVersion stored = CachedVersion.Parse(versionBefore);
        // The manager stores the text it gets back, so a skipped game reports the stored one: a text with the picked
        // languages alone would lose the others the cache holds.
        if (!force && versionBefore != null && !string.IsNullOrWhiteSpace(manifestNames)
            && stored.Manifest == manifestNames && stored.Covers(languages))
            return new PrefillPatchlineOutcome(0, versionBefore, true, true);

        (IReadOnlyList<Bundle> bundles, List<Request> downloadQueue) =
            await manifestHandler.ReadPartsAsync(parts, languages, cancellationToken);
        List<Request> requests = BuildRequests(bundles, downloadQueue, pieceBytes);
        cancellationToken.ThrowIfCancellationRequested();
        using var downloader = new DownloadHandler(console, patchline, progress, appInfo.AppId, appInfo.Name,
            _createClient(), _lancacheAddress, _budget, operationId, maxConcurrency,
            pieceBytes is null ? _settings : _settings with { DownloadWholeBundle = false });
        var success = await downloader.DownloadQueuedChunksAsync(requests, cancellationToken, forceRecache: force);
        return new PrefillPatchlineOutcome(downloader.BytesTransferred,
            new CachedVersion(manifestNames, languages).With(stored).ToString(), false, success);
    }

    /// <summary>
    /// The requests a run sends for the queued chunks.  The size shown before a run is the sum of the same list.
    /// </summary>
    private static List<Request> BuildRequests(IReadOnlyList<Bundle> bundles, List<Request> downloadQueue, long? pieceBytes)
    {
        // The cache writes one log line per request, when the request ends, so a whole bundle (up to 50 MB) shows
        // nothing to the manager until it finishes.  A manager whose caches slice every file sends its slice size,
        // and each bundle is asked for in pieces of that size, one range per request: the cache cannot split a
        // request naming several ranges and sends the whole bundle for it.  A cache that keeps Riot files whole
        // fetches the whole bundle for every piece, so without a size the bundle is one piece.
        Dictionary<string, long> bundleBytes = bundles.ToDictionary(bundle => bundle.Id.Value, bundle => bundle.LengthInBytes);
        // The first piece of every bundle, then the second, and so on.  A cache whose slices are larger than a
        // piece makes every piece of a slice wait while one request fetches it, so pieces in flight together come
        // from different bundles: at 8 MiB slices, bundle by bundle was 94 Mb/s on first fill and this order 533 Mb/s.
        return downloadQueue.Select(e => e.BundleKey).Distinct()
            .SelectMany(bundleKey => Pieces(bundleKey, bundleBytes[bundleKey], pieceBytes ?? long.MaxValue))
            .OrderBy(request => request.ByteRanges[0].Lower).ToList();

        static IEnumerable<Request> Pieces(string bundleKey, long bytes, long piece)
        {
            for (long start = 0; start < bytes; start += piece)
                yield return new Request(bundleKey, new List<ByteRange> { new(start, Math.Min(bytes, start + piece) - 1) });
        }
    }

    internal static string Canonicalize(string appId)
        => ResolvePatchline(appId)?.Value ?? throw new ArgumentException($"Unknown Riot patchline: {appId}");

    private static IReadOnlyList<Patchline> AllPatchlines { get; } = new[]
    {
        Patchline.LeagueOfLegends,
        Patchline.Valorant,
        Patchline.LegendsOfRuneterra,
        Patchline.TeamfightTactics
    };

    private static string DisplayNameFor(Patchline patchline)
    {
        if (patchline == Patchline.LeagueOfLegends) return "League of Legends";
        if (patchline == Patchline.Valorant) return "Valorant";
        if (patchline == Patchline.LegendsOfRuneterra) return "Legends of Runeterra";
        // The manager's Riot host map names this game with the same text; its cache match compares them exactly.
        if (patchline == Patchline.TeamfightTactics) return "Teamfight Tactics";
        return patchline.Value;
    }

    private static Patchline? ResolvePatchline(string appId)
    {
        return AllPatchlines
            .FirstOrDefault(p => string.Equals(p.Value, appId, StringComparison.OrdinalIgnoreCase));
    }

    private string PrefillMarkerPath(string slug)
        => Path.Combine(_configDirectory, $"prefilledVersion-{slug}.txt");

    private string? ReadPrefillMarker(string slug)
    {
        try
        {
            return File.ReadAllText(PrefillMarkerPath(slug));
        }
        // Only a missing file means that the game was not prefilled.
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private Task<bool> WritePrefillMarkerAsync(AppDownloadInfo app, string version, PrefillRun? run,
        CancellationToken cancellationToken)
        => ManifestHandler.CommitAsync(PrefillMarkerPath(app.AppId), System.Text.Encoding.UTF8.GetBytes(version),
            cancellationToken, _replace,
            run == null ? null : commit => run.OnAppCompleted(app, AppDownloadResult.Success, commit));

    private static (int FileCount, long TotalBytes)? GetCacheStats()
    {
        var cacheDir = new DirectoryInfo(AppConfig.CacheDir);
        if (!cacheDir.Exists)
            return null;

        // The daemon's own log lives in this folder but is not cache.
        List<FileInfo> files = cacheDir.EnumerateFiles("*.*", SearchOption.AllDirectories)
            .Where(file => file.FullName != FileLogger.LogFilePath)
            .ToList();
        return (files.Count, files.Sum(e => e.Length));
    }

    // A test replaces the delete to fail it: the folder is a fixed path, and the daemon runs as root.
    internal static Action<string, bool> DeleteDirectory { get; set; } = Directory.Delete;

    public static ClearCacheResult ClearCache()
    {
        var stats = GetCacheStats();
        if (stats is not { FileCount: > 0 })
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is already empty" };
        }

        var (fileCount, totalBytes) = stats.Value;

        try
        {
            try
            {
                DeleteDirectory(AppConfig.CacheDir, true);
            }
            // The log goes with the cache. A line logged during the delete writes the log back, and then only the folder
            // itself cannot be removed; every cache file is already gone.
            catch (IOException) when (Directory.EnumerateFileSystemEntries(AppConfig.CacheDir).All(entry => entry == FileLogger.LogFilePath))
            {
            }
            Directory.CreateDirectory(AppConfig.CacheDir);
            var clearedSize = ByteSize.FromBytes(totalBytes);
            return new ClearCacheResult
            {
                Success = true,
                FileCount = fileCount,
                BytesCleared = totalBytes,
                Message = $"Cleared {fileCount} files ({clearedSize.ToString()})"
            };
        }
        catch (Exception ex)
        {
            return new ClearCacheResult { Success = false, FileCount = 0, BytesCleared = 0, Message = $"Failed to clear cache: {ex.Message}" };
        }
    }

    public static ClearCacheResult GetCacheInfo()
    {
        var stats = GetCacheStats();
        if (stats == null)
        {
            return new ClearCacheResult { Success = true, FileCount = 0, BytesCleared = 0, Message = "Cache directory is empty" };
        }

        var (fileCount, totalBytes) = stats.Value;
        var cacheSize = ByteSize.FromBytes(totalBytes);

        return new ClearCacheResult
        {
            Success = true,
            FileCount = fileCount,
            BytesCleared = totalBytes,
            Message = $"Cache contains {fileCount} files ({cacheSize.ToString()})"
        };
    }

    public void Shutdown()
    {
        _isInitialized = false;
        _progress.OnLog(LogLevel.Info, "Riot prefill shut down");
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        Shutdown();
        _sizePassLock.Dispose();
        _budget.Dispose();
        _isDisposed = true;
    }

    private void ThrowIfNotInitialized()
    {
        if (!_isInitialized)
            throw new InvalidOperationException("RiotPrefillApi not initialized. Call InitializeAsync first.");
    }

    private void ThrowIfDisposed()
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(RiotPrefillApi));
    }
}
