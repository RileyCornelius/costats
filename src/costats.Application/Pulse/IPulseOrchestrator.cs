using costats.Core.Pulse;

namespace costats.Application.Pulse;

public interface IPulseOrchestrator
{
    IObservable<PulseState> PulseStream { get; }

    Task RefreshOnceAsync(RefreshTrigger trigger, CancellationToken cancellationToken);

    /// <summary>
    /// Silently refresh a specific provider (no loading indicator). Skipped when another
    /// refresh is running unless <paramref name="waitIfBusy"/> is set.
    /// </summary>
    Task RefreshProviderAsync(string providerId, CancellationToken cancellationToken, bool waitIfBusy = false);

    void UpdateRefreshInterval(TimeSpan interval);
}
