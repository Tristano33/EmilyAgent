namespace Emily.Models;

public sealed record SecurityFinding(
    string Severity,
    string Title,
    string Location,
    string SeverityBackground,
    string CardBackground,
    string CardBorder);
