namespace RiotPrefill.Handlers
{
    public sealed class DownloadHandler : IDisposable
    {
        private readonly IAnsiConsole _ansiConsole;
        private readonly HttpClient _client;
        private readonly RequestBudget _budget;
        private readonly string _operationId;
        private readonly int _maxConcurrency;
        private readonly RiotPrefill.Api.DownloadSettings _settings;
        public long BytesTransferred => Interlocked.Read(ref _bytesTransferred);

        // Bundles stream with ResponseHeadersRead, which puts the body outside HttpClient.Timeout, so each
        // read needs its own bound.  This caps the gap between chunks rather than the whole transfer, so a
        // large bundle can still take as long as it needs while a source that goes quiet gives up.
        private static readonly TimeSpan StalledReadTimeout = TimeSpan.FromSeconds(90);

        // How many requests the command-line run keeps in flight at once.
        private const int MaxConcurrentRequests = 20;

        private readonly string _currentCdn;

        // Optional structured-progress sink used when the handler is driven by the daemon API layer
        // (RiotPrefillApi). When null the handler behaves exactly like the interactive CLI path and
        // only renders Spectre progress. When set, it emits IPrefillProgress.OnDownloadProgress byte
        // updates so the socket can stream "downloading" events to lancache-manager.
        private readonly RiotPrefill.Api.IPrefillProgress _progress;
        private readonly string _progressAppId;
        private readonly string _progressAppName;

        // Cumulative bytes transferred across the whole queue (live byte progress for the API sink).
        private long _bytesTransferred;
        private long _queueTotalBytes;
        // Set by the first bundle of a download that arrives, in any pass, so a retry pass that gets nothing is not
        // reported as a source that never served.
        private volatile bool _anyRequestSucceeded;
        private readonly Stopwatch _progressTimer = new Stopwatch();

        /// <summary>
        /// The URL/IP Address where the Lancache has been detected.
        /// </summary>
        private string _lancacheAddress;

        public DownloadHandler(IAnsiConsole ansiConsole, Patchline product)
            : this(ansiConsole, product, null, null, null)
        {
        }

        /// <summary>
        /// Progress-aware constructor used by the daemon API. <paramref name="progress"/>,
        /// <paramref name="appId"/> and <paramref name="appName"/> let the handler emit structured
        /// byte-progress events for the current product. All three are optional; when omitted the
        /// handler runs exactly as the interactive CLI does.
        /// </summary>
        public DownloadHandler(IAnsiConsole ansiConsole, Patchline product, RiotPrefill.Api.IPrefillProgress progress, string appId, string appName)
            : this(ansiConsole, product, progress, appId, appName, new HttpClient(), null)
        {
        }

        internal DownloadHandler(IAnsiConsole ansiConsole, Patchline product, RiotPrefill.Api.IPrefillProgress progress, string appId, string appName, HttpClient httpClient, string lancacheAddress)
            : this(ansiConsole, product, progress, appId, appName, httpClient, lancacheAddress, null, "legacy",
                MaxConcurrentRequests, new RiotPrefill.Api.DownloadSettings(AppConfig.SkipDownloads,
                    AppConfig.DownloadWholeBundle, AppConfig.NoLocalCache, AppConfig.CacheDir))
        {
        }

        internal DownloadHandler(IAnsiConsole ansiConsole, Patchline product, RiotPrefill.Api.IPrefillProgress progress,
            string appId, string appName, HttpClient httpClient, string lancacheAddress, RequestBudget budget,
            string operationId, int maxConcurrency, RiotPrefill.Api.DownloadSettings settings)
        {
            _budget = budget;
            _operationId = operationId;
            _maxConcurrency = maxConcurrency;
            _settings = settings;
            _ansiConsole = ansiConsole;
            _progress = progress ?? RiotPrefill.Api.NullProgress.Instance;
            _progressAppId = appId ?? product.Value;
            _progressAppName = appName ?? product.Name;

            _client = httpClient;
            _lancacheAddress = lancacheAddress;
            if (!_client.DefaultRequestHeaders.UserAgent.Any())
            {
                _client.DefaultRequestHeaders.Add("User-Agent", "RiotNetwork/1.0.0");
            }

            //TODO this is ugly and I don't like having to determine which cdn like this.  Should probably be passed in with the download list.
            if (product == Patchline.LeagueOfLegends)
            {
                _currentCdn = AppConfig.RiotTriggerDomain;
            }
            if (product == Patchline.Valorant)
            {
                _currentCdn = "valorant.dyn.riotcdn.net";
            }
            if (product == Patchline.LegendsOfRuneterra)
            {
                _currentCdn = "bacon.dyn.riotcdn.net";
            }
            if (product == Patchline.TeamfightTactics)
            {
                _currentCdn = "teamfighttactics.dyn.riotcdn.net";
            }
        }

        public async Task InitializeAsync()
        {
            if (_lancacheAddress == null)
            {
                _lancacheAddress = await LancacheIpResolver.ResolveLancacheIpAsync(_ansiConsole, _currentCdn);
            }
        }

        /// <summary>
        /// Attempts to download all queued requests.  If all downloads are successful, will return true.
        /// In the case of any failed downloads, the failed downloads will be retried up to 3 times.  If the downloads fail 3 times, then
        /// false will be returned
        /// </summary>
        /// <param name="forceRecache">When true, every try, the retries included, asks the cache to fetch its copy again.</param>
        /// <returns>True if all downloads succeeded.  False if any downloads failed 3 times in a row.</returns>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1068:CancellationToken parameters must come last",
            Justification = "The optional Force flag follows the existing cancellation parameter to preserve positional callers.")]
        public async Task<bool> DownloadQueuedChunksAsync(List<Request> queuedRequests, CancellationToken cancellationToken = default,
            bool forceRecache = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_settings.SkipDownloads) return true;
            await InitializeAsync();

            // Emit the up-front "preparing" total so the daemon UI can show "0 B / <total>" before
            // the first byte flows. No-op when running interactively (NullProgress).
            _queueTotalBytes = queuedRequests.Sum(e => e.TotalBytes2);
            _bytesTransferred = 0;
            _anyRequestSucceeded = false;
            _progressTimer.Restart();
            _progress.OnDownloadProgress(new RiotPrefill.Api.DownloadProgressInfo
            {
                AppId = _progressAppId,
                AppName = _progressAppName,
                BytesDownloaded = 0,
                TotalBytes = _queueTotalBytes,
                Elapsed = _progressTimer.Elapsed,
                State = "preparing"
            });

            int retryCount = 0;
            var failedRequests = new ConcurrentBag<Request>();
            await _ansiConsole.CreateSpectreProgress(TransferSpeedUnit.Bits).StartAsync(async ctx =>
            {
                // Run the initial download
                var attemptedCount = queuedRequests.Count;
                failedRequests = await AttemptDownloadAsync(ctx, "Downloading..", queuedRequests, forceRecache, cancellationToken);

                // Handle any failed requests.  When nothing at all got through, the source is down rather
                // than individual bundles being flaky, so retrying the same list against it only multiplies
                // the time spent before the user is told.  A retry goes through the cache like the first try,
                // so a copy the cache already holds serves it; only a Force run asks the cache to fetch again.
                while (failedRequests.Any() && failedRequests.Count < attemptedCount && retryCount < 2)
                {
                    retryCount++;
                    attemptedCount = failedRequests.Count;
                    failedRequests = await AttemptDownloadAsync(ctx, $"Retrying  {retryCount}..", failedRequests.ToList(), forceRecache, cancellationToken);
                }
            });

            // Handling final failed requests
            if (failedRequests.IsEmpty)
            {
                return true;
            }

            _ansiConsole.LogMarkupError($"Download failed! {LightYellow(failedRequests.Count)} requests failed unexpectedly, see {LightYellow("app.log")} for more details.");
            _ansiConsole.WriteLine();

            return false;
        }

        //TODO I don't like the number of parameters here, should maybe rethink the way this is written.
        /// <summary>
        /// Attempts to download the specified requests.  Returns a list of any requests that have failed for any reason.
        /// </summary>
        /// <param name="forceRecache">When specified, will cause the cache to delete the existing cached data for a request, and re-download it again.</param>
        /// <returns>A list of failed requests</returns>
        public async Task<ConcurrentBag<Request>> AttemptDownloadAsync(ProgressContext ctx, string taskTitle, List<Request> requestsToDownload, bool forceRecache = false, CancellationToken cancellationToken = default)
        {
            // Route every request through the resolved lancache server (URL-rewrite + Host-header spoof).
            // Without this the request connects straight to the public CDN IP and the cache is bypassed.
            if (string.IsNullOrEmpty(_lancacheAddress))
            {
                throw new InvalidOperationException(
                    $"Lancache address has not been resolved for CDN '{_currentCdn}'. Cannot route downloads through the cache.");
            }

            double requestTotalSize = requestsToDownload.Sum(e => e.TotalBytes2);
            var progressTask = ctx.AddTask(taskTitle, new ProgressTaskSettings { MaxValue = requestTotalSize });

            // The stall timeout bounds one request, not the walk, so a cache that stopped answering would cost that
            // timeout on every request still queued.  Two full batches of the run's limit failing in a row, before or
            // after a success, is a source that stopped serving, so the rest of the queue is abandoned.  Two batches
            // rather than one, because one batch in flight can fail together on one bad moment and then recover.
            // "In a row" is in the order requests finish; any success starts the count again.
            var failedRequests = new ConcurrentBag<Request>();
            var consecutiveFailures = 0;
            // Holds 0 while the source serves, and the failure count that tripped the check once it does not.
            var sourceIsDown = 0;

            // The budget holds requests in flight to the run's current limit, which can be raised while the run
            // goes on; a pool sized from the start value would leave a raised limit with no workers to use it.
            var workers = _budget == null ? _maxConcurrency : _budget.MaxConcurrentRequests;
            await Parallel.ForEachAsync(requestsToDownload, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken }, body: async (request, ct) =>
            {
                if (Volatile.Read(ref sourceIsDown) != 0)
                {
                    failedRequests.Add(request);
                    return;
                }

                // Two batches of the run's start limit until a permit is held, for a request that fails before it takes one.
                var failuresBeforeSourceIsDown = _maxConcurrency * 2;
                IDisposable permit = null;
                try
                {
                    // Connect to the lancache server (so it can cache), but keep the real CDN host name as the
                    // Host header so lancache keys/serves the cached object correctly.
                    var url = $"http://{_lancacheAddress}/channels/public/bundles/{request.BundleKey.ToUpper()}.bundle";
                    if (forceRecache)
                    {
                        url += "?nocache=1";
                    }
                    using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
                    requestMessage.Headers.Host = _currentCdn;

                    BuildRangeHeader(request, requestMessage);

                    permit = _budget == null ? null : await _budget.AcquireAsync(_operationId, _maxConcurrency, ct);

                    // The pool is wider than the run's limit, so a worker can wait out both batches for its permit.
                    if (Volatile.Read(ref sourceIsDown) != 0)
                    {
                        failedRequests.Add(request);
                        return;
                    }

                    // Two batches of the run's current limit, read while this request's permit keeps the run's queue in
                    // the budget, so a limit changed mid-run moves the threshold with it.
                    failuresBeforeSourceIsDown = (_budget == null ? _maxConcurrency : _budget.LimitFor(_operationId)) * 2;

                    using var response = await _client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, ct);
                    using Stream responseStream = await response.Content.ReadAsStreamAsync(ct);
                    response.EnsureSuccessStatusCode();

                    // Don't save the data anywhere, so we don't have to waste time writing it to disk.
                    var buffer = new byte[4096];
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    long received = 0;
                    while (true)
                    {
                        deadline.CancelAfter(StalledReadTimeout);
                        int read;
                        try { read = await responseStream.ReadAsync(buffer, deadline.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
                        {
                            throw new TimeoutException("Riot content response stopped sending bytes.");
                        }
                        if (read == 0) break;
                        received += read;
                        var transferred = Interlocked.Add(ref _bytesTransferred, read);
                        progressTask.Increment(read);
                        _progress.OnDownloadProgress(new RiotPrefill.Api.DownloadProgressInfo
                        {
                            AppId = _progressAppId,
                            AppName = _progressAppName,
                            BytesDownloaded = transferred,
                            TotalBytes = _queueTotalBytes,
                            BytesPerSecond = _progressTimer.Elapsed.TotalSeconds > 0
                                ? transferred / _progressTimer.Elapsed.TotalSeconds : 0,
                            Elapsed = _progressTimer.Elapsed,
                            State = "downloading"
                        });
                    }

                    // A whole bundle is good once it reaches the last byte a file needs: what follows is chunks no file names
                    // and the bundle's own table.  An answer longer than asked for misses nothing.
                    long needed = _settings.DownloadWholeBundle ? request.ByteRanges[^1].Upper + 1 : request.TotalBytes2;
                    if (received < needed)
                    {
                        throw new IOException("The bundle response ended before its expected length.");
                    }

                    _anyRequestSucceeded = true;
                    Volatile.Write(ref consecutiveFailures, 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // User-initiated cancel: propagate so Parallel.ForEachAsync stops and the caller treats
                    // it as a cancellation rather than a per-request failure.  The token check is what makes
                    // that true: HttpClient reports its own request timeout as a TaskCanceledException, which
                    // derives from this type, so without the filter a source that goes quiet would be
                    // rethrown as a user cancel and never counted as a failed request.
                    throw;
                }
                catch (TimeoutException)
                {
                    _ansiConsole.LogMarkupError($"Request stalled, no data for {StalledReadTimeout.TotalSeconds} seconds {request.ToString()}");
                    RecordFailure();
                }
                catch (Exception)
                {
                    _ansiConsole.LogMarkupError($"Request failed {request.ToString()}");
                    RecordFailure();
                }
                finally
                {
                    // Returned after the failure is counted, so the request that takes this permit next sees the
                    // source judged down instead of being sent.
                    permit?.Dispose();
                }

                // One failed entry and one step of the failures in a row per request.
                void RecordFailure()
                {
                    failedRequests.Add(request);
                    if (Interlocked.Increment(ref consecutiveFailures) >= failuresBeforeSourceIsDown)
                    {
                        Interlocked.CompareExchange(ref sourceIsDown, failuresBeforeSourceIsDown, 0);
                    }
                }
            });


            // Making sure the progress bar is always set to its max value, in-case some unexpected error leaves the progress bar showing as unfinished
            progressTask.Increment(progressTask.MaxValue);

            // Only a download in which nothing arrived, in this pass or an earlier one, throws.  After a success, or
            // after any byte of a request that then stalled, the source did serve, so the failed and abandoned requests
            // go back to the caller, which retries them or fails the download.
            if (Volatile.Read(ref sourceIsDown) != 0 && !_anyRequestSucceeded && BytesTransferred == 0)
            {
                throw new TimeoutException(
                    $"Gave up downloading from {_lancacheAddress}.  The first {Volatile.Read(ref sourceIsDown)} requests for {_currentCdn} all failed " +
                    "and not one byte arrived, so the rest of the queue was abandoned rather than waiting on every remaining file.  " +
                    "Check that the cache is running and that it can reach the internet.");
            }

            return failedRequests;
        }

        private void BuildRangeHeader(Request request, HttpRequestMessage requestMessage)
        {
            if (_settings.DownloadWholeBundle)
            {
                return;
            }

            if (request.ByteRanges == null || request.ByteRanges.Count == 0)
            {
                // Single range
                requestMessage.Headers.Range = new RangeHeaderValue(request.LowerByteRange, request.UpperByteRange);
            }
            else
            {
                // Multiple combined
                var joined = String.Join(",", request.ByteRanges.Select(e => e.ToString()));
                requestMessage.Headers.Add("Range", $"bytes={joined}");
            }
        }

        public void Dispose()
        {
            _client?.Dispose();
        }
    }
}
