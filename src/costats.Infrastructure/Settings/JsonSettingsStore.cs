using System.Text.Json;
using System.Text.Json.Serialization;
using costats.Application.Settings;

namespace costats.Infrastructure.Settings;

public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly JsonSerializerOptions _serializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly string _path;

    public JsonSettingsStore()
        : this(GetDefaultSettingsPath())
    {
    }

    internal JsonSettingsStore(string path)
    {
        _path = path;
        _serializerOptions.Converters.Add(new JsonStringEnumConverter());
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
    {
        var path = _path;
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        await using var stream = File.OpenRead(path);
        try
        {
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, _serializerOptions, cancellationToken)
                .ConfigureAwait(false);
            return settings ?? new AppSettings();
        }
        catch (JsonException)
        {
            BackupCorruptSettings(path);
            return new AppSettings();
        }
    }

    /// <summary>
    /// Writes a snapshot of <paramref name="settings"/> taken at call time. Saves run one at a time in call
    /// order, and each replaces the file atomically so a reader never sees a half-written file.
    /// </summary>
    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(settings, _serializerOptions);

        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tempPath = _path + ".tmp";
            await File.WriteAllBytesAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static string GetDefaultSettingsPath()
    {
        var basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(basePath, "costats", "settings.json");
    }

    private static void BackupCorruptSettings(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            var backupPath = Path.Combine(directory, "settings.bad.json");
            File.Copy(path, backupPath, true);
        }
        catch
        {
            // Ignore backup failures.
        }
    }
}
