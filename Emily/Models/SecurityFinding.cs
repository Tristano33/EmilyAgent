namespace Emily.Models;

public sealed record SecurityFinding(
    string Severity,
    string Title,
    string Location,
    string SeverityBackground,
    string CardBackground,
    string CardBorder,
    string Snippet = "",
    string Remediation = "")
{
    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);
    public bool HasRemediation => !string.IsNullOrWhiteSpace(Remediation);
}
