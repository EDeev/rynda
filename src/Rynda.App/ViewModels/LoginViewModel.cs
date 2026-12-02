using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;

namespace Rynda.App.ViewModels;

/* Экран входа на компьютере: пароль и «Войти»; если пароль временный — вторым шагом новый пароль
   (по образцу rynda login / rynda password и диалогов Android). Ошибки — словами из ответа API. */
public sealed partial class LoginViewModel : ViewModelBase
{
    readonly IAccount account;
    readonly AppSession session;

    public LoginViewModel(IAccount account, AppSession session)
    {
        this.account = account;
        this.session = session;
        // Вошли, но пароль ещё временный (API отвечает «смените пароль») — сразу второй шаг
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSession.MustChangePassword) && session.MustChangePassword) MustChange = true;
            if (e.PropertyName is nameof(AppSession.OfflineReason) or nameof(AppSession.IsLocked))
            {
                OnPropertyChanged(nameof(Notice));
                OnPropertyChanged(nameof(HasNotice));
            }
        };
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyPropertyChangedFor(nameof(PasswordLabel))]
    [NotifyPropertyChangedFor(nameof(Button))]
    public partial bool MustChange { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial bool IsBusy { get; private set; }

    public bool HasError => Error is not null;

    /* Почему пришлось войти заново (вход отозван; сохранённый вход стереть не удалось) */
    public string? Notice => session.IsLocked ? session.OfflineReason : null;
    public bool HasNotice => Notice is not null;
    public string Title => MustChange ? "Смените пароль" : "Вход в Rynda";
    public string PasswordLabel => MustChange ? "Текущий пароль" : "Пароль";
    public string Hint => MustChange ? "Пароль временный. Придумайте постоянный." : "Введите пароль, чтобы увидеть серверы.";
    public string Button => MustChange ? "Сменить пароль" : "Войти";

    bool CanSubmit() => !IsBusy && !string.IsNullOrEmpty(Password) && (!MustChange || !string.IsNullOrEmpty(NewPassword));

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    async Task SubmitAsync()
    {
        IsBusy = true;
        Error = null;
        try
        {
            if (MustChange)
            {
                await account.ChangePasswordAsync(Password, NewPassword);
                Finish();
                return;
            }
            var result = await account.SignInAsync(Password);
            if (result.MustChangePassword)
            {
                MustChange = true;
                return;
            }
            Finish();
        }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            Error = e.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /* «Посмотреть демо»: без входа, на встроенном снимке данных */
    [RelayCommand]
    void Demo()
    {
        Password = "";
        Error = null;
        session.EnterDemo();
    }

    void Finish()
    {
        Password = "";
        NewPassword = "";
        MustChange = false;
        session.NotifySignedIn();
    }
}
