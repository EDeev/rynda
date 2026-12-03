using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;

namespace Rynda.App.Controls;

/* Заголовок экрана: крупное название (h1), под ним подзаголовок («обновлено в 23:27» по умолчанию) и справа плашка
   состояния. На телефоне плашка уже в шапке оболочки, поэтому здесь скрыта (стиль .phone). Содержимое (Content) —
   свои элементы справа, например переключатель периода.
     <c:ScreenHeader Title="Серверы" />
     <c:ScreenHeader Title="Алерты" Subtitle="{Binding Summary}"> <ListBox Classes="seg">…</ListBox> </c:ScreenHeader>
   Сеанс (AppSession) берёт из DataContext — модели экрана (ScreenViewModel). Шаблон — в Theme/Controls.axaml. */
public class ScreenHeader : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<ScreenHeader, string?>(nameof(Title));
    public static readonly StyledProperty<string?> SubtitleProperty = AvaloniaProperty.Register<ScreenHeader, string?>(nameof(Subtitle));
    public static readonly StyledProperty<string?> ShownSubtitleProperty = AvaloniaProperty.Register<ScreenHeader, string?>(nameof(ShownSubtitle));
    public static readonly StyledProperty<ConnectionState> StateProperty = AvaloniaProperty.Register<ScreenHeader, ConnectionState>(nameof(State));

    public static readonly StyledProperty<bool> IsDemoProperty = AvaloniaProperty.Register<ScreenHeader, bool>(nameof(IsDemo));

    public static readonly StyledProperty<bool> IsSnapshotProperty = AvaloniaProperty.Register<ScreenHeader, bool>(nameof(IsSnapshot));

    AppSession? session;

    protected override Type StyleKeyOverride => typeof(ScreenHeader);

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    /* Подзаголовок; не задан — «обновлено в ЧЧ:ММ» / «данные от ЧЧ:ММ» из AppSession */
    public string? Subtitle { get => GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
    public string? ShownSubtitle { get => GetValue(ShownSubtitleProperty); private set => SetValue(ShownSubtitleProperty, value); }
    public ConnectionState State { get => GetValue(StateProperty); private set => SetValue(StateProperty, value); }
    public bool IsDemo { get => GetValue(IsDemoProperty); private set => SetValue(IsDemoProperty, value); }
    public bool IsSnapshot { get => GetValue(IsSnapshotProperty); private set => SetValue(IsSnapshotProperty, value); }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (session is not null) session.PropertyChanged -= OnSession;
        session = (DataContext as ScreenViewModel)?.Session;
        if (session is not null) session.PropertyChanged += OnSession;
        Update();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SubtitleProperty) Update();
    }

    void OnSession(object? sender, PropertyChangedEventArgs e) => Update();

    void Update()
    {
        ShownSubtitle = Subtitle ?? session?.UpdatedText;
        State = session?.State ?? ConnectionState.Online;
        IsDemo = session?.IsDemo ?? false;
        IsSnapshot = session?.IsSnapshot ?? false;
    }
}
