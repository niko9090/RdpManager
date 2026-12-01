using Avalonia.Controls;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Menus;

public sealed partial class MainMenu : UserControl
{
    public MainMenu()
    {
        InitializeComponent();
        // Uno schermo può essere stato collegato o scollegato, o la connessione selezionata è cambiata: all'apertura il menu
        // Schermi rilegge lo stato e rifà le voci dei singoli schermi.
        ScreensMenu.SubmenuOpened += (_, _) =>
        {
            if (DataContext is not MainWindowViewModel vm)
                return;
            vm.RaiseScreens();
            RebuildMonitorItems(vm);
        };
    }

    /// <summary>Una voce con la spunta per ogni schermo collegato, fra i separatori ScreensMonitorsStart e ScreensMonitorsEnd.</summary>
    private void RebuildMonitorItems(MainWindowViewModel vm)
    {
        var items = ScreensMenu.Items;
        int start = items.IndexOf(ScreensMonitorsStart);
        while (start + 1 < items.Count && !ReferenceEquals(items[start + 1], ScreensMonitorsEnd))
            items.RemoveAt(start + 1);
        var entries = vm.ScreensTargetMonitors;
        bool enabled = vm.ScreensTarget is not null && !vm.IsLocked;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var item = new MenuItem
            {
                Header = entry.Text,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = entry.IsChecked,
                IsEnabled = enabled,
                Tag = entry.Index,
            };
            ToolTip.SetTip(item, vm.ScreensMonitorTip + (entry.Device.Length > 0 ? $" ({entry.Device})" : ""));
            item.Click += (_, _) =>
            {
                vm.ToggleTargetMonitor(entry.Index);
                RebuildMonitorItems(vm);
            };
            items.Insert(start + 1 + i, item);
        }
        ScreensMonitorsEnd.IsVisible = entries.Count > 0;
    }
}
