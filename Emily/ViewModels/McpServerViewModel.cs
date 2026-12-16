using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public sealed class McpServerViewModel : ViewModelBase
{
    public McpServerStatus Model { get; }
    public string Name => Model.Name;
    public string Transport => Model.Transport;
    public string StatusLabel => Model.StatusLabel;
    public string StatusBrush => Model.StatusBrush;
    public string Error => Model.Error;
    public bool HasError => Model.HasError;
    public bool IsEnabled => Model.Enabled;
    public string ToggleLabel => Model.Enabled ? "Desactivar" : "Activar";

    public ICommand ToggleCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }

    public McpServerViewModel(
        McpServerStatus model,
        Action<string> onToggle,
        Action<string> onEdit,
        Action<string> onDelete)
    {
        Model = model;
        ToggleCommand = new RelayCommand(() => onToggle(model.Name));
        EditCommand = new RelayCommand(() => onEdit(model.Name));
        DeleteCommand = new RelayCommand(() => onDelete(model.Name));
    }
}
