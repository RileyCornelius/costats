using System.Collections.Concurrent;
using costats.Application.Abstractions;
using costats.Application.Pulse;
using costats.Application.Settings;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace costats.Tests.Pulse;

public sealed class PulseOrchestratorTests
{
    [Fact]
    public async Task InitialRefresh_CompletesAtTheWaitLimitAndPublishesLateUsage()
    {
        var clock = new TestClock();
        var reading = new ProviderReading(null, null, "Ready", clock.UtcNow, ReadingConfidence.High, ReadingSource.Api);
        var pending = new TaskCompletionSource<ProviderReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claude = new TestSource(ProviderCatalog.Claude, _ => pending.Task);
        var disabled = new TestSource(ProviderCatalog.Cursor, _ => throw new InvalidOperationException());
        var codex = new TestSource(ProviderCatalog.Codex, _ => Task.FromResult(reading));
        var writer = new RecordingSnapshotWriter();
        var broadcaster = new PulseBroadcaster();
        var observer = new RecordingObserver();
        using var subscription = broadcaster.Subscribe(observer);
        using var orchestrator = CreateOrchestrator([codex, claude, disabled], clock, broadcaster, writer);

        try
        {
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Initial, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            var initial = Assert.Single(writer.States);
            Assert.False(initial.IsRefreshing);
            var timedOut = initial.Providers["claude"];
            Assert.Equal(ReadingAlert.QuotaUnavailable, timedOut.Alert);
            Assert.Equal("Usage check timed out", timedOut.StatusSummary);
            Assert.Null(timedOut.Usage);
            Assert.Same(reading, initial.Providers["codex"]);
            Assert.DoesNotContain("cursor", initial.Providers.Keys);
            Assert.Equal(0, disabled.ReadCount);
            Assert.Contains(observer.States, state => state.IsRefreshing &&
                state.Providers.Count == 1 && state.Providers.ContainsKey("codex"));

            await orchestrator.RefreshOnceAsync(RefreshTrigger.Manual, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(timedOut, writer.States.Last().Providers["claude"]);
            Assert.Equal(1, claude.ReadCount);
            Assert.False(claude.LastCancellationToken.IsCancellationRequested);
            pending.SetResult(reading);
            var completed = await writer.DeferredState.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(reading, completed.Providers["claude"]);
            Assert.Same(reading, completed.Providers["codex"]);
        }
        finally
        {
            pending.TrySetResult(reading);
        }
    }

    [Fact]
    public async Task ProviderRefresh_KeepsPreviousUsageAndLetsOtherProvidersRefreshWhileReadIsPending()
    {
        var clock = new TestClock();
        var usage = new UsagePulse("claude", clock.UtcNow, 20, 100, null, null, null, null, null, null);
        var previous = new ProviderReading(usage, null, "Ready", clock.UtcNow, ReadingConfidence.High, ReadingSource.Api);
        var next = previous with { Usage = usage with { SessionUsed = 45 } };
        var pending = new TaskCompletionSource<ProviderReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ProviderReading> response = Task.FromResult(previous);
        var claude = new TestSource(ProviderCatalog.Claude, _ => response);
        var codex = new TestSource(ProviderCatalog.Codex, _ => Task.FromResult(previous));
        var writer = new RecordingSnapshotWriter();
        var broadcaster = new PulseBroadcaster();
        using var orchestrator = CreateOrchestrator([claude, codex], clock, broadcaster, writer);

        try
        {
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Initial, CancellationToken.None);
            response = pending.Task;
            await orchestrator.RefreshProviderAsync("claude", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Scheduled, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            var checking = writer.States.Last().Providers["claude"];
            Assert.Equal(ReadingAlert.CheckInProgress, checking.Alert);
            Assert.Same(usage, checking.Usage);
            Assert.Equal(2, claude.ReadCount);
            Assert.Equal(2, codex.ReadCount);

            pending.SetResult(next);
            var completed = await writer.DeferredState.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(next, completed.Providers["claude"]);
        }
        finally
        {
            pending.TrySetResult(next);
        }
    }

    [Fact]
    public async Task ProviderRefresh_RequestedWhileReadIsPending_ReadsAgainAfterItCompletes()
    {
        var clock = new TestClock();
        var stale = new ProviderReading(null, null, "Old token", clock.UtcNow, ReadingConfidence.High, ReadingSource.Api);
        var fresh = stale with { StatusSummary = "New token" };
        var pending = new TaskCompletionSource<ProviderReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ProviderReading> response = Task.FromResult(stale);
        var claude = new TestSource(ProviderCatalog.Claude, _ => response);
        var writer = new RecordingSnapshotWriter();
        var broadcaster = new PulseBroadcaster();
        var observer = new RecordingObserver();
        using var subscription = broadcaster.Subscribe(observer);
        using var orchestrator = CreateOrchestrator([claude], clock, broadcaster, writer);

        try
        {
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Initial, CancellationToken.None);
            response = pending.Task;
            await orchestrator.RefreshProviderAsync("claude", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await orchestrator.RefreshProviderAsync("claude", CancellationToken.None, waitIfBusy: true).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, claude.ReadCount);

            response = Task.FromResult(fresh);
            pending.SetResult(stale);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!observer.States.Any(state => ReferenceEquals(state.Providers.GetValueOrDefault("claude"), fresh)) &&
                   DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(3, claude.ReadCount);
            Assert.Same(fresh, observer.States.Last().Providers["claude"]);
        }
        finally
        {
            pending.TrySetResult(stale);
        }
    }

    private static PulseOrchestrator CreateOrchestrator(
        IReadOnlyList<ISignalSource> sources, IClock clock, PulseBroadcaster broadcaster, RecordingSnapshotWriter writer) =>
        new(sources, new SourceSelector(NullLogger<SourceSelector>.Instance), clock, broadcaster, writer,
            Options.Create(new PulseOptions { ProviderWait = TimeSpan.FromMilliseconds(500) }),
            NullLogger<PulseOrchestrator>.Instance, new AppSettings());

    private sealed class TestSource(ProviderProfile profile, Func<CancellationToken, Task<ProviderReading>> read) : ISignalSource
    {
        public ProviderProfile Profile => profile;
        public int ReadCount { get; private set; }
        public CancellationToken LastCancellationToken { get; private set; }

        public Task<ProviderReading> ReadAsync(CancellationToken cancellationToken)
        {
            ReadCount++;
            LastCancellationToken = cancellationToken;
            return read(cancellationToken);
        }
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class RecordingSnapshotWriter : IPulseSnapshotWriter
    {
        public ConcurrentQueue<PulseState> States { get; } = new();
        public TaskCompletionSource<PulseState> DeferredState { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteAsync(PulseState state, CancellationToken cancellationToken)
        {
            States.Enqueue(state);
            if (state.Trigger == RefreshTrigger.Silent)
            {
                DeferredState.TrySetResult(state);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingObserver : IObserver<PulseState>
    {
        public ConcurrentQueue<PulseState> States { get; } = new();
        public void OnNext(PulseState state) => States.Enqueue(state);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
