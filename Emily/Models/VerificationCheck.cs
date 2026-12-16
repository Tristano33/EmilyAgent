namespace Emily.Models;

public sealed record VerificationCheck(
    string Name,
    string Result,
    bool HasWarning,
    bool IsPending = false)
{
    public string ResultBrush => IsPending ? "#8B94A8" : HasWarning ? "#D29922" : "#3FB950";
}
