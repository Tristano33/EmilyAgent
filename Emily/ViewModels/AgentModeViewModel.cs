using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Emily.Models;

namespace Emily.ViewModels;

public partial class AgentModeViewModel : ViewModelBase
{
    private readonly Action<AgentModeViewModel> _onSelected;

    public AgentModeKind Kind { get; }
    public string Name { get; }
    public string Description { get; }
    public string Glyph { get; }
    public string GlyphBackground { get; }
    public string GlyphForeground { get; }
    public string BadgeText { get; }

    [ObservableProperty]
    private bool _isSelected;

    public IRelayCommand SelectCommand { get; }

    public AgentModeViewModel(AgentMode mode, Action<AgentModeViewModel> onSelected)
    {
        Kind = mode.Kind;
        Name = mode.Name;
        Description = mode.Description;
        _onSelected = onSelected;

        (Glyph, GlyphBackground, GlyphForeground, BadgeText) = mode.Kind switch
        {
            AgentModeKind.Refactor => ("⇄", "#1D2230", "#8FA8FF", "Refactor"),
            AgentModeKind.Sanitization => ("⛨", "#1D2230", "#F2C55C", "Sanitización"),
            _ => ("✦", "#3A1E1D", "#FF6B5E", "Desarrollo")
        };

        SelectCommand = new RelayCommand(() => _onSelected(this));
    }
}
