using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ServiceDetailView : UserControl
{
    public ServiceDetailView() => InitializeComponent();

    void OnClose(object? sender, RoutedEventArgs e) => (DataContext as ServiceDetailViewModel)?.Close();

    void OnShowAll(object? sender, RoutedEventArgs e) => (DataContext as ServiceDetailViewModel)?.ExpandAll();
}
