using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Emily.Models;

namespace Emily.Services.Projects;

/// <summary>Registro de proyectos abiertos por el usuario en &lt;config&gt;/projects.json.</summary>
public sealed class JsonProjectRegistry : IProjectRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _registryPath;

    public JsonProjectRegistry(string? baseDirectory = null)
    {
        var root = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Emily");
        _registryPath = Path.Combine(root, "projects.json");
    }

    public IReadOnlyList<ProjectRecord> Load()
    {
        try
        {
            if (!File.Exists(_registryPath))
                return [];

            var records = JsonSerializer.Deserialize<List<ProjectRecord>>(File.ReadAllText(_registryPath), JsonOptions);
            return records?.Where(r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.Path)).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<ProjectRecord> records)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_registryPath)!);
            var json = JsonSerializer.Serialize(records, JsonOptions);
            var tempPath = _registryPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _registryPath, overwrite: true);
        }
        catch
        {
            // Si no se puede persistir el registro, la sesión actual sigue funcionando.
        }
    }
}
