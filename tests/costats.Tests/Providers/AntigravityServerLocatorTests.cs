using costats.Infrastructure.Providers.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace costats.Tests.Providers;

public sealed class AntigravityServerLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "costats-agy-" + Guid.NewGuid().ToString("N"));

    public AntigravityServerLocatorTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Locate_ReturnsLiveHubEndpoints_HttpsFirst_NewestFirst()
    {
        WriteHub("antigravity", 100, httpsPort: 5001, httpPort: 5000, token: "old-token", writtenAt: DateTime.UtcNow.AddHours(-1));
        WriteHub("antigravity-ide", 200, httpsPort: 6001, httpPort: 6000, token: "new-token", writtenAt: DateTime.UtcNow);
        var probe = new FakeProbe(alivePids: [100, 200]);

        var endpoints = CreateLocator(probe).Locate().ToList();

        Assert.Equal(
            ["https://127.0.0.1:6001/", "http://127.0.0.1:6000/", "https://127.0.0.1:5001/", "http://127.0.0.1:5000/"],
            endpoints.Select(e => e.BaseUri.AbsoluteUri));
        Assert.Equal("new-token", endpoints[0].CsrfToken);
        Assert.Equal("old-token", endpoints[2].CsrfToken);
    }

    [Fact]
    public void Locate_SkipsHubFilesOfDeadOrReusedProcesses()
    {
        WriteHub("antigravity", 300, httpsPort: 7001, httpPort: 7000, token: "stale", writtenAt: DateTime.UtcNow);
        var probe = new FakeProbe(alivePids: []);

        Assert.Empty(CreateLocator(probe).Locate());
    }

    [Fact]
    public void Locate_SkipsHubFilesWithoutToken()
    {
        File.WriteAllText(HubPath("antigravity", 400), """{"pid":400,"httpPort":8000}""");
        var probe = new FakeProbe(alivePids: [400]);

        Assert.Empty(CreateLocator(probe).Locate());
    }

    [Fact]
    public void Locate_DoesNotScanProcesses_WhenHubEndpointsSuffice()
    {
        WriteHub("antigravity", 100, httpsPort: 5001, httpPort: 5000, token: "token", writtenAt: DateTime.UtcNow);
        var probe = new FakeProbe(alivePids: [100]);

        var first = CreateLocator(probe).Locate().First();

        Assert.Equal("https://127.0.0.1:5001/", first.BaseUri.AbsoluteUri);
        Assert.Equal(0, probe.FindCalls);
    }

    [Fact]
    public void Locate_FallsBackToProcesses_WithTokenFromCommandLineOrHubFile()
    {
        // Dead hub file whose pid matches a running process scanned below (token reuse by pid).
        WriteHub("antigravity", 900, httpsPort: 9901, httpPort: 9900, token: "hub-token", writtenAt: DateTime.UtcNow);
        var probe = new FakeProbe(alivePids: [])
        {
            Processes =
            [
                new AntigravityProcessInfo(800, @"C:\x\antigravity\bin\language_server_windows_x64.exe --csrf_token cmd-token --extension_server_port 4100", [4200]),
                new AntigravityProcessInfo(900, @"C:\tools\agy.exe acp --app-data-dir antigravity", [4300])
            ]
        };

        var endpoints = CreateLocator(probe).Locate().ToList();

        Assert.Equal(
            [
                "https://127.0.0.1:4200/", "http://127.0.0.1:4200/",
                "https://127.0.0.1:4100/", "http://127.0.0.1:4100/",
                "https://127.0.0.1:4300/", "http://127.0.0.1:4300/"
            ],
            endpoints.Select(e => e.BaseUri.AbsoluteUri));
        Assert.All(endpoints.Take(4), e => Assert.Equal("cmd-token", e.CsrfToken));
        Assert.All(endpoints.Skip(4), e => Assert.Equal("hub-token", e.CsrfToken));
    }

    [Fact]
    public void Locate_ReturnsNothing_WhenGeminiDirectoryMissing()
    {
        var locator = new AntigravityServerLocator(
            NullLogger<AntigravityServerLocator>.Instance,
            new FakeProbe(alivePids: []),
            Path.Combine(_root, "missing"));

        Assert.Empty(locator.Locate());
    }

    [Theory]
    [InlineData("agy.exe --csrf_token abc-123 --x 1", "csrf_token", "abc-123")]
    [InlineData("agy.exe --csrf_token=abc-123", "csrf_token", "abc-123")]
    [InlineData("agy.exe --app-data-dir antigravity-acp", "app_data_dir", "antigravity-acp")]
    [InlineData("agy.exe --app_data_dir antigravity", "app_data_dir", "antigravity")]
    [InlineData("agy.exe --extension_server_csrf_token zzz", "csrf_token", null)]
    [InlineData("agy.exe --csrf_token --next", "csrf_token", null)]
    [InlineData("\"C:\\Program Files\\agy.exe\" --hub-port 61000", "hub_port", "61000")]
    public void ParseFlag_HandlesSpellingsAndForms(string commandLine, string flag, string? expected)
    {
        Assert.Equal(expected, AntigravityServerLocator.ParseFlag(commandLine, flag));
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Antigravity\resources\bin\language_server.exe --x", true)]
    [InlineData(@"C:\tools\agy.exe acp", true)]
    [InlineData(@"""C:\Program Files\tools\agy.exe"" acp", true)]
    [InlineData(@"C:\Users\me\.windsurf\bin\language_server_windows_x64.exe --x", false)]
    [InlineData(null, false)]
    public void IsAntigravityCommandLine_DistinguishesOtherCodeiumEditors(string? commandLine, bool expected)
    {
        Assert.Equal(expected, AntigravityServerLocator.IsAntigravityCommandLine(commandLine));
    }

    private AntigravityServerLocator CreateLocator(FakeProbe probe) =>
        new(NullLogger<AntigravityServerLocator>.Instance, probe, _root);

    private string HubPath(string appDataDir, int port)
    {
        var dir = Path.Combine(_root, appDataDir, "daemon");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"hub_{port}.json");
    }

    private void WriteHub(string appDataDir, int pid, int httpsPort, int httpPort, string token, DateTime writtenAt)
    {
        var path = HubPath(appDataDir, httpPort);
        File.WriteAllText(path, $$"""{"pid":{{pid}},"httpsPort":{{httpsPort}},"httpPort":{{httpPort}},"lsVersion":"2.36.0","csrfToken":"{{token}}"}""");
        File.SetLastWriteTimeUtc(path, writtenAt);
    }

    private sealed class FakeProbe(IReadOnlyCollection<int> alivePids) : IAntigravityProcessProbe
    {
        public IReadOnlyList<AntigravityProcessInfo> Processes { get; init; } = [];

        public int FindCalls { get; private set; }

        public IReadOnlyList<AntigravityProcessInfo> FindProcesses()
        {
            FindCalls++;
            return Processes;
        }

        public bool IsAntigravityProcessAlive(int processId) => alivePids.Contains(processId);
    }
}
