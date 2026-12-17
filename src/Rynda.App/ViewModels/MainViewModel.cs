using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Главная модель приложения: оболочка с разделами (Shell), история инцидентов (Incidents — к ней подключаются
   платформы: вход, уведомления) и короткие сообщения. Название и версия — для «О программе». */
public sealed partial class MainViewModel(ClientOptions client, StartupNotice notice, ShellViewModel shell, IncidentsViewModel incidents) : ViewModelBase
{
    public ShellViewModel Shell => shell;
    public IncidentsViewModel Incidents => incidents;

    public string Title => AppInfo.Name;

    public string Subtitle => Tr($"Версия {AppInfo.Version} · ") + (client.IsSet ? $"API {client.ApiBase}" : Tr("сервер не задан"));

    /* Сообщение платформы (уведомление пришло, связь с уведомлениями прервалась): всплывает внизу окна */
    [ObservableProperty]
    public partial string? Status { get; set; } = notice.Text;

    partial void OnStatusChanged(string? value)
    {
        if (!string.IsNullOrEmpty(value)) shell.ShowToast(value);
    }
}
