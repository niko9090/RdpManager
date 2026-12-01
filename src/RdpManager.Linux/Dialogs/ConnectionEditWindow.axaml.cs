using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Dialogs;

public sealed partial class ConnectionEditWindow : Window
{
    private readonly Dictionary<string, Control> _sections = [];
    private bool? _twoColumns;

    public ConnectionEditWindow()
    {
        InitializeComponent();
        foreach (var panel in new[] { LeftColumn, RightColumn })
            foreach (var c in panel.Children)
                if (c.Name is { Length: > 0 } name)
                    _sections[name] = c;
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(double.IsNaN(Width) ? ConnectionEditLayout.TwoColumnsMinWidth : Width);
    }

    /// <summary>Due colonne se la finestra è larga, una sola (con «Schermi» per seconda) se è stretta.</summary>
    private void Arrange(double width)
    {
        bool two = ConnectionEditLayout.UseTwoColumns(width);
        if (_twoColumns == two)
            return;
        _twoColumns = two;
        var (left, right) = ConnectionEditLayout.Arrange(width);
        LeftColumn.Children.Clear();
        RightColumn.Children.Clear();
        foreach (var name in left)
            LeftColumn.Children.Add(_sections[name]);
        foreach (var name in right)
            RightColumn.Children.Add(_sections[name]);
        RightColumn.IsVisible = two;
        Columns.ColumnDefinitions[1].Width = new GridLength(two ? 16 : 0);
        Columns.ColumnDefinitions[2].Width = two ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LeftColumn.MaxWidth = two ? double.PositiveInfinity : ConnectionEditLayout.SingleColumnMaxWidth;
        LeftColumn.HorizontalAlignment = two ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectionEditViewModel vm && vm.TryCommit())
            Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
