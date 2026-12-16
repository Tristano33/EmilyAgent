using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public sealed class AttachmentViewModel : ViewModelBase
{
    private readonly Action<AttachmentViewModel> _onRemove;

    public AttachmentKind Kind { get; }
    public string Name { get; }

    public string KindLabel => Kind switch
    {
        AttachmentKind.Folder => "carpeta",
        AttachmentKind.Component => "componente",
        _ => "archivo"
    };

    public string DisplayText => $"{KindLabel} · {Name}";

    public IRelayCommand RemoveCommand { get; }

    public AttachmentViewModel(AttachmentKind kind, string name, Action<AttachmentViewModel> onRemove)
    {
        Kind = kind;
        Name = name;
        _onRemove = onRemove;
        RemoveCommand = new RelayCommand(() => _onRemove(this));
    }
}
