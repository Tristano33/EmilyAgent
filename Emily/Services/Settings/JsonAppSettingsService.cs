using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emily.Models;

namespace Emily.Services.Settings;

/// <summary>
/// Ajustes del proveedor. Los modelos (etiqueta, URL y nombre) van en settings.json.
/// Las API keys van cifradas con DPAPI de Windows (api-keys.dat), solo legibles por tu usuario.
/// Prioridad: variable de entorno > valor guardado > valor por defecto.
/// </summary>
public sealed class JsonAppSettingsService : IAppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _directory;

    public string BaseDirectory => _directory;
    public string SettingsFilePath { get; }
    private string SecretsFilePath => Path.Combine(_directory, "api-keys.dat");
    private string LegacySecretFilePath => Path.Combine(_directory, "api-key.dat");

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

        StoredSettings? stored = null;
        try
        {
            if (File.Exists(SettingsFilePath))
                stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllText(SettingsFilePath), JsonOptions);
        }
        catch
        {
            // Archivo corrupto: se usan los valores por defecto.
        }

        var secrets = TryReadSecrets();
        var legacyKey = TryReadLegacySecret() ?? stored?.ApiKey?.Trim();

        // Modelos guardados en el formato nuevo.
        if (stored?.Models is { Count: > 0 })
        {
            foreach (var item in stored.Models)
            {
                var id = item.Id?.Trim();
                if (string.IsNullOrWhiteSpace(id))
                    id = Guid.NewGuid().ToString("N");

                var model = new ModelProfile
                {
                    Id = id,
                    Label = item.Label?.Trim() ?? "",
                    BaseUrl = string.IsNullOrWhiteSpace(item.BaseUrl) ? AppSettings.DefaultBaseUrl : item.BaseUrl.Trim(),
                    Model = string.IsNullOrWhiteSpace(item.Model) ? AppSettings.DefaultModel : item.Model.Trim()
                };
                secrets.TryGetValue(id, out var savedKey);
                model.ApiKey = savedKey?.Trim() ?? "";
                settings.Models.Add(model);
            }
        }

        // Migración desde la configuración antigua de un solo proveedor.
        if (settings.Models.Count == 0)
        {
            var id = string.IsNullOrWhiteSpace(stored?.ActiveModelId)
                ? "default"
                : stored!.ActiveModelId!.Trim();
            var migrated = new ModelProfile
            {
                Id = id,
                Label = "",
                BaseUrl = string.IsNullOrWhiteSpace(stored?.BaseUrl) ? AppSettings.DefaultBaseUrl : stored!.BaseUrl!.Trim(),
                Model = string.IsNullOrWhiteSpace(stored?.Model) ? AppSettings.DefaultModel : stored!.Model!.Trim(),
                ApiKey = legacyKey?.Trim() ?? ""
            };
            settings.Models.Add(migrated);
        }

        var activeId = stored?.ActiveModelId?.Trim();
        if (string.IsNullOrWhiteSpace(activeId) || !settings.Models.Any(m => m.Id == activeId))
            activeId = settings.Models[0].Id;
        settings.ActiveModelId = activeId;

        var active = settings.Models.First(m => m.Id == activeId);
        if (!string.IsNullOrWhiteSpace(legacyKey) && string.IsNullOrWhiteSpace(active.ApiKey))
            active.ApiKey = legacyKey.Trim();

        settings.BaseUrl = active.BaseUrl;
        settings.Model = active.Model;
        settings.ApiKey = active.ApiKey;

        settings.AgentName = stored?.AgentName?.Trim() ?? "";
        settings.AgentDescription = stored?.AgentDescription?.Trim() ?? "";
        settings.AgentInstructions = stored?.AgentInstructions?.Trim() ?? "";
        settings.TokenBudgetPerSession = stored?.TokenBudgetPerSession is > 0
            ? stored.TokenBudgetPerSession.Value
            : AppSettings.DefaultTokenBudgetPerSession;

        // La variable de entorno tiene la máxima prioridad para el modelo activo.
        var envBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (!string.IsNullOrWhiteSpace(envBaseUrl))
            settings.BaseUrl = envBaseUrl.Trim();

        var envModel = Environment.GetEnvironmentVariable("OPENAI_MODEL");
        if (!string.IsNullOrWhiteSpace(envModel))
            settings.Model = envModel.Trim();

        var envKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            settings.ApiKey = envKey.Trim();

        return settings;
    }

    public void Save(AppSettings settings)
    {
        var models = settings.Models.Count > 0
            ? settings.Models
            : new List<ModelProfile>
            {
                new()
                {
                    Id = "default",
                    BaseUrl = settings.BaseUrl,
                    Model = settings.Model,
                    ApiKey = settings.ApiKey
                }
            };

        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model.Id))
                model.Id = Guid.NewGuid().ToString("N");
            model.Label = model.Label?.Trim() ?? "";
            model.BaseUrl = model.BaseUrl?.Trim() ?? AppSettings.DefaultBaseUrl;
            model.Model = model.Model?.Trim() ?? AppSettings.DefaultModel;
            model.ApiKey = model.ApiKey?.Trim() ?? "";
        }

        var activeId = settings.ActiveModelId?.Trim();
        if (string.IsNullOrWhiteSpace(activeId) || models.All(m => m.Id != activeId))
            activeId = models[0].Id;
        var active = models.First(m => m.Id == activeId);

        // Primero las claves: si falla, settings.json no cambia.
        var secrets = models
            .Where(m => !string.IsNullOrWhiteSpace(m.ApiKey))
            .ToDictionary(m => m.Id, m => m.ApiKey);
        WriteSecrets(secrets);

        WriteSettingsFile(new StoredSettings
        {
            BaseUrl = active.BaseUrl,
            Model = active.Model,
            ActiveModelId = activeId,
            Models = models.Select(m => new StoredModel
            {
                Id = m.Id,
                Label = m.Label,
                BaseUrl = m.BaseUrl,
                Model = m.Model
            }).ToList(),
            AgentName = settings.AgentName,
            AgentDescription = settings.AgentDescription,
            AgentInstructions = settings.AgentInstructions,
            TokenBudgetPerSession = settings.TokenBudgetPerSession > 0
                ? settings.TokenBudgetPerSession
                : AppSettings.DefaultTokenBudgetPerSession
        });

        // La key antigua ya está migrada al archivo cifrado nuevo.
        TryDeleteFile(LegacySecretFilePath);
    }

    private Dictionary<string, string> TryReadSecrets()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(SecretsFilePath))
                return new Dictionary<string, string>();

            var bytes = ProtectedData.Unprotect(
                File.ReadAllBytes(SecretsFilePath), null, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(bytes);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                   ?? new Dictionary<string, string>();
        }
        catch
        {
            return new Dictionary<string, string>();
        }
    }

    private string? TryReadLegacySecret()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(LegacySecretFilePath))
                return null;

            var bytes = ProtectedData.Unprotect(
                File.ReadAllBytes(LegacySecretFilePath), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private void WriteSecrets(Dictionary<string, string> secrets)
    {
        if (secrets.Count == 0)
        {
            TryDeleteFile(SecretsFilePath);
            return;
        }

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("El cifrado de la API key solo está disponible en Windows.");

        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(secrets, JsonOptions);
        var protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);

        var tempPath = SecretsFilePath + ".tmp";
        File.WriteAllBytes(tempPath, protectedBytes);
        File.Move(tempPath, SecretsFilePath, overwrite: true);
    }

    private void WriteSettingsFile(StoredSettings stored)
    {
        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(stored, JsonOptions);
        var tempPath = SettingsFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Si no se puede borrar, se ignora.
        }
    }

    /// <summary>Forma de settings.json. ApiKey solo se lee, para migrar archivos antiguos.</summary>
    private sealed class StoredSettings
    {
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
        public string? ActiveModelId { get; set; }
        public List<StoredModel>? Models { get; set; }
        public string? AgentName { get; set; }
        public string? AgentDescription { get; set; }
        public string? AgentInstructions { get; set; }
        public int? TokenBudgetPerSession { get; set; }
        public string? ApiKey { get; set; }
    }

    private sealed class StoredModel
    {
        public string? Id { get; set; }
        public string? Label { get; set; }
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
    }
}
