#nullable enable

using System.Globalization;

namespace RiotPrefill.Api;

/// <summary>
/// Command interface that uses Unix Domain Socket or TCP for IPC.
/// Handles all socket commands for the Riot prefill daemon.
///
/// Riot is anonymous (no account login). The daemon reports itself as ready/logged-in
/// immediately on connect; there is no login/logout/credential flow. The HMAC socket handshake
/// (PREFILL_SOCKET_SECRET) is handled by <see cref="SocketServer"/> and is unrelated to any
/// Riot account.
/// </summary>
public sealed class SocketCommandInterface : IDisposable
{
    private static readonly string[] StatusFeatures = [.. PrefillProtocol.Features, "cacheStatusV2", "addressProbe"];
    // The manager stores a version text of at most 512 characters: two manifest names and 60 codes like "de_DE" fit.
    internal const int MaxLanguages = 60;
    // "\z", because "$" would also accept a line break after the code.
    private static readonly Regex LanguageEntry = new(@"^(all|[a-z]{2}(_[A-Z]{2})?)\z", RegexOptions.CultureInvariant);
    // Above the 5 seconds a sent renewal may take and below the 7 seconds the manager waits.
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(6);
    private readonly SocketServer _socketServer;
    private readonly SocketProgress _progress;
    private readonly CancellationTokenSource _cts = new();
    private readonly OwnedOperationCoordinator _prefillOperation;
    private readonly PrefillProtocol _protocol;
    private readonly RiotPrefillApi _api;
    // Size passes and cache checks share the cache folder lifecycle with clear-cache, so a delete runs only while
    // none is active and holds the lock across the delete so work that starts then waits for it to end.
    private readonly SemaphoreSlim _cacheFolderLock = new(1, 1);
    private int _cacheFolderUsers;
    private bool _disposed;

    public SocketCommandInterface(string socketPath, TimeProvider? clock = null)
    {
        _progress = new SocketProgress();
        _socketServer = new SocketServer(socketPath, _progress);
        _protocol = PrefillProtocol.FromEnvironment(128);
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _api = new RiotPrefillApi(_progress, _protocol, () => new HttpClient(), AppConfig.CacheDir, AppConfig.ConfigDir,
            null, clock: clock);
        _socketServer.OnCommand = HandleCommandAsync;

        _progress.SocketServer = _socketServer;
    }

    public SocketCommandInterface(int tcpPort, TimeProvider? clock = null)
        : this(tcpPort, PrefillProtocol.FromEnvironment(128), () => new HttpClient(), AppConfig.CacheDir,
            AppConfig.ConfigDir, null, clock: clock)
    {
    }

    internal SocketCommandInterface(int tcpPort, PrefillProtocol protocol, Func<HttpClient> createClient,
        string cacheDirectory, string configDirectory, string? lancacheAddress, Action<string, string>? replace = null,
        TimeProvider? clock = null)
    {
        _protocol = protocol;
        _prefillOperation = new OwnedOperationCoordinator(protocol.MaxConcurrentRuns);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(tcpPort, _progress);
        _api = new RiotPrefillApi(_progress, protocol, createClient, cacheDirectory, configDirectory, lancacheAddress,
            replace, clock);
        _socketServer.OnCommand = HandleCommandAsync;
        _progress.SocketServer = _socketServer;
    }

    internal int BoundTcpPort => _socketServer.BoundTcpPort;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        _progress.OnLog(LogLevel.Info, "Starting socket command interface...");

        await _socketServer.StartAsync(cancellationToken);

        // Riot is anonymous - the daemon is ready immediately, no login required.
        await _api.InitializeAsync(cancellationToken);
        await BroadcastStatusAsync("logged-in", "Riot prefill ready (anonymous - no login required)", _api.DisplayName);

        _progress.OnLog(LogLevel.Info, "Socket command interface started - ready for commands");
    }

    public async Task StopAsync()
    {
        using var deadline = new CancellationTokenSource(StopLimit);
        // CancelAsync transitions the token without running blocking callbacks on this thread; both drains share the limit.
        Task cancelTask = _cts.CancelAsync();
        Task drainTask = Task.WhenAll(cancelTask, _prefillOperation.DisposeAsync().AsTask(), _socketServer.StopAsync());
        try
        {
            await drainTask.WaitAsync(deadline.Token);
            _progress.OnLog(LogLevel.Info, "Socket command interface stopped");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _progress.OnLog(LogLevel.Warning, $"Socket command interface did not stop within {StopLimit.TotalSeconds:0} seconds");
            // The process ends now, so Dispose skips draining and leaves resources held work still uses.
            _disposed = true;
        }
    }

    private async Task<CommandResponse> HandleCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        _progress.OnLog(LogLevel.Info, $"Processing command: {request.Type} (ID: {request.Id})");

        try
        {
            return request.Type.ToLowerInvariant() switch
            {
                "cancel-prefill" => await HandleCancelPrefillAsync(request, cancellationToken),
                "change-concurrency" => await HandleChangeConcurrencyAsync(request, cancellationToken),
                "status" => HandleStatus(request),
                "get-operation" => HandleGetOperation(request),
                "get-owned-games" => await HandleGetOwnedGamesAsync(request, cancellationToken),
                "get-selected-apps" => HandleGetSelectedApps(request),
                "set-selected-apps" => HandleSetSelectedApps(request),
                "get-selected-apps-status" => await HandleGetSelectedAppsStatusAsync(request, cancellationToken),
                "prefill" => await HandlePrefillAsync(request, cancellationToken),
                "clear-cache" => HandleClearCache(request),
                "get-cache-info" => HandleGetCacheInfo(request),
                "check-cache-status" => await HandleCheckCacheStatusAsync(request, cancellationToken),
                "shutdown" => await HandleShutdownAsync(request),
                _ => new CommandResponse
                {
                    Id = request.Id,
                    Success = false,
                    Error = $"Unknown command type: {request.Type}",
                    CompletedAt = DateTime.UtcNow
                }
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            _progress.OnLog(LogLevel.Warning, $"Invalid {request.Type} command: {ex.Message}");
            return Reject(request, "invalid-request");
        }
        catch (InvalidOperationException ex) when (ex.Message is "instance-changed" or "ambiguous-operation")
        {
            return Reject(request, ex.Message);
        }
        catch (Exception ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = ex.Message,
                ErrorCode = ex.Message is "instance-changed" or "ambiguous-operation" ? ex.Message : null,
                CompletedAt = DateTime.UtcNow
            };
        }
    }

    private Task<CommandResponse> HandleCancelPrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var operation = _prefillOperation.Cancel(operationId, _protocol.DaemonInstanceId);
        return Task.FromResult(operation == null ? Reject(request, "operation-not-found") :
            new CommandResponse { Id = request.Id, Success = true, Data = operation });
    }

    private Task<CommandResponse> HandleChangeConcurrencyAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var limit = PrefillProtocol.ParseRequestLimit(request.Parameters.GetValueOrDefault("maxConcurrency"));
        var operation = _prefillOperation.ChangeConcurrency(operationId, _protocol.DaemonInstanceId, limit, _api.Budget);
        return Task.FromResult(operation == null ? Reject(request, "operation-not-found") :
            new CommandResponse { Id = request.Id, Success = true, Data = operation });
    }

    private CommandResponse HandleStatus(CommandRequest request)
    {
        // Anonymous - always ready.
        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = new StatusData
            {
                IsLoggedIn = true,
                IsInitialized = _api.IsInitialized,
                ProtocolVersion = PrefillProtocol.Version,
                Features = StatusFeatures,
                DaemonInstanceId = _protocol.DaemonInstanceId,
                MaxConcurrentRuns = _protocol.MaxConcurrentRuns,
                MaxConcurrentRequests = _protocol.MaxConcurrentRequests,
                RetentionHours = PrefillProtocol.RetentionHours,
                RetentionOperations = PrefillProtocol.RetentionOperations,
                RetentionItems = PrefillProtocol.RetentionItems,
                ActiveOperations = _prefillOperation.GetActiveOperations(),
                RecentOperations = _prefillOperation.GetRecentOperations()
            },
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetOwnedGamesAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var games = await _api.GetOwnedGamesAsync(cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = games,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetSelectedApps(CommandRequest request)
    {
        var selected = _api.GetSelectedApps();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = selected,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleSetSelectedApps(CommandRequest request)
    {
        var appIdsJson = request.Parameters?.GetValueOrDefault("appIds");
        if (string.IsNullOrEmpty(appIdsJson))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds parameter required",
                CompletedAt = DateTime.UtcNow
            };
        }

        List<string>? appIds = ReadStringList(appIdsJson);
        if (appIds == null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds must be a JSON array",
                CompletedAt = DateTime.UtcNow
            };
        }

        // An empty array is a valid request: it clears the current selection.
        _api.SetSelectedApps(appIds);
        _progress.OnLog(LogLevel.Info, $"Set {appIds.Count} selected apps");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Apps selected",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetSelectedAppsStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        if (ReadLanguages(request.Parameters) is not { } languages) return Reject(request, "invalid-languages");
        List<CachedAppInput>? cachedApps = ParseCachedApps(request.Parameters);
        SelectedAppsStatus status = await UseCacheFolderAsync(
            () => _api.GetSelectedAppsStatusAsync(cachedApps, languages, cancellationToken),
            cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private static List<CachedAppInput>? ParseCachedApps(Dictionary<string, string>? parameters)
        => parameters != null && parameters.TryGetValue("cachedApps", out var cachedJson)
            ? JsonSerializer.Deserialize(cachedJson, DaemonSerializationContext.Default.ListCachedAppInput)
                ?? throw new ArgumentException("cachedApps must be a JSON array.")
            : null;

    private static List<string>? ReadStringList(string json)
        => JsonSerializer.Deserialize(json, DaemonSerializationContext.Default.ListString);

    // An older manager sends no languages and gets English.  Null means the list is refused.
    private static List<string>? ReadLanguages(Dictionary<string, string>? parameters)
    {
        if (parameters == null || !parameters.TryGetValue("languages", out string? json)) return ["en"];
        List<string>? languages;
        try { languages = ReadStringList(json); }
        catch (JsonException) { return null; }
        // The array can hold null entries, which the list's type does not show.
        return languages is { Count: > 0 and <= MaxLanguages }
            && languages.TrueForAll(language => language is not null && LanguageEntry.IsMatch(language)) ? languages : null;
    }

    private async Task<CommandResponse> HandlePrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Parameters?.GetValueOrDefault("protocolVersion") != "2")
            return Reject(request, "daemon-outdated");
        return await StartRunAsync(request, cancellationToken);
    }

    private async Task<CommandResponse> StartRunAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var parameters = request.Parameters!;
        _protocol.ValidateInstance(parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        if (!Guid.TryParse(request.Id, out _)) return Reject(request, "invalid-operation");
        var selection = parameters.GetValueOrDefault("selection") ?? "selected";
        if (bool.TryParse(parameters.GetValueOrDefault("all"), out var all) && all) selection = "all";
        if (selection is not ("selected" or "all")) return Reject(request, "invalid-selection");
        IReadOnlyList<string>? ids = null;
        if (parameters.TryGetValue("appIds", out var encoded))
        {
            List<string> supplied = ReadStringList(encoded)
                ?? throw new ArgumentException("appIds must be a JSON array.");
            ids = supplied.Select(RiotPrefillApi.Canonicalize).ToArray();
        }
        var cachedApps = ParseCachedApps(parameters) ?? [];
        var concurrency = _protocol.MaxConcurrentRequests;
        if (parameters.TryGetValue("maxConcurrency", out var maximum))
        {
            try { concurrency = PrefillProtocol.ParseRequestLimit(maximum); }
            catch (ArgumentException) { return Reject(request, "invalid-concurrency"); }
        }
        var force = false;
        if (parameters.TryGetValue("force", out var forced) && !bool.TryParse(forced, out force))
            return Reject(request, "invalid-force");
        long? pieceBytes = null;
        if (parameters.TryGetValue("pieceBytes", out var pieceText))
        {
            if (!long.TryParse(pieceText, NumberStyles.None, CultureInfo.InvariantCulture, out var piece) || piece == 0)
                return Reject(request, "invalid-piece-size");
            pieceBytes = piece;
        }
        if (ReadLanguages(parameters) is not { } languages) return Reject(request, "invalid-languages");
        var run = new PrefillRun(request.Id, _protocol, new RunOptions
        {
            AppIds = ids,
            Selection = selection,
            Force = force,
            CachedApps = cachedApps,
            MaxConcurrency = concurrency
        }, _progress, (snapshot, token) => _socketServer.BroadcastProgressAsync(new ProgressEvent(PrefillRun.ToUpdate(snapshot)), token));
        cancellationToken.ThrowIfCancellationRequested();
        var admission = await _prefillOperation.StartAsync(request.Id, PrefillProtocol.Fingerprint(run.Options),
            run.Progress, async token =>
            {
                try
                {
                    // The manager records the address the cache logs for this request as the run's prefill
                    // address, which works in every network setup without the manager knowing which.
                    await LancacheIpResolver.SendRunProbeAsync(new ApiConsoleAdapter(run), AppConfig.RiotTriggerDomain,
                        request.Id, token);
                    PrefillResult result = await _api.PrefillAsync(run, pieceBytes, languages, token);
                    if (!result.Success) run.Progress.TryChooseTerminal("failed", "prefill-failed");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    run.Progress.TryChooseTerminal("canceled");
                    throw;
                }
                catch (Exception)
                {
                    run.Progress.TryChooseTerminal("failed", "prefill-failed");
                    throw;
                }
                finally { await run.CompleteAsync(); }
            }, _cts.Token);
        return admission.Accepted || admission.Replayed
            ? new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Data = new PrefillStart(true, request.Id, _protocol.DaemonInstanceId,
                    admission.Replayed ? admission.Operation!.State : "running")
            }
            : Reject(request, admission.Error!);
    }

    private CommandResponse HandleGetOperation(CommandRequest request)
    {
        var parameters = request.Parameters;
        _protocol.ValidateInstance(parameters?.GetValueOrDefault("daemonInstanceId") ?? "");
        var id = parameters?.GetValueOrDefault("operationId") ?? "";
        var offset = 0;
        var limit = 100;
        if (parameters?.TryGetValue("offset", out var start) == true && !int.TryParse(start, out offset))
            return Reject(request, "invalid-page");
        if (parameters?.TryGetValue("limit", out var count) == true && !int.TryParse(count, out limit))
            return Reject(request, "invalid-page");
        var page = _prefillOperation.GetOperation(id, offset, limit);
        return page == null ? Reject(request, "operation-not-found")
            : new CommandResponse { Id = request.Id, Success = true, Data = page };
    }

    private static CommandResponse Reject(CommandRequest request, string error)
        => new() { Id = request.Id, Success = false, Error = error, ErrorCode = error };

    private CommandResponse HandleClearCache(CommandRequest request)
    {
        if (_prefillOperation.IsRunning || _api.IsPrefilling) return Reject(request, "prefill-active");
        bool locked = _cacheFolderLock.Wait(0);
        try
        {
            if (!locked || Volatile.Read(ref _cacheFolderUsers) > 0) return Reject(request, "cache-in-use");
            ClearCacheResult result = RiotPrefillApi.ClearCache();

            return new CommandResponse
            {
                Id = request.Id,
                Success = result.Success,
                ErrorCode = result.Success ? null : "clear-failed",
                Data = result,
                Message = result.Message,
                CompletedAt = DateTime.UtcNow
            };
        }
        finally
        {
            if (locked) _cacheFolderLock.Release();
        }
    }

    // Raises the count clear-cache checks for the whole of the work. The lock is taken only to raise it, so work that
    // starts while a clear deletes the folder waits for the delete to end.
    private async Task<T> UseCacheFolderAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await _cacheFolderLock.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _cacheFolderUsers);
        _cacheFolderLock.Release();
        try
        {
            return await work();
        }
        finally
        {
            Interlocked.Decrement(ref _cacheFolderUsers);
        }
    }

    private CommandResponse HandleGetCacheInfo(CommandRequest request)
    {
        var info = RiotPrefillApi.GetCacheInfo();

        return new CommandResponse
        {
            Id = request.Id,
            Success = info.Success,
            Data = info,
            Message = info.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCheckCacheStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var versionText = request.Parameters?.GetValueOrDefault("cacheStatusVersion");
        int? cacheStatusVersion = null;
        if (!string.IsNullOrEmpty(versionText))
        {
            if (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion) || parsedVersion != 2)
                throw new ArgumentException("cacheStatusVersion must be 2.");
            cacheStatusVersion = parsedVersion;
        }

        var expiryText = request.Parameters?.GetValueOrDefault("expiresAtUtc");
        DateTimeOffset? expiresAtUtc = null;
        if (cacheStatusVersion == 2)
        {
            if (string.IsNullOrEmpty(expiryText) ||
                !DateTimeOffset.TryParseExact(expiryText, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsedExpiry))
                throw new ArgumentException("expiresAtUtc must be a round-trip timestamp for cache status version 2.");
            expiresAtUtc = parsedExpiry;
        }
        else if (!string.IsNullOrEmpty(expiryText))
        {
            if (!DateTimeOffset.TryParseExact(expiryText, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsedExpiry))
                throw new ArgumentException("expiresAtUtc must be a round-trip timestamp.");
            expiresAtUtc = parsedExpiry;
        }

        if (ReadLanguages(request.Parameters) is not { } languages) return Reject(request, "invalid-languages");

        List<CachedAppInput> cachedApps;
        var cachedAppsJson = request.Parameters?.GetValueOrDefault("cachedApps");
        if (!string.IsNullOrEmpty(cachedAppsJson))
        {
            try
            {
                cachedApps = JsonSerializer.Deserialize(cachedAppsJson, DaemonSerializationContext.Default.ListCachedAppInput)
                    ?? throw new ArgumentException("cachedApps must be a JSON array.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("cachedApps must be a JSON array.", ex);
            }
        }
        else if (cacheStatusVersion == 2)
        {
            throw new ArgumentException("cachedApps is required for cache status version 2.");
        }
        else
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Data = new CacheStatusResult { Apps = new List<AppCacheStatus>(), Message = "No app IDs provided" },
                Message = "No app IDs provided",
                CompletedAt = DateTime.UtcNow
            };
        }

        CacheStatusResult status = await UseCacheFolderAsync(
            () => _api.CheckCacheStatusAsync(
                cachedApps,
                languages,
                cancellationToken,
                expiresAtUtc,
                cacheStatusVersion),
            cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleShutdownAsync(CommandRequest request)
    {
        await _prefillOperation.DisposeAsync();
        _api.Shutdown();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Shutdown complete",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task BroadcastStatusAsync(string status, string message, string? displayName = null)
    {
        var statusEvent = new AuthStateEvent(status, message, displayName);
        await _socketServer.BroadcastAuthStateAsync(statusEvent);
    }

    public void Dispose()
    {
        if (_disposed) return;

        _cts.Cancel();
        _prefillOperation.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _cts.Dispose();
        _api.Dispose();
        _socketServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _cacheFolderLock.Dispose();
        _disposed = true;

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Progress implementation that broadcasts updates via socket.
    /// </summary>
    internal sealed class SocketProgress : IPrefillProgress
    {
        private readonly DaemonLogSink _logSink;
        private readonly ConcurrentDictionary<string, long> _bytes = new();
        private readonly ConcurrentDictionary<string, long> _totals = new();
        public SocketServer? SocketServer { get; set; }
        private DateTime _lastProgressBroadcast = DateTime.MinValue;
        private static readonly TimeSpan BroadcastThrottle = TimeSpan.FromMilliseconds(250);

        internal SocketProgress(
            Action<string>? writeLine = null,
            DaemonLogLevel? minimumLevel = null)
        {
            _logSink = new DaemonLogSink(
                writeLine ?? (static message => Console.WriteLine(message)),
                minimumLevel ?? (AppConfig.VerboseLogs ? DaemonLogLevel.Debug : DaemonLogLevel.Info));
        }

        public void OnLog(LogLevel level, string message)
        {
            var daemonLevel = level switch
            {
                LogLevel.Debug => DaemonLogLevel.Debug,
                LogLevel.Info => DaemonLogLevel.Info,
                LogLevel.Warning => DaemonLogLevel.Warning,
                LogLevel.Error => DaemonLogLevel.Error,
                _ => throw new ArgumentOutOfRangeException(nameof(level), level, null)
            };
            var prefix = level == LogLevel.Warning ? "[WARN]" : $"[{level.ToString().ToUpperInvariant()}]";
            _logSink.Write(daemonLevel, $"{DateTime.UtcNow:HH:mm:ss} {prefix} {message}");
        }

        public void OnOperationStarted(string operationName)
        {
            if (operationName == "Prefill operation")
            {
                _bytes.Clear();
                _totals.Clear();
            }
            OnLog(LogLevel.Info, $"Starting: {operationName}");
        }

        public void OnOperationCompleted(string operationName, TimeSpan elapsed)
            => OnLog(LogLevel.Info, $"Completed: {operationName} ({elapsed.TotalSeconds:F2}s)");

        public void OnAppStarted(AppDownloadInfo app)
        {
            OnLog(LogLevel.Info, $"Downloading: {app.Name} ({app.AppId})");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                BytesDownloaded = 0,
                PercentComplete = 0,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnDownloadProgress(DownloadProgressInfo progress)
        {
            _bytes.AddOrUpdate(progress.AppId, progress.BytesDownloaded, (_, previous) => Math.Max(previous, progress.BytesDownloaded));
            _totals[progress.AppId] = progress.TotalBytes;
            var now = DateTime.UtcNow;

            // "preparing" is a single, low-frequency state-transition emit (one per product, before the
            // transfer loop) carrying the up-front total — never throttle it away, or the UI would miss the
            // "0 B / <total>" hand-off. Only the high-frequency "downloading" byte stream is throttled.
            var isDownloading = progress.State == "downloading";
            if (isDownloading)
            {
                if (now - _lastProgressBroadcast < BroadcastThrottle)
                    return;
                _lastProgressBroadcast = now;
            }

            var downloadedStr = FormatBytes(progress.BytesDownloaded);
            var totalStr = FormatBytes(progress.TotalBytes);
            var speedStr = FormatBytes((long)progress.BytesPerSecond) + "/s";
            OnLog(LogLevel.Info, $"{progress.AppName}: {progress.State} - {progress.PercentComplete:F1}% - {speedStr} - {downloadedStr} / {totalStr}");

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = progress.State,
                CurrentAppId = progress.AppId,
                CurrentAppName = progress.AppName,
                TotalBytes = progress.TotalBytes,
                BytesDownloaded = progress.BytesDownloaded,
                PercentComplete = progress.PercentComplete,
                BytesPerSecond = progress.BytesPerSecond,
                Elapsed = progress.Elapsed,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:F2} {sizes[order]}";
        }

        public void OnAppCompleted(AppDownloadInfo app, AppDownloadResult result)
        {
            OnLog(LogLevel.Info, $"Completed: {app.Name} - {result}");
            var bytesDownloaded = _bytes.GetValueOrDefault(app.AppId);
            var state = result == AppDownloadResult.AlreadyUpToDate ? "already_cached" : "app_completed";

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = state,
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = _totals.GetValueOrDefault(app.AppId, app.TotalBytes),
                BytesDownloaded = bytesDownloaded,
                Result = result.ToString(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnPrefillCompleted(PrefillSummary summary)
        {
            OnLog(LogLevel.Info, $"Prefill complete: {summary.UpdatedApps} updated, {summary.AlreadyUpToDate} up-to-date, {summary.FailedApps} failed");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = summary.FailedApps > 0 ? "failed" : "completed",
                TotalApps = summary.TotalApps,
                UpdatedApps = summary.UpdatedApps,
                AlreadyUpToDate = summary.AlreadyUpToDate,
                FailedApps = summary.FailedApps,
                TotalBytesTransferred = _bytes.Values.Sum(),
                TotalTime = summary.TotalTime,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnError(string message, Exception? exception = null)
        {
            OnLog(LogLevel.Error, message);
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "failed",
                ErrorMessage = message,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private void BroadcastProgress(PrefillProgressUpdate update)
        {
            if (SocketServer == null) return;

            var progressEvent = new ProgressEvent(update);
            _ = SocketServer.BroadcastProgressAsync(progressEvent);
        }
    }
}
