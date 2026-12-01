using Avalonia.Controls;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Menus;

public sealed partial class MainMenu : UserControl
{
    public MainMenu()
    {
        InitializeComponent();
        // Uno schermo può essere stato collegato o scollegato: all'apertura il menu Schermi rilegge lo stato.
        ScreensMenu.SubmenuOpened += (_, _) => (DataContext as MainWindowViewModel)?.RaiseScreens();
    }
}
