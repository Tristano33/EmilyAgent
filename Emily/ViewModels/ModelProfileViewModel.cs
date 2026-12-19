using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

/// <summary>Fila de la lista de modelos en Ajustes.</summary>
public sealed class ModelProfileViewModel : ViewModelBase
{
    public ModelProfile Model { get; }
    public bool IsActive { get; }

    public string Label => string.IsNullOrWhiteSpace(Model.Label) ? Model.Model : Model.Label;
    public string ModelName => Model.Model;
    public string BaseUrl => Model.BaseUrl;
    public string ApiKeyStatus => string.IsNullOrWhiteSpace(Model.ApiKey) ? "Sin API Key" : "API Key guardada";
    public string ActiveLabel => IsActive ? "Activo" : "";
    public bool IsNotActive => !IsActive;

    public ICommand UseCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }

    public ModelProfileViewModel(
        ModelProfile model,
        bool isActive,
        Action<string> onUse,
        Action<string> onEdit,
        Action<string> onDelete)
    {
        Model = model;
        IsActive = isActive;
        UseCommand = new RelayCommand(() => onUse(model.Id));
        EditCommand = new RelayCommand(() => onEdit(model.Id));
        DeleteCommand = new RelayCommand(() => onDelete(model.Id));
    }
}
