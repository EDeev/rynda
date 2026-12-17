using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ShellView : UserControl
{
    static HelpRow[] Hotkeys =>
    [
        new(["F1"], Tr("Справка")),
        new(["R", "F5"], Tr("Обновить данные")),
        new(["Ctrl", "S"], Tr("Сохранить снимок состояния")), new(["Ctrl", "O"], Tr("Открыть снимок")),
        new(["1"], Tr("Серверы")), new(["2"], Tr("Сервисы")), new(["3"], Tr("Сайты")),
        new(["4"], Tr("Базы")), new(["5"], Tr("Алерты")), new(["6"], Tr("История")), new(["7"], Tr("Настройки")),
        new(["Esc"], Tr("Назад или закрыть окно")),
    ];

    static HelpRow[] Commands =>
    [
        new(["rynda"], Tr("Сводка: серверы, сервисы и алерты в одном экране")),
        new(["rynda watch"], Tr("Следить за состоянием, экран обновляется сам")),
        new([Tr("rynda server <код>")], Tr("Карточка сервера: показатели и графики")),
        new(["rynda add site"], Tr("Добавить сайт, порт, сервер, базу или ссылку")),
        new(["rynda alerts"], Tr("Активные алерты и история за 30 дней")),
        new(["rynda incidents"], Tr("Журнал инцидентов: что случилось и сколько длилось")),
        new(["--json"], Tr("Любая команда выдаст данные в JSON, удобно для скриптов")),
    ];

    readonly ShiftFadeTransition transition = new();

    public ShellView()
    {
        InitializeComponent();
        this.FindControl<TransitioningContentControl>("Page")!.PageTransition = transition;
        transition.Loader = this.FindControl<ArcMark>("Loader");
        this.FindControl<ItemsControl>("KeyList")!.ItemsSource = Hotkeys;
        this.FindControl<ItemsControl>("CliList")!.ItemsSource = Commands;
        // Горячие клавиши — на уровне окна: если фокус ни на чём (щёлкнули по пустому месту), нажатие приходит самому
        // окну и до этой страницы не дошло бы. Ловим раньше всех (Tunnel), но не мешаем вводу текста
        AttachedToVisualTree += (_, _) =>
        {
            keysOwner = TopLevel.GetTopLevel(this);
            keysOwner?.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            if (keysOwner is not null) keysOwner.BackRequested += OnBackRequested;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            keysOwner?.RemoveHandler(KeyDownEvent, OnKeyDown);
            if (keysOwner is not null) keysOwner.BackRequested -= OnBackRequested;
            keysOwner = null;
        };
        SizeChanged += (_, e) => Model?.SetWidth(e.NewSize.Width / Scale);
    }

    TopLevel? keysOwner;

    ShellViewModel? Model => DataContext as ShellViewModel;

    /* Масштаб интерфейса из настроек: 1,0 = 100 % */
    double Scale => Model is { } m ? m.Session.Scale / 100.0 : 1;

    void ApplyScale()
    {
        if (Model is not { } model) return;
        var zoom = this.FindControl<LayoutTransformControl>("Zoom")!;
        zoom.LayoutTransform = Scale == 1 ? null : new Avalonia.Media.ScaleTransform(Scale, Scale);
        // Окно «стало уже» или «шире» для раскладки: телефон или компьютер считается по ширине после масштаба
        if (Bounds.Width > 0) model.SetWidth(Bounds.Width / Scale);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (Model is not { } model) return;
        model.PropertyChanged += OnModel;
        model.Session.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(AppSession.Scale)) ApplyScale(); };
        transition.Kind = model.PageKind;
        ApplyScale();
    }

    void OnModel(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.PageKind) && Model is { } model) transition.Kind = model.PageKind;
    }

    void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NavItem item }) Model?.SelectSection(item.Section);
    }

    void OnGear(object? sender, RoutedEventArgs e) => Model?.SelectSection(Section.Settings);

    void CloseHelp(object? sender, PointerPressedEventArgs e)
    {
        if (Model is { } model) model.IsHelpOpen = false;
    }

    /* Клавиши компьютера: 1–7 — разделы, R и F5 — обновить, Esc — назад, F1 — справка, Ctrl+S и Ctrl+O — снимок */
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Model is not { } model || e.Handled) return;
        if (e.Source is TextBox || model.ShowLogin) return;
        // Ctrl+S и Ctrl+O — снимок состояния; по физической клавише, чтобы работало и в русской раскладке
        if (e.KeyModifiers == KeyModifiers.Control && e.PhysicalKey is PhysicalKey.S or PhysicalKey.O)
        {
            e.Handled = true;
            _ = e.PhysicalKey == PhysicalKey.S
                ? SnapshotDialogs.SaveAsync(this, model.Snapshots)
                : SnapshotDialogs.OpenAsync(this, model.Snapshots);
            return;
        }
        if (e.KeyModifiers is not (KeyModifiers.None)) return;
        // Физическая клавиша, а не символ: при русской раскладке R даёт «к», и по символу клавиша не узнавалась бы
        switch (e.PhysicalKey)
        {
            case PhysicalKey.Digit1 or PhysicalKey.NumPad1: model.SelectSection(Section.Servers); break;
            case PhysicalKey.Digit2 or PhysicalKey.NumPad2: model.SelectSection(Section.Services); break;
            case PhysicalKey.Digit3 or PhysicalKey.NumPad3: model.SelectSection(Section.Sites); break;
            case PhysicalKey.Digit4 or PhysicalKey.NumPad4: model.SelectSection(Section.Bases); break;
            case PhysicalKey.Digit5 or PhysicalKey.NumPad5: model.SelectSection(Section.Alerts); break;
            case PhysicalKey.Digit6 or PhysicalKey.NumPad6: model.SelectSection(Section.History); break;
            case PhysicalKey.Digit7 or PhysicalKey.NumPad7: model.SelectSection(Section.Settings); break;
            case PhysicalKey.R or PhysicalKey.F5: Logo()?.Activate(); break;
            case PhysicalKey.Escape: model.Back(); break;
            case PhysicalKey.F1: model.ToggleHelpCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    /* Системная кнопка или жест «Назад» на Android: не обработали — приложение закроется, поэтому сначала шаг назад внутри */
    void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!e.Handled && Model is { } model && model.GoBack(toHome: true)) e.Handled = true;
    }

    /* Колокол качается и на нажатии клавиши: берём ту кнопку-логотип, что сейчас видна */
    LogoButton? Logo() => this.FindControl<LogoButton>(Model!.IsPhone ? "PhoneLogo" : "RailLogo");
}
