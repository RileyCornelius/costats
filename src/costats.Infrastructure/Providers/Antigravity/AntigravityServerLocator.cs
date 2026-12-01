using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>A loopback address of a running Antigravity language server.</summary>
public sealed record AntigravityEndpoint(Uri BaseUri, string? CsrfToken, string Origin);

/// <summary>A running process that may host an Antigravity language server.</summary>
public sealed record AntigravityProcessInfo(int ProcessId, string? CommandLine, IReadOnlyList<int> ListeningPorts);

/// <summary>Yields loopback endpoints that may host an Antigravity language server, most likely first.</summary>
public interface IAntigravityEndpointSource
{
    IEnumerable<AntigravityEndpoint> Locate();
}

/// <summary>Enumerates candidate Antigravity processes with their command lines and listening ports.</summary>
public interface IAntigravityProcessProbe
{
    IReadOnlyList<AntigravityProcessInfo> FindProcesses();

    bool IsAntigravityProcessAlive(int processId);
}

/// <summary>
/// Finds the language servers Antigravity runs on loopback. Antigravity 2.x writes a hub
/// discovery file (<c>~/.gemini/&lt;app_data_dir&gt;/daemon/hub_&lt;port&gt;.json</c>) holding its ports and
/// CSRF token; older builds and standalone <c>agy</c> instances are found by scanning processes.
/// </summary>
public sealed class AntigravityServerLocator : IAntigravityEndpointSource
{
    private readonly string _geminiRoot;
    private readonly IAntigravityProcessProbe _processProbe;
    private readonly ILogger<AntigravityServerLocator> _logger;

    public AntigravityServerLocator(
        ILogger<AntigravityServerLocator> logger,
        IAntigravityProcessProbe processProbe,
        string? geminiRoot = null)
    {
        _logger = logger;
        _processProbe = processProbe;
        _geminiRoot = geminiRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini");
    }

    /// <summary>
    /// Yields candidate endpoints, most likely first. Each server is listed under HTTPS before
    /// HTTP because the ports do not say which scheme they speak. The process scan is slower
    /// than reading hub files, so it only runs if the caller enumerates past the hub endpoints.
    /// </summary>
    public IEnumerable<AntigravityEndpoint> Locate()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var hubFiles = ReadHubFiles();
        foreach (var hub in hubFiles.Where(h => _processProbe.IsAntigravityProcessAlive(h.ProcessId)))
        {
            foreach (var (port, scheme) in new[] { (hub.HttpsPort, "https"), (hub.HttpPort, "http") })
            {
                if (port is { } p && TryCreate(scheme, p, hub.CsrfToken, "hub", seen) is { } endpoint)
                {
                    yield return endpoint;
                }
            }
        }

        var hubTokensByPid = new Dictionary<int, string>();
        foreach (var hub in hubFiles)
        {
            hubTokensByPid.TryAdd(hub.ProcessId, hub.CsrfToken);
        }

        foreach (var endpoint in LocateFromProcesses(hubTokensByPid, seen))
        {
            yield return endpoint;
        }
    }

    private List<AntigravityEndpoint> LocateFromProcesses(Dictionary<int, string> hubTokensByPid, HashSet<string> seen)
    {
        var endpoints = new List<AntigravityEndpoint>();

        IReadOnlyList<AntigravityProcessInfo> processes;
        try
        {
            processes = _processProbe.FindProcesses();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Antigravity process scan failed");
            return endpoints;
        }

        foreach (var process in processes)
        {
            var token = ParseFlag(process.CommandLine, "csrf_token");
            if (token is null)
            {
                hubTokensByPid.TryGetValue(process.ProcessId, out token);
            }

            token ??= ParseFlag(process.CommandLine, "extension_server_csrf_token");

            var ports = new List<int>(process.ListeningPorts);
            foreach (var flag in new[] { "hub_port", "extension_server_port" })
            {
                if (int.TryParse(ParseFlag(process.CommandLine, flag), out var flagPort) && !ports.Contains(flagPort))
                {
                    ports.Add(flagPort);
                }
            }

            var origin = $"process {process.ProcessId}";
            foreach (var port in ports)
            {
                foreach (var scheme in new[] { "https", "http" })
                {
                    if (TryCreate(scheme, port, token, origin, seen) is { } endpoint)
                    {
                        endpoints.Add(endpoint);
                    }
                }
            }
        }

        return endpoints;
    }

    internal sealed record HubFile(int ProcessId, int? HttpsPort, int? HttpPort, string CsrfToken, DateTime WrittenAt);

    /// <summary>Reads every hub discovery file, newest first. Files left by dead processes are kept here and filtered by the caller.</summary>
    internal IReadOnlyList<HubFile> ReadHubFiles()
    {
        var hubs = new List<HubFile>();
        if (!Directory.Exists(_geminiRoot))
        {
            return hubs;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateDirectories(_geminiRoot)
                .Select(dir => Path.Combine(dir, "daemon"))
                .Where(Directory.Exists)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "hub_*.json"))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Antigravity hub discovery directory scan failed");
            return hubs;
        }

        foreach (var file in files)
        {
            try
            {
                var hub = ParseHubFile(File.ReadAllText(file), File.GetLastWriteTimeUtc(file));
                if (hub is not null)
                {
                    hubs.Add(hub);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Skipping unreadable Antigravity hub file {File}", file);
            }
        }

        return hubs.OrderByDescending(h => h.WrittenAt).ToList();
    }

    internal static HubFile? ParseHubFile(string json, DateTime writtenAt)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var pid = GetInt(root, "pid");
        var httpsPort = GetInt(root, "httpsPort");
        var httpPort = GetInt(root, "httpPort");
        var token = root.TryGetProperty("csrfToken", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
            ? tokenElement.GetString()
            : null;

        if (pid is null || (httpsPort is null && httpPort is null) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return new HubFile(pid.Value, httpsPort, httpPort, token, writtenAt);
    }

    /// <summary>
    /// Reads <c>--name value</c> or <c>--name=value</c> from a command line, accepting both the
    /// underscore and hyphen spellings (agy uses <c>--app-data-dir</c>, the IDE <c>--app_data_dir</c>).
    /// </summary>
    internal static string? ParseFlag(string? commandLine, string name)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var tokens = SplitCommandLine(commandLine);
        var underscore = "--" + name.Replace('-', '_');
        var hyphen = "--" + name.Replace('_', '-');

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            foreach (var flag in new[] { underscore, hyphen })
            {
                if (token.Equals(flag, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1 < tokens.Count && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? tokens[i + 1]
                        : null;
                }

                if (token.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    var value = token[(flag.Length + 1)..];
                    return value.Length > 0 ? value : null;
                }
            }
        }

        return null;
    }

    /// <summary>Whether a command line belongs to Antigravity rather than another Codeium-based editor.</summary>
    internal static bool IsAntigravityCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        if (commandLine.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var executable = SplitCommandLine(commandLine).FirstOrDefault() ?? string.Empty;
        return Path.GetFileNameWithoutExtension(executable).Equals("agy", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static AntigravityEndpoint? TryCreate(string scheme, int port, string? token, string origin, HashSet<string> seen)
    {
        if (port is <= 0 or > 65535)
        {
            return null;
        }

        var uri = new Uri($"{scheme}://127.0.0.1:{port}/");
        return seen.Add(uri.AbsoluteUri) ? new AntigravityEndpoint(uri, token, origin) : null;
    }

    private static int? GetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number) ? number : null;
    }
}
