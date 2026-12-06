namespace BabilDoc.Core.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BabilDoc.Core.Models;

/// <summary>
/// Loads and persists portable application settings and glossary tables under AppRoot/config.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _settingsPath;
    private readonly string _glossaryPath;

    public SettingsService(string? customConfigDir = null)
    {
        string configDir = string.IsNullOrWhiteSpace(customConfigDir)
            ? PortableSandboxManager.ConfigDir
            : customConfigDir;

        Directory.CreateDirectory(configDir);
        _settingsPath = Path.Combine(configDir, "settings.json");
        _glossaryPath = Path.Combine(configDir, "glossary.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings != null)
                {
                    ApplyToSandbox(settings);
                    return settings;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted configuration.
        }

        var defaults = new AppSettings();
        ApplyToSandbox(defaults);
        return defaults;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_settingsPath, json);
        ApplyToSandbox(settings);
    }

    public List<GlossaryEntry> LoadGlossary()
    {
        try
        {
            if (File.Exists(_glossaryPath))
            {
                string json = File.ReadAllText(_glossaryPath);
                return JsonSerializer.Deserialize<List<GlossaryEntry>>(json, JsonOptions) ?? new List<GlossaryEntry>();
            }
        }
        catch
        {
            // Ignore malformed glossary files and start clean.
        }

        return new List<GlossaryEntry>();
    }

    public void SaveGlossary(IEnumerable<GlossaryEntry> entries)
    {
        string? dir = Path.GetDirectoryName(_glossaryPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(entries, JsonOptions);
        File.WriteAllText(_glossaryPath, json);
    }

    private static void ApplyToSandbox(AppSettings settings)
    {
        PortableSandboxManager.ExternalModelsDir = settings.ExternalModelsDirectory;
    }
}
