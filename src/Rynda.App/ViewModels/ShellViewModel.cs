using System.ComponentModel;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Оболочка: разделы, навигация внутри раздела, раскладка «телефон / компьютер», вход, справка.
   Экраны разделов — отдельные модели (ScreenViewModel), оболочка только показывает текущую страницу Navigator. */
public sealed partial class ShellViewModel : ViewModelBase
{
    /* Уже этой ширины окно — телефонная раскладка */
    public const double PhoneWidth = 720;

    readonly Navigator navigator;
    readonly IncidentsViewModel incidents;
    readonly NavItem alertsItem;
    CancellationTokenSource? toastTimer;

    public ShellViewModel(AppSession session, ServersViewModel servers, ServicesViewModel services, SitesViewModel sites, BasesViewModel bases,
        AlertsViewModel alerts, HistoryViewModel history, SettingsViewModel settings, LoginViewModel login,
        IncidentsViewModel incidents, StartupNotice notice, SnapshotService snapshots, AddViewModel adding)
    {
        Session = session;
        Snapshots = snapshots;
        snapshots.Notice += text => ShowToast(text);
        Login = login;
        Adding = adding;
        adding.Said += ShowToast;
        IsPhone = OperatingSystem.IsAndroid();
        navigator = session.Navigator;
        this.incidents = incidents;

        var all = new Dictionary<Section, NavItem>
        {
            [Section.Servers] = new(Section.Servers, Tr("Серверы"), "Servers", "1"),
            [Section.Services] = new(Section.Services, Tr("Сервисы"), "Layers", "2"),
            [Section.Sites] = new(Section.Sites, Tr("Сайты"), "Globe", "3"),
            [Section.Bases] = new(Section.Bases, Tr("Базы"), "Disk", "4"),
            [Section.Alerts] = new(Section.Alerts, Tr("Алерты"), "Bell", "5"),
            [Section.History] = new(Section.History, Tr("История"), "History", "6"),
            [Section.Settings] = new(Section.Settings, Tr("Настройки"), "Settings", "7"),
        };
        alertsItem = all[Section.Alerts];
        Items = all.Values.ToList();
        // Телефон: пять пунктов, «Сервисы» открываются с экрана «Серверы», «Настройки» - шестерёнкой в шапке.
        // Компьютер: семь, «Настройки» внизу рельса
        PhoneItems = Items.Where(i => i.Section is not (Section.Services or Section.Settings)).ToList();
        RailItems = Items.Where(i => i.Section != Section.Settings).ToList();
        RailBottom = all[Section.Settings];

        navigator.SetRoot(Section.Servers, servers);
        navigator.SetRoot(Section.Services, services);
        navigator.SetRoot(Section.Sites, sites);
        navigator.SetRoot(Section.Bases, bases);
        navigator.SetRoot(Section.Alerts, alerts);
        navigator.SetRoot(Section.History, history);
        navigator.SetRoot(Section.Settings, settings);

        navigator.Changed += (_, _) => Sync(shown: true);
        session.Refreshed += (_, _) => { if (Page is ScreenViewModel s) _ = s.ReloadAsync(); };
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSession.AlertCount)) alertsItem.Badge = session.AlertCount;
            if (e.PropertyName is nameof(AppSession.NeedsSignIn) or nameof(AppSession.IsLocked)) UpdateLogin();
        };
        // Уведомление открыло инцидент — показать раздел «История»
        incidents.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IncidentsViewModel.IsOpen) && incidents.IsOpen && navigator.Current != Section.History)
                navigator.Select(Section.History);
        };
        navigator.Select(Section.Servers);
        Sync(shown: false);
        UpdateLogin();
        alertsItem.Badge = session.AlertCount;
        if (notice.Text is { } text) ShowToast(text);
    }

    public AppSession Session { get; }
    public SnapshotService Snapshots { get; }
    public LoginViewModel Login { get; }
    public AddViewModel Adding { get; }
    public IReadOnlyList<NavItem> Items { get; }
    public IReadOnlyList<NavItem> PhoneItems { get; }
    public IReadOnlyList<NavItem> RailItems { get; }
    public NavItem RailBottom { get; }

    /* Текущая страница (модель экрана на вершине стека раздела) */
    [ObservableProperty]
    public partial object? Page { get; private set; }

    /* Текущий экран устарел (сменился источник данных) и ещё не загрузился заново: показывать его нельзя */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StaleError), nameof(HasStaleError))]
    public partial bool PageStale { get; private set; }

    public string? StaleError => (Page as ScreenViewModel)?.Error;
    public bool HasStaleError => PageStale && StaleError is not null;

    ScreenViewModel? watched;

    void WatchPage()
    {
        if (watched is not null) watched.PropertyChanged -= OnPageState;
        watched = Page as ScreenViewModel;
        if (watched is not null) watched.PropertyChanged += OnPageState;
        UpdateStale();
    }

    void OnPageState(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ScreenViewModel.IsStale) or nameof(ScreenViewModel.Error)) UpdateStale();
    }

    void UpdateStale()
    {
        PageStale = watched?.IsStale == true;
        OnPropertyChanged(nameof(StaleError));
        OnPropertyChanged(nameof(HasStaleError));
    }

    /* Как сменилась страница — для анимации; выставляется раньше Page */
    [ObservableProperty]
    public partial NavigationKind PageKind { get; private set; }

    [ObservableProperty]
    public partial bool CanGoBack { get; private set; }

    [ObservableProperty]
    public partial bool IsPhone { get; private set; }

    [ObservableProperty]
    public partial bool ShowLogin { get; private set; }

    /* Android: вход нужен, а родной диалог закрыли («Позже») — содержимое закрыто экраном «Нужен вход» */
    [ObservableProperty]
    public partial bool ShowLock { get; private set; }

    [RelayCommand]
    void RequestSignIn() => Session.RequestSignIn();

    [RelayCommand]
    void EnterDemo() => Session.EnterDemo();

    [ObservableProperty]
    public partial bool IsHelpOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    public partial string? ToastText { get; private set; }

    public bool HasToast => !string.IsNullOrEmpty(ToastText);

    /* Раскладку выставляет вид по ширине окна; на Android всегда телефон */
    public void SetWidth(double width)
    {
        var phone = OperatingSystem.IsAndroid() || width < PhoneWidth;
        IsPhone = phone;
        Session.IsCompact = phone;
    }

    void UpdateLogin()
    {
        ShowLogin = Session.NeedsSignIn && !OperatingSystem.IsAndroid();
        ShowLock = Session.NeedsSignIn && Session.IsLocked && OperatingSystem.IsAndroid();
    }

    void Sync(bool shown)
    {
        foreach (var item in Items) item.IsSelected = item.Section == navigator.Current;
        CanGoBack = navigator.CanGoBack;
        PageKind = navigator.LastKind;
        var page = navigator.Page;
        if (ReferenceEquals(page, Page)) return;
        Page = page;
        WatchPage();
        if (shown && page is ScreenViewModel screen) screen.OnShown();
    }

    [RelayCommand]
    void Select(NavItem item) => navigator.Select(item.Section);

    public void SelectSection(Section section) => navigator.Select(section);

    /* Esc и «Назад»: сначала справка, потом лист на экране (карточка сервиса или инцидента, форма, подтверждение), потом шаг назад в разделе, потом карточка инцидента внутри «Истории» */
    [RelayCommand]
    public void Back() => GoBack(toHome: false);

    /* Системная «Назад» Android: то же, что Esc, а в корне раздела — к «Серверам». Ложь — назад некуда, приложение уходит в фон */
    public bool GoBack(bool toHome)
    {
        if (IsHelpOpen) IsHelpOpen = false;
        else if (Adding.CloseOrBack()) { }
        else if (Page is ScreenViewModel screen && screen.CloseSheet()) { }
        else if (navigator.Pop()) { }
        else if (navigator.Current == Section.History && incidents.IsShowingDetail) _ = incidents.ReturnToListAsync();
        else if (toHome && !ShowLogin && !ShowLock && navigator.Current != Section.Servers) navigator.Select(Section.Servers);
        else return false;
        return true;
    }

    [RelayCommand]
    void ToggleHelp() => IsHelpOpen = !IsHelpOpen;

    /* Короткое сообщение внизу экрана (уведомления, настройки) */
    public void ShowToast(string text)
    {
        ToastText = text;
        toastTimer?.Cancel();
        var timer = toastTimer = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(5), timer.Token).ContinueWith(_ =>
        {
            if (timer.IsCancellationRequested) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (toastTimer == timer) ToastText = null; });
        }, TaskScheduler.Default);
    }
}
