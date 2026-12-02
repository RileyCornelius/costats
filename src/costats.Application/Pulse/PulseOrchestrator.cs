using costats.Application.Abstractions;
using costats.Application.Settings;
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
    private readonly AppSettings _settings;
    private readonly TimeSpan _providerWait;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly HashSet<string> _pendingProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _refreshAfterPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _intervalLock = new();

    private TimeSpan _refreshInterval;
    private CancellationTokenSource? _timerCts;
    private PulseState? _lastState;
    private bool _hasCompletedRefresh;

    public PulseOrchestrator(
        IEnumerable<ISignalSource> sources,
        ISourceSelector selector,
        IClock clock,
        PulseBroadcaster broadcaster,
        IPulseSnapshotWriter snapshotWriter,
        IOptions<PulseOptions> options,
        ILogger<PulseOrchestrator> logger,
        AppSettings settings)
    {
        _sources = sources;
        _selector = selector;
        _clock = clock;
        _broadcaster = broadcaster;
        _snapshotWriter = snapshotWriter;
        _refreshInterval = options.Value.RefreshInterval;
        _providerWait = options.Value.ProviderWait;
        _logger = logger;
        _settings = settings;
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
            if (ShouldShowLoading(trigger))
            {
                PublishRefreshing(trigger);
            }

            var byProvider = _sources
                .Where(source => _settings.IsProviderEnabled(source.Profile.ProviderId))
                .GroupBy(source => source.Profile.ProviderId, StringComparer.OrdinalIgnoreCase);

            var providerReads = new Dictionary<string, ProviderReading>(StringComparer.OrdinalIgnoreCase);
            foreach (var providerSources in byProvider)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var providerId = providerSources.Key;
                var reading = await ReadProviderAsync(providerId, providerSources.ToList(), cancellationToken).ConfigureAwait(false);
                providerReads[providerId] = reading;

                if (!_hasCompletedRefresh)
                {
                    var progress = new Dictionary<string, ProviderReading>(providerReads, StringComparer.OrdinalIgnoreCase);
                    PublishState(new PulseState(progress, _clock.UtcNow, [], true, trigger));
                }
            }

            var state = new PulseState(providerReads, _clock.UtcNow, [], false, trigger);
            _hasCompletedRefresh = true;
            PublishState(state);
            await WriteSnapshotAsync(state, cancellationToken).ConfigureAwait(false);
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
            PublishState(state);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<ProviderReading> ReadProviderAsync(
        string providerId,
        IReadOnlyList<ISignalSource> sources,
        CancellationToken cancellationToken)
    {
        var previous = _lastState?.Providers.GetValueOrDefault(providerId);
        if (_pendingProviders.Contains(providerId))
        {
            return previous ?? CreateTimedOutReading();
        }

        var read = Task.Run(() => _selector.SelectAsync(providerId, sources, cancellationToken), cancellationToken);
        try
        {
            var reading = await read.WaitAsync(_providerWait, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return reading;
        }
        catch (TimeoutException) when (!read.IsFaulted)
        {
            _logger.LogInformation("Usage check for {ProviderId} exceeded its {ProviderWait} wait limit", providerId, _providerWait);
            TrackPendingRead(providerId, read, previous, cancellationToken);
            return previous is null
                ? CreateTimedOutReading()
                : previous with
                {
                    StatusSummary = "Usage check still running",
                    Alert = ReadingAlert.CheckInProgress
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TrackPendingRead(providerId, read, previous, cancellationToken);
            throw;
        }
    }

    private ProviderReading CreateTimedOutReading() =>
        new(null, null, "Usage check timed out", _clock.UtcNow,
            ReadingConfidence.Unknown, ReadingSource.Unknown, ReadingAlert.QuotaUnavailable);

    private void TrackPendingRead(string providerId, Task<ProviderReading> read, ProviderReading? previous, CancellationToken cancellationToken)
    {
        _pendingProviders.Add(providerId);
        _ = PublishCompletedReadAsync(providerId, read, previous, cancellationToken);
    }

    private async Task PublishCompletedReadAsync(
        string providerId, Task<ProviderReading> read, ProviderReading? previous, CancellationToken cancellationToken)
    {
        ProviderReading? reading;
        try
        {
            reading = await read.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                reading = previous;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            reading = previous;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Usage check failed for {ProviderId}", providerId);
            reading = (previous ?? new ProviderReading(null, null, null, _clock.UtcNow,
                ReadingConfidence.Unknown, ReadingSource.Unknown)) with
            {
                StatusSummary = "Usage check failed",
                Alert = ReadingAlert.QuotaUnavailable
            };
        }

        try
        {
            bool refreshAgain;
            await _refreshGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _pendingProviders.Remove(providerId);
                refreshAgain = _refreshAfterPending.Remove(providerId);
                if (reading is not null && _settings.IsProviderEnabled(providerId))
                {
                    var state = PublishProviderReading(providerId, reading);
                    await WriteSnapshotAsync(state, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _refreshGate.Release();
            }

            if (refreshAgain && !cancellationToken.IsCancellationRequested)
            {
                await RefreshProviderAsync(providerId, cancellationToken, waitIfBusy: true).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not publish usage for {ProviderId}", providerId);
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
            if (!_settings.IsProviderEnabled(providerId))
            {
                return;
            }

            if (_pendingProviders.Contains(providerId))
            {
                // A requested check, such as after a token change, must not be lost behind one that started earlier.
                if (waitIfBusy)
                {
                    _refreshAfterPending.Add(providerId);
                }

                return;
            }

            var providerSources = _sources
                .Where(s => s.Profile.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (providerSources.Count == 0)
            {
                _logger.LogWarning("No sources found for provider {ProviderId}", providerId);
                return;
            }

            var reading = await ReadProviderAsync(providerId, providerSources, cancellationToken).ConfigureAwait(false);
            PublishProviderReading(providerId, reading);

            _logger.LogDebug("Silent refresh updated {ProviderId}", providerId);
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

    private PulseState PublishProviderReading(string providerId, ProviderReading reading)
    {
        var providers = new Dictionary<string, ProviderReading>(
            _lastState?.Providers ?? new Dictionary<string, ProviderReading>(),
            StringComparer.OrdinalIgnoreCase)
        {
            [providerId] = reading
        };

        var state = new PulseState(providers, _clock.UtcNow, [], false, RefreshTrigger.Silent);
        PublishState(state);
        return state;
    }

    private void PublishState(PulseState state)
    {
        _lastState = state;
        _broadcaster.Publish(state);
    }

    private async Task WriteSnapshotAsync(PulseState state, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await _snapshotWriter.WriteAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the usage snapshot");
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

    private bool ShouldShowLoading(RefreshTrigger trigger)
    {
        return trigger == RefreshTrigger.Manual || (trigger == RefreshTrigger.Initial && !_hasCompletedRefresh);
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
