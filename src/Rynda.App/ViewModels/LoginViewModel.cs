using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;

namespace Rynda.App.ViewModels;

/* Экран входа на компьютере: пароль и «Войти»; если пароль временный — вторым шагом новый пароль
   (по образцу rynda login / rynda password и диалогов Android). Вместо адреса годится код подключения из мастера установки:
   первое устройство придумывает пароль, следующие входят сразу. Ошибки — словами из ответа API. */
public sealed partial class LoginViewModel : ViewModelBase
{
    readonly IAccount account;
    readonly AppSession session;

    readonly ClientOptions? options;
    readonly Func<string, Task<FoundServer>> find;
    FoundServer? found;   // введён код: сервер найден, осталось придумать пароль

    /* options = null (проверки, образцы данных) - адрес не спрашивается. find - проверка адреса, в проверках своя */
    public LoginViewModel(IAccount account, AppSession session, ClientOptions? options = null, Func<string, Task<FoundServer>>? find = null)
    {
        this.account = account;
        this.session = session;
        this.options = options;
        this.find = find ?? (text => ServerAddress.FindAsync(text));
        AskAddress = options is { IsSet: false };
        Address = options is { IsSet: true } ? options.ApiBase.AbsoluteUri.TrimEnd('/') : "";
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
    [NotifyPropertyChangedFor(nameof(CanChangeAddress))]
    [NotifyPropertyChangedFor(nameof(NeedsSecond))]
    [NotifyPropertyChangedFor(nameof(SecondLabel))]
    public partial bool MustChange { get; private set; }

    /* Сервер новый, пароля на нём ещё нет: придумать и повторить */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyPropertyChangedFor(nameof(PasswordLabel))]
    [NotifyPropertyChangedFor(nameof(Button))]
    [NotifyPropertyChangedFor(nameof(CanChangeAddress))]
    [NotifyPropertyChangedFor(nameof(Server))]
    [NotifyPropertyChangedFor(nameof(NeedsSecond))]
    [NotifyPropertyChangedFor(nameof(SecondLabel))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial bool IsNew { get; private set; }

    public bool NeedsSecond => MustChange || IsNew;
    public string SecondLabel => IsNew ? Tr("Ещё раз") : Tr("Новый пароль");

    /* Первый шаг - адрес сервера; следующий, с паролем, показывается, когда адрес известен */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyPropertyChangedFor(nameof(Button))]
    [NotifyPropertyChangedFor(nameof(CanChangeAddress))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial bool AskAddress { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Address { get; set; } = "";

    public string Server => IsNew ? found!.Host : options is { IsSet: true } ? Labels.Host(options.ApiBase.AbsoluteUri) : "";
    public bool CanChangeAddress => (options is { IsSet: true } || IsNew) && !AskAddress && !MustChange;

    [RelayCommand]
    void ChangeAddress()
    {
        (Password, NewPassword) = ("", "");
        (found, IsNew) = (null, false);
        Error = null;
        AskAddress = true;
    }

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
    public string Title => AskAddress ? Tr("Ваш сервер Rynda") : IsNew ? Tr("Сервер найден") : MustChange ? Tr("Смените пароль") : Tr("Вход в Rynda");
    public string PasswordLabel => MustChange ? Tr("Текущий пароль") : Tr("Пароль");
    public string Hint => AskAddress ? Tr("Введите код подключения из конца установки или адрес сервера, если пароль уже есть.")
        : IsNew ? Tr($"Версия {found!.Pairing!.Version}. Придумайте пароль от 12 знаков, он понадобится на других устройствах.") : MustChange ? Tr("Пароль временный. Придумайте постоянный.") : Tr("Введите пароль, чтобы увидеть серверы.");
    public string Button => AskAddress ? Tr("Продолжить") : IsNew ? Tr("Готово") : MustChange ? Tr("Сменить пароль") : Tr("Войти");

    bool CanSubmit() => !IsBusy && (AskAddress ? !string.IsNullOrWhiteSpace(Address)
        : !string.IsNullOrEmpty(Password) && (!NeedsSecond || !string.IsNullOrEmpty(NewPassword)));

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    async Task SubmitAsync()
    {
        IsBusy = true;
        Error = null;
        try
        {
            if (AskAddress)
            {
                var server = await find(Address);
                if (server.Pairing is { NeedsPassword: true })
                {
                    (found, IsNew, AskAddress) = (server, true, false);
                    return;
                }
                if (server.Pairing is not null) await account.PairAsync(server, null);
                Enter(server);
                return;
            }
            if (IsNew)
            {
                if (Password != NewPassword) { Error = Tr("Пароли не совпадают."); return; }
                await account.PairAsync(found!, Password);
                Enter(found!);
                return;
            }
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
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException or ArgumentException)
        {
            Error = e.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /* Другой язык: до входа настройки недоступны, поэтому кнопка есть и здесь */
    public string OtherLanguage => IsEnglish ? "Русский" : "English";   /* ru */

    [RelayCommand]
    void SwitchLanguage() => session.UseLanguage(IsEnglish ? Russian : English);

    /* «Посмотреть демо»: без входа, на встроенном снимке данных */
    [RelayCommand]
    void Demo()
    {
        Password = "";
        Error = null;
        session.EnterDemo();
    }

    /* Сервер другой - приложение собирает службы заново уже с ним; тот же - остаётся войти, а по коду уже вошли */
    void Enter(FoundServer server)
    {
        if (server.Api != options?.ApiBase || server.Pin is not null && server.Pin != options.Pin)
        {
            if (!session.UseServer(server.Api, server.Pin)) Error = session.SaveProblem;
            return;
        }
        AskAddress = false;
        if (server.Pairing is not null) Finish();
    }

    void Finish()
    {
        (found, IsNew) = (null, false);
        Password = "";
        NewPassword = "";
        MustChange = false;
        session.NotifySignedIn();
    }
}
