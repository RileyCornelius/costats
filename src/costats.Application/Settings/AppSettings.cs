namespace costats.Application.Settings;

public sealed class AppSettings
{
    public AppThemeMode AppThemeMode { get; set; } = AppThemeMode.System;

    public int RefreshMinutes { get; set; } = 5;
    public string Hotkey { get; set; } = "Ctrl+Alt+U";
    public bool StartAtLogin { get; set; } = false;

    public bool ClaudeEnabled { get; set; } = true;

    public bool CodexEnabled { get; set; } = true;

    /// <summary>
    /// Whether the GitHub Copilot personal usage provider is enabled.
    /// </summary>
    public bool CopilotEnabled { get; set; } = false;

    /// <summary>
    /// Whether the Cursor usage provider is enabled.
    /// </summary>
    public bool CursorEnabled { get; set; } = false;

    /// <summary>
    /// Whether the Antigravity usage provider is enabled.
    /// </summary>
    public bool AntigravityEnabled { get; set; } = false;

    /// <summary>
    /// Provider ids in the order the user arranged them in Settings; null until they reorder.
    /// </summary>
    public List<string>? ProviderOrder { get; set; }

    public bool IsProviderEnabled(string providerId) => providerId.ToLowerInvariant() switch
    {
        "claude" => ClaudeEnabled,
        "codex" => CodexEnabled,
        "copilot" => CopilotEnabled,
        "cursor" => CursorEnabled,
        "antigravity" => AntigravityEnabled,
        _ => true
    };
}
