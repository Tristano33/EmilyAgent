using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public sealed class ChangeProposalViewModel : ViewModelBase
{
    private readonly ChangeProposal _model;
    private readonly Action<ChangeProposalViewModel> _onShowDiff;
    private readonly Action<ChangeProposalViewModel> _onApply;
    private readonly Action<ChangeProposalViewModel> _onDiscard;
    private readonly Action<ChangeProposalViewModel> _onRevert;

    public ChangeProposal Model => _model;
    public string Id => _model.Id;
    public string FilePath => _model.FilePath;
    public string Note => _model.Note;
    public string StatusLabel => _model.Status switch
    {
        ChangeProposalStatus.Pending => "Pendiente",
        ChangeProposalStatus.Applied => "Aplicado",
        ChangeProposalStatus.Discarded => "Descartado",
        ChangeProposalStatus.Reverted => "Revertido",
        _ => _model.Status.ToString()
    };
    public string StatusBrush => _model.Status switch
    {
        ChangeProposalStatus.Pending => "#D29922",
        ChangeProposalStatus.Applied => "#3FB950",
        ChangeProposalStatus.Reverted => "#8FBFFF",
        _ => "#8B94A8"
    };
    public string AddedLabel => $"+{_model.AddedLines}";
    public string RemovedLabel => $"−{_model.RemovedLines}";
    public string KindLabel => _model.IsDeletion ? "eliminado" : _model.ExistedBefore ? "modificado" : "nuevo";
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);
    public bool CanApply => _model.Status == ChangeProposalStatus.Pending;
    public bool CanDiscard => _model.Status == ChangeProposalStatus.Pending;
    public bool CanRevert => _model.Status == ChangeProposalStatus.Applied;

    public ICommand ShowDiffCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand RevertCommand { get; }

    public ChangeProposalViewModel(
        ChangeProposal model,
        Action<ChangeProposalViewModel> onShowDiff,
        Action<ChangeProposalViewModel> onApply,
        Action<ChangeProposalViewModel> onDiscard,
        Action<ChangeProposalViewModel> onRevert)
    {
        _model = model;
        _onShowDiff = onShowDiff;
        _onApply = onApply;
        _onDiscard = onDiscard;
        _onRevert = onRevert;

        ShowDiffCommand = new RelayCommand(() => _onShowDiff(this));
        ApplyCommand = new RelayCommand(() => _onApply(this), () => CanApply);
        DiscardCommand = new RelayCommand(() => _onDiscard(this), () => CanDiscard);
        RevertCommand = new RelayCommand(() => _onRevert(this), () => CanRevert);
    }
}
