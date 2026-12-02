using costats.Application.Abstractions;
using costats.Application.Pulse;
using costats.Core.Pulse;
using costats.Infrastructure.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace costats.Tests.Pulse;

public sealed class PulseOrchestratorTests
{
    [Fact]
    public async Task InitialRefresh_CompletesWithOtherProviders_WhenOneProviderStalls()
    {
        var clock = new TestClock();
        var reading = new ProviderReading(null, null, "Ready", clock.UtcNow, ReadingConfidence.High, ReadingSource.Api);
        var pending = new TaskCompletionSource<ProviderReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingSnapshotWriter();
        using var orchestrator = new PulseOrchestrator(
            [new TestSource(ProviderCatalog.Claude, pending.Task), new TestSource(ProviderCatalog.Codex, Task.FromResult(reading))],
            new SourceSelector(NullLogger<SourceSelector>.Instance), clock, new PulseBroadcaster(), writer,
            Options.Create(new PulseOptions { InitialProviderTimeout = TimeSpan.FromMilliseconds(200) }),
            NullLogger<PulseOrchestrator>.Instance);

        try
        {
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Initial, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            var initial = Assert.Single(writer.States);
            Assert.False(initial.IsRefreshing);
            Assert.Equal("Usage check timed out", initial.Providers["claude"].StatusSummary);
            Assert.Same(reading, initial.Providers["codex"]);

            pending.SetResult(reading);
            await orchestrator.RefreshOnceAsync(RefreshTrigger.Scheduled, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(reading, writer.States[1].Providers["claude"]);
        }
        finally
        {
            pending.TrySetResult(reading);
        }
    }

    private sealed class TestSource(ProviderProfile profile, Task<ProviderReading> reading) : ISignalSource
    {
        public ProviderProfile Profile => profile;

        public Task<ProviderReading> ReadAsync(CancellationToken cancellationToken) => reading;
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class RecordingSnapshotWriter : IPulseSnapshotWriter
    {
        public List<PulseState> States { get; } = [];

        public Task WriteAsync(PulseState state, CancellationToken cancellationToken)
        {
            States.Add(state);
            return Task.CompletedTask;
        }
    }
}
