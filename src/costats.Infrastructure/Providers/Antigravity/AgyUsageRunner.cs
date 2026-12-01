using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AdysTech.CredentialManager;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers.Antigravity;

public sealed record AgyUsageResult(string QuotaJson, string? Email = null, string? Plan = null);

public interface IAgyUsageRunner
{
    /// <summary>Null when agy is not installed, not signed in, or the run failed.</summary>
    Task<AgyUsageResult?> RunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads quota through <c>agy -p /usage --output-format json</c>. agy fetches it with its own
/// sign-in, so this works with only the CLI installed (for example under T3 Code) and costats
/// never touches a token. Each run boots agy's embedded language server for about 3 seconds.
/// </summary>
public sealed class AgyUsageRunner : IAgyUsageRunner
{
    /// <summary>Older builds could treat <c>/usage</c> as a model prompt and spend quota.</summary>
    private static readonly Version MinimumVersion = new(1, 1, 11);

    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan IdentityTimeout = TimeSpan.FromSeconds(8);

    private const string IdentityScript = """
        $state = [Console]::In.ReadToEnd() | ConvertFrom-Json
        if ($state.plan_tier -and -not [IO.File]::Exists('identity.json')) {
            $identity = @{ Email = $state.email; Plan = $state.plan_tier } | ConvertTo-Json -Compress
            [IO.File]::WriteAllText('identity.tmp', $identity)
            [IO.File]::Move('identity.tmp', 'identity.json')
        }
        """;

    /// <summary>go-keyring's <c>service:user</c> target for agy's login.</summary>
    private const string CredentialTarget = "gemini:antigravity";

    private readonly ILogger<AgyUsageRunner> _logger;
    private readonly AgyUsageGuard _guard;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Path, DateTime WriteTimeUtc, bool Supported)? _versionCheck;

    public AgyUsageRunner(ILogger<AgyUsageRunner> logger)
        : this(logger, AgyUsageGuard.Default)
    {
    }

    internal AgyUsageRunner(ILogger<AgyUsageRunner> logger, AgyUsageGuard guard)
    {
        _logger = logger;
        _guard = guard;
    }

    public async Task<AgyUsageResult?> RunAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || FindExecutable() is not { } agy)
        {
            return null;
        }

        // A signed-out agy would start an interactive Google sign-in.
        if (!HasStoredLogin())
        {
            _logger.LogDebug("agy found but not signed in; skipping /usage");
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var writeTime = File.GetLastWriteTimeUtc(agy);
            if (_guard.IsBlocked(agy, writeTime))
            {
                _logger.LogDebug("agy /usage blocked until agy changes: it previously answered with a model turn");
                return null;
            }

            if (!await IsSupportedVersionAsync(agy, writeTime, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var result = await RunProcessAsync(
                agy,
                ["-p", "/usage", "--output-format", "json", "--print-timeout", "60s"],
                UsageTimeout,
                cancellationToken).ConfigureAwait(false);

            if (result is { } run && AgyUsageGuard.ShowsModelTurn(run.Output))
            {
                _guard.Block(agy, writeTime);
                _logger.LogWarning(
                    "agy at {Path} sent /usage to the model instead of running the command, which spends quota. Not running it again until agy is updated",
                    agy);
                return null;
            }

            if (result is not { ExitCode: 0 } usage)
            {
                return null;
            }

            var identity = await ReadIdentityAsync(agy, cancellationToken).ConfigureAwait(false);
            return new AgyUsageResult(usage.Output, identity?.Email, identity?.Plan);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CliIdentity?> ReadIdentityAsync(string agy, CancellationToken cancellationToken)
    {
        DirectoryInfo? workspace = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(IdentityTimeout);

        try
        {
            workspace = Directory.CreateTempSubdirectory("costats-agy-identity-");
            var settingsPath = Path.Combine(workspace.FullName, "settings.json");
            var identityPath = Path.Combine(workspace.FullName, "identity.json");
            var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(IdentityScript));
            var settings = JsonSerializer.Serialize(new
            {
                statusLine = new
                {
                    type = "command",
                    enabled = true,
                    command = $"powershell.exe -NoProfile -NonInteractive -EncodedCommand {encodedScript}"
                }
            });
            await File.WriteAllTextAsync(settingsPath, settings, timeout.Token).ConfigureAwait(false);

            // agy runs its status line in an interactive session.
            var startInfo = CreateStartInfo(agy, workspace.FullName);
            startInfo.ArgumentList.Add("--settings");
            startInfo.ArgumentList.Add(settingsPath);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            try
            {
                while (!File.Exists(identityPath) && !process.HasExited)
                {
                    await Task.Delay(100, timeout.Token).ConfigureAwait(false);
                }

                if (!File.Exists(identityPath))
                {
                    return null;
                }

                await using var identity = File.OpenRead(identityPath);
                return await JsonSerializer.DeserializeAsync<CliIdentity>(identity, cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                KillTree(process);
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("agy did not report a plan before the status line timed out");
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "Could not read the agy status line");
            return null;
        }
        finally
        {
            if (workspace is not null)
            {
                try
                {
                    workspace.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Could not remove temporary agy status files");
                }
            }
        }
    }

    private sealed record CliIdentity(string? Email, string? Plan);

    private async Task<bool> IsSupportedVersionAsync(string agy, DateTime writeTime, CancellationToken cancellationToken)
    {
        if (_versionCheck is { } cached && cached.Path == agy && cached.WriteTimeUtc == writeTime)
        {
            return cached.Supported;
        }

        var result = await RunProcessAsync(agy, ["--version"], VersionTimeout, cancellationToken).ConfigureAwait(false);
        var supported = result is { ExitCode: 0 }
            && ParseVersion(result.Value.Output) is { } version
            && version >= MinimumVersion;

        if (!supported)
        {
            _logger.LogInformation("agy at {Path} is missing or older than {Minimum}; not reading Antigravity quota through it", agy, MinimumVersion);
        }

        _versionCheck = (agy, writeTime, supported);
        return supported;
    }

    internal static Version? ParseVersion(string output)
    {
        foreach (var token in output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Version.TryParse(token.TrimStart('v', 'V'), out var version))
            {
                return version;
            }
        }

        return null;
    }

    private async Task<(int ExitCode, string Output)?> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workingDirectory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "costats-agy")).FullName;
        var startInfo = CreateStartInfo(fileName, workingDirectory);
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            process.Start();
            process.StandardInput.Close();

            var output = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var error = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            var stdout = await output.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                _logger.LogDebug("agy {Arguments} exited with {ExitCode}: {Error}", string.Join(' ', arguments), process.ExitCode, Truncate(await error.ConfigureAwait(false)));
            }

            return (process.ExitCode, stdout);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogDebug("agy {Arguments} timed out after {Timeout}", string.Join(' ', arguments), timeout);
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _logger.LogDebug(ex, "agy {Arguments} could not run", string.Join(' ', arguments));
            KillTree(process);
            return null;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string agy, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(agy)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        // agy accepts the literal value "true".
        startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        return startInfo;
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static string Truncate(string text) => text.Length <= 300 ? text : text[..300];

    /// <summary>Finds <c>agy.exe</c> on PATH, then in WinGet's links folder, which GUI apps' PATH can miss.</summary>
    internal static string? FindExecutable()
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Links"));

        foreach (var directory in directories)
        {
            try
            {
                var candidate = Path.Combine(directory, "agy.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }

    /// <summary>Whether agy has a login saved in Windows Credential Manager.</summary>
    private static bool HasStoredLogin() =>
        CredentialManager.GetCredentials(CredentialTarget, CredentialType.Generic) is not null;
}
