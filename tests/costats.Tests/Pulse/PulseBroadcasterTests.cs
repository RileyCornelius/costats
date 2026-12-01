using costats.Application.Pulse;
using costats.Core.Pulse;
using Xunit;

namespace costats.Tests.Pulse;

public sealed class PulseBroadcasterTests
{
    [Fact]
    public void Subscribe_ReplaysLatestState()
    {
        var broadcaster = new PulseBroadcaster();
        broadcaster.Publish(State(isRefreshing: true));
        var latest = State(isRefreshing: false);
        broadcaster.Publish(latest);

        var observer = new RecordingObserver();
        using var _ = broadcaster.Subscribe(observer);

        Assert.Same(latest, Assert.Single(observer.States));
    }

    [Fact]
    public void Subscribe_WithoutPublishedState_ReplaysNothing()
    {
        var broadcaster = new PulseBroadcaster();
        var observer = new RecordingObserver();

        using var _ = broadcaster.Subscribe(observer);

        Assert.Empty(observer.States);
    }

    [Fact]
    public void Publish_DeliversToEverySubscriberInOrder()
    {
        var broadcaster = new PulseBroadcaster();
        var first = new RecordingObserver();
        var second = new RecordingObserver();
        using var a = broadcaster.Subscribe(first);
        using var b = broadcaster.Subscribe(second);
        var states = new[] { State(true), State(false), State(true) };

        foreach (var state in states)
        {
            broadcaster.Publish(state);
        }

        Assert.Equal(states, first.States);
        Assert.Equal(states, second.States);
    }

    [Fact]
    public void Dispose_StopsDelivery()
    {
        var broadcaster = new PulseBroadcaster();
        var observer = new RecordingObserver();
        var subscription = broadcaster.Subscribe(observer);

        subscription.Dispose();
        subscription.Dispose();
        broadcaster.Publish(State(false));

        Assert.Empty(observer.States);
    }

    [Fact]
    public async Task Publish_DuringReplay_IsDeliveredAfterTheReplayedState()
    {
        var broadcaster = new PulseBroadcaster();
        var older = State(isRefreshing: true);
        var newer = State(isRefreshing: false);
        broadcaster.Publish(older);

        using var replayEntered = new ManualResetEventSlim();
        using var releaseReplay = new ManualResetEventSlim();
        var observer = new RecordingObserver(state =>
        {
            if (ReferenceEquals(state, older))
            {
                replayEntered.Set();
                releaseReplay.Wait(TimeSpan.FromSeconds(10));
            }
        });

        var subscribe = Task.Run(() => broadcaster.Subscribe(observer));
        Assert.True(replayEntered.Wait(TimeSpan.FromSeconds(10)));

        var publish = Task.Run(() => broadcaster.Publish(newer));
        await Task.Delay(100);
        Assert.False(publish.IsCompleted);

        releaseReplay.Set();
        await Task.WhenAll(subscribe, publish).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { older, newer }, observer.States);
    }

    private static PulseState State(bool isRefreshing) => new(
        new Dictionary<string, ProviderReading>(),
        DateTimeOffset.UtcNow,
        [],
        isRefreshing,
        default);

    private sealed class RecordingObserver(Action<PulseState>? onNext = null) : IObserver<PulseState>
    {
        private readonly object _gate = new();
        private readonly List<PulseState> _states = new();

        public IReadOnlyList<PulseState> States
        {
            get
            {
                lock (_gate)
                {
                    return _states.ToArray();
                }
            }
        }

        public void OnNext(PulseState value)
        {
            onNext?.Invoke(value);
            lock (_gate)
            {
                _states.Add(value);
            }
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
