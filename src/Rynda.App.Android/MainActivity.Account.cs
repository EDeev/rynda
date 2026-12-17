using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Text;
using Android.Text.Method;
using Android.Views;
using Android.Widget;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using Xamarin.Google.MLKit.Vision.CodeScanner;
using Build = Android.OS.Build;

namespace Rynda.App.Android;

public partial class MainActivity
{
    const string NotificationsPermission = "android.permission.POST_NOTIFICATIONS";
    CancellationTokenSource? foreground;

    string? scanned;         // ссылка с кодом подключения, по которой открыли приложение
    bool languageRequested;  // в диалоге адреса выбрали другой язык
    bool demoRequested;      // в диалоге входа нажали «Демо»
    bool addressRequested;   // в диалоге пароля нажали на адрес сервера: спросить его заново
    AppSession? subscribed;  // на чьи события подписан экран: после смены сервера службы уже другие

    protected override void OnStart()
    {
        base.OnStart();
        OpenNotification(Intent);
        var session = App.Services.GetRequiredService<AppSession>();
        session.SetActive(true);
        subscribed = session;
        App.Recreated = Recreate;   // указали адрес сервера: экран создаётся заново уже с новыми службами
        session.DemoExited += OnSignInNeeded;
        session.SnapshotClosed += OnSignInNeeded;
        session.SnapshotOpened += OnSnapshotOpened;
        session.SignInRequested += OnSignInNeeded;
        StartForeground();
    }

    void StartForeground()
    {
        foreground?.Cancel();
        foreground?.Dispose();
        foreground = new CancellationTokenSource();
        _ = ForegroundAsync(foreground.Token);
    }

    /* Вышли из демо или закрыли снимок в настройках или нажали «Войти» на экране «Нужен вход» — снова вход (родной диалог), уведомления, связь */
    void OnSignInNeeded(object? sender, EventArgs e) => StartForeground();

    /* Открыли снимок — живая связь (история, уведомления) закрывается: поверх файла живые инциденты не открываются */
    void OnSnapshotOpened(object? sender, SnapshotManifest manifest)
    {
        foreground?.Cancel();
        App.Services.GetRequiredService<MainViewModel>().Incidents.EndSession();
    }

    protected override void OnStop()
    {
        if (subscribed is { } session)
        {
            session.DemoExited -= OnSignInNeeded;
            session.SnapshotClosed -= OnSignInNeeded;
            session.SnapshotOpened -= OnSnapshotOpened;
            session.SignInRequested -= OnSignInNeeded;
            subscribed = null;
        }
        foreground?.Cancel();
        foreground?.Dispose();
        foreground = null;
        App.Services.GetRequiredService<MainViewModel>().Incidents.Suspend();
        App.Services.GetRequiredService<AppSession>().SetActive(false);   // в фоне данные не опрашиваются
        base.OnStop();
    }

    async Task ForegroundAsync(CancellationToken cancellationToken)
    {
        var services = App.Services;
        if (scanned is { } link)
        {
            scanned = null;
            if (await ConnectByLinkAsync(link, cancellationToken)) return;
        }
        if (services.GetRequiredService<AppSession>() is { IsDemo: true } or { IsSnapshot: true }) return;   // демо и снимок: без входа, уведомлений и связи с API
        var options = services.GetRequiredService<ClientOptions>();
        var settings = services.GetRequiredService<SettingsStore>();
        var view = services.GetRequiredService<MainViewModel>();
        if (!options.IsSet)
        {
            view.Incidents.EndSession();
            await ChooseServerAsync(options, cancellationToken);
            return;   // указали - экран создаётся заново и входит уже туда
        }
        var tokens = new AndroidTokenStore(this, options.ApiBase);
        services.GetRequiredService<TokenHolder>().Use(tokens);   // общие экраны читают тот же токен
        using var http = ApiClient.CreateHttp(options, client: "android");
        var api = new ApiClient(http, tokens);
        try
        {
            bool? mustChange = null;
            try
            {
                if (api.SignedIn) mustChange = (await api.MeAsync(cancellationToken)).MustChangePassword;
            }
            catch (SignInRequiredException)
            {
                tokens.Clear();
                services.GetRequiredService<AppSession>().ForgetSignIn();   // вход отозван — сохранённые данные стираются
            }
            catch (TokenStoreException) { }
            catch (ApiUnavailableException) { mustChange = false; }

            if (mustChange is null)
            {
                view.Incidents.EndSession();
                var configuration = settings.Load().Settings;
                var installation = configuration.InstallationId ?? Guid.NewGuid();
                if (configuration.InstallationId is null)
                    settings.Save(configuration with { InstallationId = installation });
                // Опечатка в пароле или недоступный сервер — показываем причину и спрашиваем снова, пока не войдём или не отменим.
                while (mustChange is null)
                {
                    var password = await AskForPasswordAsync(false, cancellationToken, options);
                    if (password is null)
                    {
                        if (addressRequested)
                        {
                            if (await ChooseServerAsync(options, cancellationToken)) return;
                            continue;
                        }
                        var session = services.GetRequiredService<AppSession>();
                        if (demoRequested) session.EnterDemo();
                        else session.Lock();   // «Позже» — содержимое закрыто до входа
                        return;
                    }
                    try
                    {
                        var login = await api.LoginAsync(password.Value.Current, Build.Model ?? "Android", "android", installation, cancellationToken);
                        mustChange = login.MustChangePassword;
                    }
                    catch (Exception e) when (e is ApiException or ApiUnavailableException)
                    {
                        ShowError(e.Message);
                    }
                }
            }
            if (mustChange == true)
            {
                view.Incidents.EndSession();
                if (!await ChangeTemporaryPasswordAsync(api, cancellationToken))
                {
                    services.GetRequiredService<AppSession>().Lock();
                    return;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            services.GetRequiredService<AppSession>().NotifySignedIn();   // вошли — общие экраны загружают данные
            AndroidAlerts.CreateChannels(this);
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(NotificationsPermission) != Permission.Granted
                && !GetPreferences(FileCreationMode.Private)!.GetBoolean("asked-notifications", false))
            {
                GetPreferences(FileCreationMode.Private)!.Edit()!.PutBoolean("asked-notifications", true)!.Apply();
                RequestPermissions([NotificationsPermission], 1);
            }

            await Task.WhenAll(view.Incidents.ConnectSessionAsync(tokens), RegisterAsync(this, options, tokens, view, cancellationToken),
                new AlertStream(options, tokens).ListenAsync(async received =>
                {
                    var message = received.Here();
                    if (cancellationToken.IsCancellationRequested) return;
#if DEBUG
                    global::Android.Util.Log.Debug("Rynda", $"SignalR: событие {message.Id}");
#endif
                    var decision = NotificationPolicy.Decide(message, settings.Load().Settings, DateTime.Now);
                    if (decision == NotificationDecision.Drop) return;
                    await Dispatcher.UIThread.InvokeAsync(() => view.Status = $"{message.Title}: {message.Body}");
                    AndroidAlerts.Show(this, options.ApiBase, message.Id, message.Title, message.Body,
                        decision == NotificationDecision.ShowSilently);
                }, state => Dispatcher.UIThread.Post(() =>
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    if (state == AlertStreamState.SignInRequired) view.Incidents.EndSession();
                    view.Status = state switch
                    {
                        AlertStreamState.Connected => Tr("Уведомления в реальном времени подключены."),
                        AlertStreamState.Reconnecting => Tr("Связь прервана. Восстанавливаем подключение к уведомлениям."),
                        _ => Tr("Вход больше не действует. Откройте Rynda и войдите заново.")
                    };
                }), cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException or IOException or InvalidOperationException)
        {
            view.Status = e.Message;
        }
    }

    /* Спросить адрес, проверить, что там отвечает Rynda, и записать. true - сервер сменился (экран пересоздаётся) или вход
       отложен; false - адрес оставили прежним */
    async Task<bool> ChooseServerAsync(ClientOptions options, CancellationToken cancellationToken)
    {
        var session = App.Services.GetRequiredService<AppSession>();
        var typed = options.IsSet ? options.ApiBase.AbsoluteUri.TrimEnd('/') : "";
        while (true)
        {
            languageRequested = false;
            var text = await AskForAddressAsync(typed, cancellationToken);
            if (languageRequested) return session.UseLanguage(IsEnglish ? Russian : English);   // экран создаётся заново
            if (text is null)
            {
                if (options.IsSet) return false;
                if (demoRequested) session.EnterDemo();
                else session.Lock();
                return true;
            }
            typed = text;
            try
            {
                var server = await ServerAddress.FindAsync(text, client: "android", ct: cancellationToken);
                if (server.Pairing is not null && !await PairAsync(server, cancellationToken)) continue;
                if (server.Pairing is null && server.Api == options.ApiBase) return false;
                if (Enter(session, options, server)) return true;
            }
            catch (Exception e) when (e is ArgumentException or ApiUnavailableException or ApiException or TokenStoreException)
            {
                ShowError(e.Message);
            }
        }
    }

    /* Сервер другой - приложение пересоздаёт экран уже с ним; тот же - вход начинается заново, токен уже на месте */
    bool Enter(AppSession session, ClientOptions options, FoundServer server)
    {
        if (server.Api == options.ApiBase && (server.Pin is null || server.Pin == options.Pin))
        {
            StartForeground();
            return true;
        }
        if (session.UseServer(server.Api, server.Pin)) return true;
        ShowError(session.SaveProblem ?? Tr("Настройки не сохранились"));
        return false;
    }

    /* Вход по коду: первое устройство придумывает пароль, следующим он не нужен. false - передумали */
    async Task<bool> PairAsync(FoundServer server, CancellationToken cancellationToken)
    {
        var settings = App.Services.GetRequiredService<SettingsStore>();
        var configuration = settings.Load().Settings;
        var installation = configuration.InstallationId ?? Guid.NewGuid();
        if (configuration.InstallationId is null) settings.Save(configuration with { InstallationId = installation });
        while (true)
        {
            string? password = null;
            if (server.Pairing!.NeedsPassword)
            {
                if (await AskForNewPasswordAsync(server, cancellationToken) is not { } typed) return false;
                if (typed.Password != typed.Repeat) { ShowError(Tr("Пароли не совпадают.")); continue; }
                password = typed.Password;
            }
            try
            {
                await server.PairAsync(password, Build.Model ?? "Android", "android", installation, new AndroidTokenStore(this, server.Api), ct: cancellationToken);
                return true;
            }
            catch (ApiException e) when (e.Code == "weak_password") { ShowError(e.Message); }
        }
    }

    /* Ссылку мог подсунуть и чужой сайт: спрашиваем, прежде чем сменить сервер */
    async Task<bool> ConnectByLinkAsync(string link, CancellationToken cancellationToken)
    {
        var services = App.Services;
        var options = services.GetRequiredService<ClientOptions>();
        try
        {
            if (ConnectCode.Parse(link) is not { } code) return false;
            var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var builder = new AlertDialog.Builder(this);
            builder.SetTitle(Tr("Подключить сервер?"));
            builder.SetMessage(options.IsSet ? Tr($"Сейчас Rynda работает с {options.ApiBase.Host}. Переключиться на {code.Address}?") : Tr($"Адрес сервера: {code.Address}"));
            builder.SetNegativeButton(Tr("Отмена"), (_, _) => answer.TrySetResult(false));
            builder.SetPositiveButton(Tr("Подключить"), (_, _) => answer.TrySetResult(true));
            if (await ShowAsync(builder, null, answer, cancellationToken) != true) return false;
            var server = await ServerAddress.FindAsync(link, client: "android", ct: cancellationToken);
            return await PairAsync(server, cancellationToken) && Enter(services.GetRequiredService<AppSession>(), options, server);
        }
        catch (Exception e) when (e is ArgumentException or ApiUnavailableException or ApiException or TokenStoreException)
        {
            ShowError(e.Message);
            return false;
        }
    }

    /* Сканер из служб Google: камера и её разрешение - его. Нет служб или модуль ещё не скачался - код можно ввести руками */
    async Task<string?> ScanAsync()
    {
        var found = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var options = new GmsBarcodeScannerOptions.Builder().SetBarcodeFormats(Barcode.FormatQrCode).Build();
            GmsBarcodeScanning.GetClient(this, options).StartScan().AddOnCompleteListener(new ScanListener(found));
            return await found.Task;
        }
        catch (Java.Lang.Exception) { }
        catch (InvalidOperationException) { }
        ShowError(Tr("Сканер недоступен. Откройте код обычной камерой телефона или введите его руками."));
        return null;
    }

    sealed class ScanListener(TaskCompletionSource<string?> found) : Java.Lang.Object, global::Android.Gms.Tasks.IOnCompleteListener
    {
        public void OnComplete(global::Android.Gms.Tasks.Task task)
        {
            if (task.IsCanceled) found.TrySetResult(null);
            else if (task.IsSuccessful) found.TrySetResult((task.Result as Barcode)?.RawValue);
            else found.TrySetException(new InvalidOperationException(Tr("Сканер не запустился")));
        }
    }

    async Task<(string Password, string Repeat)?> AskForNewPasswordAsync(FoundServer server, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<(string, string)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fields = Fields();
        using var about = new TextView(this) { Text = Tr($"{server.Host}, версия {server.Pairing!.Version}. Придумайте пароль от 12 знаков, он понадобится на других устройствах.") };
        using var password = PasswordField(Tr("Пароль"));
        using var repeat = PasswordField(Tr("Ещё раз"));
        foreach (var view in new View[] { about, password, repeat }) fields.AddView(view);
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(Tr("Сервер найден"));
        builder.SetView(fields);
        builder.SetNegativeButton(Tr("Отмена"), (_, _) => result.TrySetResult(null));
        builder.SetPositiveButton(Tr("Готово"), (_, _) => result.TrySetResult((password.Text ?? "", repeat.Text ?? "")));
        try { return await ShowAsync(builder, password, result, cancellationToken); }
        finally { (password.Text, repeat.Text) = ("", ""); }
    }

    async Task<string?> AskForAddressAsync(string typed, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fields = Fields();
        using var address = new EditText(this) { Hint = "rynda.example.org#4K7M-92XD", Text = typed };
        address.SetSingleLine(true);
        address.InputType = InputTypes.ClassText | InputTypes.TextVariationUri;
        using var note = new TextView(this) { Text = Tr("Код показывает мастер установки в конце, новый: sudo rynda-setup code. Если пароль уже есть, хватит адреса сервера.") };
        using var scan = new TextView(this) { Text = Tr("Сканировать код"), Clickable = true, TextSize = 16 };
        var gap = (int)(12 * (Resources?.DisplayMetrics?.Density ?? 1));
        scan.SetPadding(0, gap, 0, gap);
        scan.SetTypeface(null, global::Android.Graphics.TypefaceStyle.Bold);
        scan.Click += async (_, _) => { if (await ScanAsync() is { Length: > 0 } code) result.TrySetResult(code); };
        using var language = new TextView(this) { Text = IsEnglish ? "Русский" : "English", Clickable = true, TextSize = 16 };   /* ru */
        language.SetPadding(0, gap, 0, gap);
        language.Click += (_, _) => { languageRequested = true; result.TrySetResult(null); };
        foreach (var view in new View[] { note, scan, address, language }) fields.AddView(view);
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(Tr("Подключить свой сервер"));
        builder.SetView(fields);
        builder.SetNegativeButton(Tr("Позже"), (_, _) => result.TrySetResult(null));
        demoRequested = false;
        builder.SetNeutralButton(Tr("Демо"), (_, _) => { demoRequested = true; result.TrySetResult(null); });
        builder.SetPositiveButton(Tr("Продолжить"), (_, _) => result.TrySetResult(address.Text ?? ""));
        return await ShowAsync(builder, address, result, cancellationToken);
    }

    LinearLayout Fields()
    {
        var fields = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var margin = (int)(24 * (Resources?.DisplayMetrics?.Density ?? 1));
        fields.SetPadding(margin, 0, margin, 0);
        return fields;
    }

    static async Task<T?> ShowAsync<T>(AlertDialog.Builder builder, EditText? first, TaskCompletionSource<T?> result, CancellationToken cancellationToken)
    {
        using var dialog = builder.Create()!;
        dialog.CancelEvent += (_, _) => result.TrySetResult(default);
        dialog.Window?.AddFlags(WindowManagerFlags.Secure);
        if (first is not null) dialog.Window?.SetSoftInputMode(SoftInput.StateAlwaysVisible);
        first?.RequestFocus();
        dialog.Show();
        using var cancelled = cancellationToken.Register(() => result.TrySetCanceled(cancellationToken));
        try { return await result.Task; }
        finally { dialog.Dismiss(); }
    }

    static async Task RegisterAsync(Context context, ClientOptions options, ITokenStore tokens, MainViewModel view, CancellationToken cancellationToken)
    {
        try
        {
            var token = await AndroidAlerts.GetFirebaseTokenAsync().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (token is null) return;
            await AndroidAlerts.RegisterAsync(context, options, tokens, token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or InvalidOperationException or TokenStoreException or TimeoutException
            or Java.Lang.Exception)
        {
            view.Status = Tr("Фоновые уведомления не подключились. Откройте Rynda ещё раз.");
            AndroidAlerts.LogFailure(Tr("Регистрация уведомлений не завершилась"));
        }
    }

    async Task<bool> ChangeTemporaryPasswordAsync(ApiClient api, CancellationToken cancellationToken)
    {
        while (true)
        {
            var passwords = await AskForPasswordAsync(true, cancellationToken);
            if (passwords is null) return false;
            try
            {
                await api.ChangePasswordAsync(passwords.Value.Current, passwords.Value.New, cancellationToken);
                return true;
            }
            catch (Exception e) when (e is ApiException or ApiUnavailableException)
            {
                ShowError(e.Message);
            }
        }
    }

    void ShowError(string message) => Toast.MakeText(this, message, ToastLength.Long)?.Show();

    async Task<(string Current, string New)?> AskForPasswordAsync(bool change, CancellationToken cancellationToken,
        ClientOptions? server = null)
    {
        var result = new TaskCompletionSource<(string, string)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fields = Fields();
        using var current = PasswordField(change ? Tr("Текущий пароль") : Tr("Пароль"));
        using var next = change ? PasswordField(Tr("Новый пароль")) : null;
        fields.AddView(current);
        if (next is not null) fields.AddView(next);
        addressRequested = false;
        // Куда входим - видно до ввода пароля; нажатие - указать другой адрес
        using var where = server is null ? null : new TextView(this) { Text = Tr($"Сервер: {server.ApiBase.Host}. Нажмите, чтобы сменить"), Clickable = true };
        if (where is not null)
        {
            var gap = (int)(12 * (Resources?.DisplayMetrics?.Density ?? 1));
            where.SetPadding(0, gap, 0, gap);
            where.Click += (_, _) => { addressRequested = true; result.TrySetResult(null); };
            fields.AddView(where);
        }
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(change ? Tr("Смените временный пароль") : Tr("Вход в Rynda"));
        builder.SetView(fields);
        builder.SetNegativeButton(Tr("Позже"), (_, _) => result.TrySetResult(null));
        demoRequested = false;
        // Без пароля — посмотреть приложение на встроенном снимке данных
        if (!change) builder.SetNeutralButton(Tr("Демо"), (_, _) => { demoRequested = true; result.TrySetResult(null); });
        builder.SetPositiveButton(change ? Tr("Сменить") : Tr("Войти"), (_, _) =>
            result.TrySetResult((current.Text ?? "", next?.Text ?? "")));
        try { return await ShowAsync(builder, current, result, cancellationToken); }
        finally
        {
            current.Text = "";
            if (next is not null) next.Text = "";
        }
    }

    EditText PasswordField(string hint)
    {
        var password = new EditText(this) { Hint = hint };
        password.SetSingleLine(true);
        password.InputType = InputTypes.ClassText | InputTypes.TextVariationPassword;
        password.TransformationMethod = PasswordTransformationMethod.Instance;
        return password;
    }
}
