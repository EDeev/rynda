using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.Services;
using Rynda.App.ViewModels;

namespace Rynda.App.Controls;

public partial class StatusBanner : UserControl
{
    AppSession? session;

    public StatusBanner() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (session is not null) session.PropertyChanged -= OnSession;
        session = (DataContext as ScreenViewModel)?.Session;
        if (session is not null) session.PropertyChanged += OnSession;
        Update();
    }

    void OnSession(object? sender, PropertyChangedEventArgs e) => Update();

    void OnAction(object? sender, RoutedEventArgs e)
    {
        if (session is null) return;
        if (session.State == ConnectionState.Offline) _ = session.RefreshCommand.ExecuteAsync(null);
        else session.Navigator.Select(Section.Alerts);
    }

    static string Alerts(int n) =>
        $"{n} {(n % 10 == 1 && n % 100 != 11 ? Tr("алерт") : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? Tr("алерта") : Tr("алертов"))}";

    void Update()
    {
        var box = this.FindControl<Border>("Box")!;
        var state = session?.State ?? ConnectionState.Online;
        box.IsVisible = state != ConnectionState.Online;
        box.Classes.Set("off", state == ConnectionState.Offline);
        if (session is null || state == ConnectionState.Online) return;
        var glyph = this.FindControl<Icon>("Glyph")!;
        var heading = this.FindControl<TextBlock>("Heading")!;
        var body = this.FindControl<TextBlock>("Body")!;
        var action = this.FindControl<Button>("Action")!;
        if (state == ConnectionState.Offline)
        {
            glyph.Kind = "WifiOff";
            heading.Text = session.NeedsSignIn ? Tr("Нужен вход") : Tr("Нет связи с API");
            body.Text = session.UpdatedAt is null ? session.OfflineReason : Tr($"Сохранённые данные от {session.TimeText(session.UpdatedAt.Value)}");
            action.Content = Tr("Повторить");
        }
        else
        {
            glyph.Kind = "Warning";
            heading.Text = session.AlertCount > 0 ? Tr($"Есть сбой · {Alerts(session.AlertCount)}") : Tr("Есть сбой");
            body.Text = session.ProblemText;
            action.Content = Tr("Алерты");
        }
    }
}
