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
using Build = Android.OS.Build;

namespace Rynda.App.Android;

public partial class MainActivity
{
    const string NotificationsPermission = "android.permission.POST_NOTIFICATIONS";
    CancellationTokenSource? foreground;

    bool demoRequested;   // в диалоге входа нажали «Демо»

    protected override void OnStart()
    {
        base.OnStart();
        OpenNotification(Intent);
        var session = App.Services.GetRequiredService<AppSession>();
        session.SetActive(true);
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
        App.Services.GetRequiredService<AppSession>().DemoExited -= OnSignInNeeded;
        App.Services.GetRequiredService<AppSession>().SnapshotClosed -= OnSignInNeeded;
        App.Services.GetRequiredService<AppSession>().SnapshotOpened -= OnSnapshotOpened;
        App.Services.GetRequiredService<AppSession>().SignInRequested -= OnSignInNeeded;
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
        if (services.GetRequiredService<AppSession>() is { IsDemo: true } or { IsSnapshot: true }) return;   // демо и снимок: без входа, уведомлений и связи с API
        var options = services.GetRequiredService<ClientOptions>();
        var settings = services.GetRequiredService<SettingsStore>();
        var view = services.GetRequiredService<MainViewModel>();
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
                    var password = await AskForPasswordAsync(false, cancellationToken);
                    if (password is null)
                    {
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

            await Task.WhenAll(view.Incidents.ConnectSessionAsync(tokens), RegisterAsync(options, tokens, view, cancellationToken),
                new AlertStream(options, tokens).ListenAsync(async message =>
                {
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
                        AlertStreamState.Connected => "Уведомления в реальном времени подключены.",
                        AlertStreamState.Reconnecting => "Связь прервана. Восстанавливаем подключение к уведомлениям.",
                        _ => "Вход больше не действует. Откройте Rynda и войдите заново."
                    };
                }), cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException or IOException or InvalidOperationException)
        {
            view.Status = e.Message;
        }
    }

    static async Task RegisterAsync(ClientOptions options, ITokenStore tokens, MainViewModel view, CancellationToken cancellationToken)
    {
        try
        {
            var token = await AndroidAlerts.GetFirebaseTokenAsync().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (token is null) return;
            await AndroidAlerts.RegisterAsync(options, tokens, token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or InvalidOperationException or TokenStoreException or TimeoutException
            or Java.Lang.Exception)
        {
            view.Status = "Фоновые уведомления не подключились. Откройте Rynda ещё раз.";
            AndroidAlerts.LogFailure("Регистрация уведомлений не завершилась");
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

    async Task<(string Current, string New)?> AskForPasswordAsync(bool change, CancellationToken cancellationToken)
    {
        var result = new TaskCompletionSource<(string, string)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fields = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var margin = (int)(24 * (Resources?.DisplayMetrics?.Density ?? 1));
        fields.SetPadding(margin, 0, margin, 0);
        using var current = PasswordField(change ? "Текущий пароль" : "Пароль");
        using var next = change ? PasswordField("Новый пароль") : null;
        fields.AddView(current);
        if (next is not null) fields.AddView(next);
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(change ? "Смените временный пароль" : "Вход в Rynda");
        builder.SetView(fields);
        builder.SetNegativeButton("Позже", (_, _) => result.TrySetResult(null));
        demoRequested = false;
        // Без пароля — посмотреть приложение на встроенном снимке данных
        if (!change) builder.SetNeutralButton("Демо", (_, _) => { demoRequested = true; result.TrySetResult(null); });
        builder.SetPositiveButton(change ? "Сменить" : "Войти", (_, _) =>
            result.TrySetResult((current.Text ?? "", next?.Text ?? "")));
        using var dialog = builder.Create()!;
        dialog.CancelEvent += (_, _) => result.TrySetResult(null);
        dialog.Window?.AddFlags(WindowManagerFlags.Secure);
        dialog.Window?.SetSoftInputMode(SoftInput.StateAlwaysVisible);
        current.RequestFocus();
        dialog.Show();
        using var cancelled = cancellationToken.Register(() => result.TrySetCanceled(cancellationToken));
        try { return await result.Task; }
        finally
        {
            current.Text = "";
            if (next is not null) next.Text = "";
            dialog.Dismiss();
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
