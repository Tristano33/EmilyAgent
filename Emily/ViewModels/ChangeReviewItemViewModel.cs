using Emily.Models;

namespace Emily.ViewModels;

/// <summary>Fila de la lista de cambios de la ventana de revisión.</summary>
public sealed class ChangeReviewItemViewModel
{
    public ChangeProposal Model { get; }

    public ChangeReviewItemViewModel(
        ChangeProposal model,
        string groupHeader = "",
        string batchPosition = "")
    {
        Model = model;
        GroupHeader = groupHeader;
        BatchPosition = batchPosition;
    }

    public string Id => Model.Id;
    public string FilePath => Model.FilePath;
    public string Note => Model.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Model.Note);
    public string KindLabel => Model.IsDeletion ? "eliminado" : Model.ExistedBefore ? "modificado" : "nuevo";
    public string AddedLabel => $"+{Model.AddedLines}";
    public string RemovedLabel => $"−{Model.RemovedLines}";
    public string StatusLabel => Model.Status switch
    {
        ChangeProposalStatus.Pending => "Pendiente",
        ChangeProposalStatus.Applied => "Aplicado",
        ChangeProposalStatus.Discarded => "Descartado",
        ChangeProposalStatus.Reverted => "Revertido",
        _ => Model.Status.ToString()
    };
    public string StatusBrush => Model.Status switch
    {
        ChangeProposalStatus.Pending => "#D29922",
        ChangeProposalStatus.Applied => "#3FB950",
        ChangeProposalStatus.Reverted => "#8FBFFF",
        _ => "#8B94A8"
    };
    public bool CanApply => Model.Status == ChangeProposalStatus.Pending;
    public bool CanDiscard => Model.Status == ChangeProposalStatus.Pending;
    public bool CanRevert => Model.Status == ChangeProposalStatus.Applied;

    public string GroupHeader { get; }
    public bool HasGroupHeader => GroupHeader.Length > 0;
    public string BatchPosition { get; }
    public bool HasBatchPosition => BatchPosition.Length > 0;
}
