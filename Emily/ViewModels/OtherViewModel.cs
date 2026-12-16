using CommunityToolkit.Mvvm.ComponentModel;

namespace Emily.ViewModels;

public partial class OtherViewModel : ViewModelBase {
    [ObservableProperty]
    public partial string Greeting { get; set; } = "Welcome to Avalonia!";
}
