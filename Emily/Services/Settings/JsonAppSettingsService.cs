using System;
using System.IO;
using System.Text.Json;
using Emily.Models;

namespace Emily.Services.Settings;

public sealed class JsonAppSettingsService : IAppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _directory;

    public string BaseDirectory => _directory;
    public string SettingsFilePath { get; }

    public JsonAppSettingsService(string? baseDirectory = null)
    {
        _directory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        SettingsFilePath = Path.Combine(_directory, "settings.json");
    }

    public AppSettings Load()
    {
        var settings = new AppSettings();

        // Las variables de entorno actúan como valores por defecto.
        var envKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            settings.ApiKey = envKey.Trim();

        var envBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (!string.IsNullOrWhiteSpace(envBaseUrl))
            settings.BaseUrl = envBaseUrl.Trim();

        var envModel = Environment.GetEnvironmentVariable("OPENAI_MODEL");
        if (!string.IsNullOrWhiteSpace(envModel))
            settings.Model = envModel.Trim();

        // Lo guardado desde la UI tiene prioridad sobre las variables de entorno.
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var fromFile = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(SettingsFilePath), JsonOptions);

                if (fromFile is not null)
                {
                    if (!string.IsNullOrWhiteSpace(fromFile.BaseUrl))
                        settings.BaseUrl = fromFile.BaseUrl.Trim();
                    if (!string.IsNullOrWhiteSpace(fromFile.Model))
                        settings.Model = fromFile.Model.Trim();
                    if (!string.IsNullOrEmpty(fromFile.ApiKey))
                        settings.ApiKey = fromFile.ApiKey;
                }
            }
        }
        catch
        {
            // Si el archivo está corrupto se usan los valores por defecto/entorno.
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = SettingsFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }
}
