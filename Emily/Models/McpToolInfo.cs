namespace Emily.Models;

public sealed record McpToolInfo(
    string Name,
    string Description,
    bool IsActive = true,
    string Source = "MCP")
{
    public string StatusGlyph => IsActive ? "✓" : "!";
    public string StatusBrush => IsActive ? "#3FB950" : "#D29922";
    public string DotBrush => IsActive ? "#3FB950" : "#6B7385";
    public string SourceLabel => Source;
}
