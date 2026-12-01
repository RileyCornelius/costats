using costats.Core.Pulse;

namespace costats.Application.Pulse;

/// <summary>
/// Fans pulse states out to observers and replays the latest state to each new subscriber.
/// Replay and publishes are delivered under one lock, so every observer sees states in publish order.
/// Observers must return quickly from <see cref="IObserver{T}.OnNext"/> (e.g. by dispatching the work).
/// </summary>
public sealed class PulseBroadcaster : IObservable<PulseState>
{
    private readonly object _gate = new();
    private readonly List<IObserver<PulseState>> _observers = new();
    private PulseState? _latest;

    public IDisposable Subscribe(IObserver<PulseState> observer)
    {
        if (observer is null)
        {
            throw new ArgumentNullException(nameof(observer));
        }

        lock (_gate)
        {
            _observers.Add(observer);
            if (_latest is not null)
            {
                observer.OnNext(_latest);
            }
        }

        return new Subscription(this, observer);
    }

    public void Publish(PulseState state)
    {
        lock (_gate)
        {
            _latest = state;
            foreach (var observer in _observers.ToArray())
            {
                observer.OnNext(state);
            }
        }
    }

    private void Unsubscribe(IObserver<PulseState> observer)
    {
        lock (_gate)
        {
            _observers.Remove(observer);
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly PulseBroadcaster _owner;
        private IObserver<PulseState>? _observer;

        public Subscription(PulseBroadcaster owner, IObserver<PulseState> observer)
        {
            _owner = owner;
            _observer = observer;
        }

        public void Dispose()
        {
            var observer = Interlocked.Exchange(ref _observer, null);
            if (observer is not null)
            {
                _owner.Unsubscribe(observer);
            }
        }
    }
}
