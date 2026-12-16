using System.Collections.Generic;

namespace Emily.Models;

public sealed record ProjectInfo(
    string Laravel,
    string Php,
    string InertiaVue,
    string Livewire,
    string Branch);

public sealed class Project
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    public string Path { get; init; } = "";
    public IReadOnlyList<string> Stack { get; init; } = [];
    public ProjectInfo Info { get; init; } = new("—", "—", "—", "—", "—");
    public List<Session> Sessions { get; init; } = [];
}
