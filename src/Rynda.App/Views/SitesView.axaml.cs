using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class SitesView : UserControl
{
    TopLevel? top;

    public SitesView() => InitializeComponent();

    SitesViewModel? Model => DataContext as SitesViewModel;

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        top = TopLevel.GetTopLevel(this);
        top?.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        top?.RemoveHandler(KeyDownEvent, OnKeyDown);
        top = null;
        base.OnDetachedFromVisualTree(e);
    }

    /* Ctrl+F на компьютере — в поле поиска */
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.PhysicalKey != PhysicalKey.F || e.KeyModifiers != KeyModifiers.Control || Model is not { } m || m.Session.IsCompact) return;
        var box = this.FindControl<TextBox>("SearchBox")!;
        box.Focus();
        box.SelectAll();
        e.Handled = true;
    }

    void OnChip(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GroupChip chip }) Model?.SelectGroup(chip.Id);
    }

    void OnClear(object? sender, RoutedEventArgs e)
    {
        if (Model is { } m) m.Query = "";
        this.FindControl<TextBox>("SearchBox")!.Focus();
    }

    void OnAddSite(object? sender, RoutedEventArgs e) => Model?.Adding?.OpenCommand.Execute(AddKind.Site);

    /* Открыть ссылку в браузере; в режиме правки и у порта - его настройки */
    async void OnLink(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LinkRow row }) return;
        if (row.IsEditMode || !row.CanOpen)
        {
            Model?.Edit(row);
            return;
        }
        if (!Uri.TryCreate(row.Url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")) return;   // только http и https: адреса из файла снимка чужие
        if (TopLevel.GetTopLevel(this) is { } tl) await tl.Launcher.LaunchUriAsync(uri);
    }
}
