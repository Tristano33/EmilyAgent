namespace Emily.Models;

public sealed record SecurityFinding(
    string Severity,
    string Title,
    string Location,
    string SeverityBackground,
    string CardBackground,
    string CardBorder,
    string Snippet = "",
    string Remediation = "",
    string Description = "",
    string Source = "",
    string Importance = "")
{
    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);
    public bool HasRemediation => !string.IsNullOrWhiteSpace(Remediation);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasSource => !string.IsNullOrWhiteSpace(Source);
    public bool IsReportFinding => !string.IsNullOrWhiteSpace(Source);

    public string ImportanceLabel => Importance switch
    {
        "Importante" => "Importante",
        "No importante" => "No importante",
        _ => "Sin decidir"
    };

    public string ImportanceBackground => Importance switch
    {
        "Importante" => "#1F5E3A",
        "No importante" => "#6B2B36",
        _ => "#2A3040"
    };

    public string ImportanceForeground => Importance switch
    {
        "Importante" => "#D6F5E3",
        "No importante" => "#FFD9DD",
        _ => "#A9B2C5"
    };
}
