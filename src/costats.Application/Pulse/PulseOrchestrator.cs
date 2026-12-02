using costats.Application.Abstractions;
using costats.Core.Pulse;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace costats.Application.Pulse;

public sealed class PulseOrchestrator : BackgroundService, IPulseOrchestrator
{
    private readonly IEnumerable<ISignalSource> _sources;
    private readonly ISourceSelector _selector;
    private readonly IClock _clock;
    private readonly PulseBroadcaster _broadcaster;
    private readonly IPulseSnapshotWriter _snapshotWriter;
    private readonly ILogger<PulseOrchestrator> _logger;
    private readonly TimeSpan _initialProviderTimeout;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _intervalLock = new();

    private TimeSpan _refreshInterval;
    private CancellationTokenSource? _timerCts;
    private PulseState? _lastState;
    private bool _hasSuccessfulLoad;

    public PulseOrchestrator(
        IEnumerable<ISignalSource> sources,
        ISourceSelector selector,
        IClock clock,
        PulseBroadcaster broadcaster,
        IPulseSnapshotWriter snapshotWriter,
        IOptions<PulseOptions> options,
        ILogger<PulseOrchestrator> logger)
    {
        _sources = sources;
        _selector = selector;
        _clock = clock;
        _broadcaster = broadcaster;
        _snapshotWriter = snapshotWriter;
        _refreshInterval = options.Value.RefreshInterval;
        _initialProviderTimeout = options.Value.InitialProviderTimeout;
        _logger = logger;
    }

    public IObservable<PulseState> PulseStream => _broadcaster;

    public void UpdateRefreshInterval(TimeSpan interval)
    {
        lock (_intervalLock)
        {
            _refreshInterval = interval;
            try { _timerCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _logger.LogInformation("Refresh interval updated to {Interval}", interval);
    }

    public async Task RefreshOnceAsync(RefreshTrigger trigger, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ShouldShowShimmer(trigger))
            {
                PublishRefreshing(trigger);
            }

            var byProvider = _sources
                .GroupBy(source => source.Profile.ProviderId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ISignalSource>)group.ToList());

            var errors = new List<string>();

            // Keep provider reads sequential to avoid overlapping heavy file scans.
            var providerReads = new Dictionary<string, ProviderReading>(StringComparer.OrdinalIgnoreCase);
            foreach (var (providerId, providerSources) in byProvider)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reading = _hasSuccessfulLoad
                    ? await _selector.SelectAsync(providerId, providerSources, cancellationToken).ConfigureAwait(false)
                    : await ReadInitialProviderAsync(providerId, providerSources, cancellationToken).ConfigureAwait(false);
                providerReads[providerId] = reading;
            }

            var state = new PulseState(providerReads, _clock.UtcNow, errors, false, trigger);
            _lastState = state;
            _hasSuccessfulLoad = true;
            _broadcaster.Publish(state);
            await _snapshotWriter.WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pulse refresh failed");
            var state = new PulseState(
                _lastState?.Providers ?? new Dictionary<string, ProviderReading>(StringComparer.OrdinalIgnoreCase),
                _clock.UtcNow,
                new[] { ex.Message },
                IsRefreshing: false,
                trigger);
            _lastState ??= state;
            _broadcaster.Publish(state);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<ProviderReading> ReadInitialProviderAsync(
        string providerId,
        IReadOnlyList<ISignalSource> sources,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_initialProviderTimeout);
        var startupToken = timeout.Token;

        try
        {
            var read = Task.Run(() => _selector.SelectAsync(providerId, sources, startupToken), startupToken);
            var reading = await read.WaitAsync(startupToken).ConfigureAwait(false);
            startupToken.ThrowIfCancellationRequested();
            return reading;
        }
        catch (OperationCanceledException) when (startupToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Initial usage check for {ProviderId} timed out after {Timeout}", providerId, _initialProviderTimeout);
            return new ProviderReading(
                Usage: null,
                Identity: null,
                StatusSummary: "Usage check timed out",
                CapturedAt: _clock.UtcNow,
                Confidence: ReadingConfidence.Unknown,
                Source: ReadingSource.Unknown);
        }
    }

    public async Task RefreshProviderAsync(string providerId, CancellationToken cancellationToken, bool waitIfBusy = false)
    {
        if (waitIfBusy)
        {
            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Skipping silent refresh for {ProviderId} - refresh already in progress", providerId);
            return;
        }

        try
        {
            var providerSources = _sources
                .Where(s => s.Profile.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (providerSources.Count == 0)
            {
                _logger.LogWarning("No sources found for provider {ProviderId}", providerId);
                return;
            }

            var reading = await _selector.SelectAsync(providerId, providerSources, cancellationToken).ConfigureAwait(false);

            // Merge with existing state
            var existingProviders = _lastState?.Providers
                ?? new Dictionary<string, ProviderReading>(StringComparer.OrdinalIgnoreCase);

            var updatedProviders = new Dictionary<string, ProviderReading>(existingProviders, StringComparer.OrdinalIgnoreCase)
            {
                [providerId] = reading
            };

            var state = new PulseState(updatedProviders, _clock.UtcNow, Array.Empty<string>(), false, RefreshTrigger.Silent);
            _lastState = state;
            _broadcaster.Publish(state);

            _logger.LogDebug("Silent refresh completed for {ProviderId}", providerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Silent refresh failed for {ProviderId}", providerId);
            // Silent refresh failures are non-blocking - don't propagate
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RefreshOnceAsync(RefreshTrigger.Initial, stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan currentInterval;
                lock (_intervalLock)
                {
                    currentInterval = _refreshInterval;
                    _timerCts?.Dispose();
                    _timerCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                }

                try
                {
                    using var timer = new PeriodicTimer(currentInterval);
                    while (await timer.WaitForNextTickAsync(_timerCts.Token).ConfigureAwait(false))
                    {
                        await RefreshOnceAsync(RefreshTrigger.Scheduled, _timerCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Timer was cancelled due to interval change, restart with new interval
                    _logger.LogDebug("Restarting timer with new interval");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "PulseOrchestrator crashed");
            throw;
        }
    }

    private bool ShouldShowShimmer(RefreshTrigger trigger)
    {
        return trigger == RefreshTrigger.Manual || (trigger == RefreshTrigger.Initial && !_hasSuccessfulLoad);
    }

    private void PublishRefreshing(RefreshTrigger trigger)
    {
        // Show last known good state with loading indicator
        var baseState = _lastState ?? new PulseState(
            new Dictionary<string, ProviderReading>(StringComparer.OrdinalIgnoreCase),
            _clock.UtcNow,
            Array.Empty<string>(),
            true,
            trigger);

        var refreshing = baseState with
        {
            IsRefreshing = true,
            Trigger = trigger,
            LastRefresh = _clock.UtcNow
        };

        _broadcaster.Publish(refreshing);
    }

    public override void Dispose()
    {
        lock (_intervalLock)
        {
            _timerCts?.Dispose();
            _timerCts = null;
        }

        _refreshGate.Dispose();
        base.Dispose();
    }
}
