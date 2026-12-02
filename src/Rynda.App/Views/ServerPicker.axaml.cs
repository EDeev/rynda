using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ServerPicker : UserControl
{
    public static readonly StyledProperty<IEnumerable<ServerOption>?> OptionsProperty =
        AvaloniaProperty.Register<ServerPicker, IEnumerable<ServerOption>?>(nameof(Options));

    public ServerPicker() => InitializeComponent();

    /* Пункты списка: «Все серверы» и серверы */
    public IEnumerable<ServerOption>? Options { get => GetValue(OptionsProperty); set => SetValue(OptionsProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OptionsProperty) this.FindControl<ItemsControl>("List")!.ItemsSource = Options;
    }

    /* Меню у чипа (компьютер): открывается ровно под ним, зазор 6 px, край по краю чипа. Один вид для «Истории» и «Сервисов» */
    public static void Show(Control anchor, IEnumerable<ServerOption> options, Action<string> picked, bool alignRight = false)
    {
        var picker = new ServerPicker { Options = options };
        var flyout = new Flyout
        {
            Content = picker, ShowMode = FlyoutShowMode.Standard, VerticalOffset = 6,
            Placement = alignRight ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.BottomEdgeAlignedLeft,
        };
        flyout.FlyoutPresenterClasses.Add("svc");
        picker.Picked += (_, code) =>
        {
            flyout.Hide();
            picked(code);
        };
        flyout.ShowAt(anchor);
    }

    /* Сервер выбран: код ("all" — все) */
    public event EventHandler<string>? Picked;

    void OnPick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerOption o }) Picked?.Invoke(this, o.Code);
    }
}
