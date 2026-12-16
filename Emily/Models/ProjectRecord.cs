using System;

namespace Emily.Models;

/// <summary>Entrada persistida de proyecto abierto por el usuario (projects.json).</summary>
public sealed class ProjectRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
}
