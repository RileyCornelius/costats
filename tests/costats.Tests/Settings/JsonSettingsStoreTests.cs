using costats.Application.Settings;
using costats.Infrastructure.Settings;
using Xunit;

namespace costats.Tests.Settings;

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "costats-tests", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "settings.json");

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTrips()
    {
        var store = new JsonSettingsStore(SettingsPath);

        await store.SaveAsync(
            new AppSettings
            {
                ClaudeEnabled = false,
                RefreshMinutes = 10
            },
            CancellationToken.None);
        var loaded = await store.LoadAsync(CancellationToken.None);

        Assert.False(loaded.ClaudeEnabled);
        Assert.Equal(10, loaded.RefreshMinutes);
    }

    [Theory]
    [InlineData("\"Tabbed\"")]
    [InlineData("\"Overview\"")]
    [InlineData("0")]
    public async Task LoadAsync_ThenSaveAsync_RemovesLegacyDisplayMode(string legacyMode)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(SettingsPath, $$"""
            { "widgetDisplayMode": {{legacyMode}}, "refreshMinutes": 3, "providerOrder": ["codex", "claude"] }
            """);

        var store = new JsonSettingsStore(SettingsPath);
        var settings = await store.LoadAsync(CancellationToken.None);
        await store.SaveAsync(settings, CancellationToken.None);

        Assert.Equal(3, settings.RefreshMinutes);
        Assert.Equal(["codex", "claude"], settings.ProviderOrder);
        Assert.DoesNotContain("widgetDisplayMode", await File.ReadAllTextAsync(SettingsPath));
    }

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTripsProviderOrder()
    {
        var store = new JsonSettingsStore(SettingsPath);

        await store.SaveAsync(new AppSettings { ProviderOrder = ["cursor", "claude"] }, CancellationToken.None);
        var loaded = await store.LoadAsync(CancellationToken.None);

        Assert.Equal(["cursor", "claude"], loaded.ProviderOrder);
    }

    [Fact]
    public async Task LoadAsync_FileWithoutProviderOrder_LeavesItNull()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(SettingsPath, """{ "refreshMinutes": 3, "claudeEnabled": true }""");

        var loaded = await new JsonSettingsStore(SettingsPath).LoadAsync(CancellationToken.None);

        Assert.Equal(3, loaded.RefreshMinutes);
        Assert.Null(loaded.ProviderOrder);
    }

    [Fact]
    public async Task SaveAsync_OverlappingCalls_AllSucceedAndLastWins()
    {
        var store = new JsonSettingsStore(SettingsPath);
        var settings = new AppSettings();

        var saves = new List<Task>();
        for (var minutes = 1; minutes <= 30; minutes++)
        {
            settings.RefreshMinutes = minutes;
            saves.Add(store.SaveAsync(settings, CancellationToken.None));
        }

        await Task.WhenAll(saves);
        var loaded = await new JsonSettingsStore(SettingsPath).LoadAsync(CancellationToken.None);

        Assert.Equal(30, loaded.RefreshMinutes);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public async Task SaveAsync_WritesSnapshotTakenAtCallTime()
    {
        var store = new JsonSettingsStore(SettingsPath);
        var settings = new AppSettings { RefreshMinutes = 3 };

        var save = store.SaveAsync(settings, CancellationToken.None);
        settings.RefreshMinutes = 15;
        await save;

        var loaded = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(3, loaded.RefreshMinutes);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
