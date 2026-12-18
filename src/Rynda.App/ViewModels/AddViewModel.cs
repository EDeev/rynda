using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Что добавляем: плитка в листе «Что добавить?» */
public enum AddKind { Site, Server, Database, Port, Link }

public sealed record KindTile(AddKind Kind, string Icon, string Title, string Text);

/* Строка проверки: «Адрес найден», «Порт 22 закрыт» и что с этим делать */
public sealed record StepRow(StepState State, string Text, string? Hint)
{
    public string Icon => State switch { StepState.Ok => "Check", StepState.Warn => "Warning", _ => "Close" };
    public bool IsBad => State == StepState.Bad;
    public bool IsWarn => State == StepState.Warn;
    public bool HasHint => Hint is not null;
}

/* Лист «Добавить» - один на всё приложение: выбор вида, форма, проверка, сохранение. Он же правит и убирает добавленное */
public sealed partial class AddViewModel : ViewModelBase
{
    readonly AppSession session;
    readonly IRyndaData data;
    CancellationTokenSource? work;
    WatchEntry? watch;         // правим запись; null - добавляем
    CatalogItemEntry? link;
    string? serverCode;        // сервер из Prometheus, добавленный не через Rynda: у него меняется только название
    Guid newId;                // номер новой записи: повтор после обрыва связи не создаст вторую
    CheckResult? check;
    CancellationTokenSource? asking;   // вопрос «с какого адреса приходит Rynda»

    public AddViewModel(AppSession session, IRyndaData data)
    {
        this.session = session;
        this.data = data;
        session.SourceChanged += (_, _) => { Close(); Watches = null; (IsUnsupported, LoadProblem) = (false, null); CanAdd = false; Notice = null; };
    }

    public AppSession Session => session;

    // ---------- список добавленного ----------

    /* Что добавлено; null - сервер старше 2.0, старый снимок или ещё не прочитано */
    public WatchesResponse? Watches { get; private set; }

    /* Почему списка нет: сервер (или снимок) про него не знает либо он не загрузился - тогда текст ошибки */
    public bool IsUnsupported { get; private set; }
    public string? LoadProblem { get; private set; }

    /* Есть ли что нажимать: сервер умеет добавлять и сейчас на связи */
    [ObservableProperty]
    public partial bool CanAdd { get; private set; }

    /* Prometheus не спрашивает у Rynda цели или не прочитался rynda.yml - сказать на экране */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; private set; }
    public bool HasNotice => Notice is not null;

    /* Короткое сообщение внизу экрана */
    public event Action<string>? Said;

    /* Сервер убрали: его карточке пора закрыться */
    public event Action<string>? ServerRemoved;

    /* Читают экраны «Серверы» и «Сайты» вместе со своими данными. Не вышло - экран работает без этого списка */
    public async Task LoadAsync(CancellationToken ct)
    {
        var generation = session.SourceGeneration;
        Reply<WatchesResponse>? reply = null;
        var (unsupported, problem) = (false, (string?)null);
        try { reply = await data.WatchesAsync(ct); }
        catch (ApiException e) when (e.Status == 404) { unsupported = true; }   // сервер 1.x такого адреса не знает
        catch (ApiException e) when (e is not (SignInRequiredException or PasswordChangeRequiredException)) { problem = e.Message; }
        catch (ApiUnavailableException e) { problem = e.Message; }
        if (generation != session.SourceGeneration) return;
        Watches = reply?.Value;
        (IsUnsupported, LoadProblem) = (unsupported, problem);
        CanAdd = reply is { IsLive: true } && data.Editor is not null;
        Notice = reply is not { IsLive: true } ? null
            : reply.Value.FileProblem ?? (reply.Value.Connected == false && reply.Value.Items.Count > 0
                ? Tr("Prometheus пока не спрашивает у Rynda, за чем следить, поэтому графиков и уведомлений у добавленного не будет. На сервере Rynda выполните sudo rynda-setup prometheus и вставьте напечатанное в prometheus.yml.")
                : null);
    }

    // ---------- лист ----------

    public IReadOnlyList<KindTile> Kinds { get; } =
    [
        new(AddKind.Site, "Globe", Tr("Сайт"), Tr("Открывается ли, скорость, сертификат")),
        new(AddKind.Server, "Servers", Tr("Сервер"), Tr("Процессор, память, диск")),
        new(AddKind.Database, "Disk", Tr("База данных"), "PostgreSQL, MySQL, Redis"),
        new(AddKind.Port, "Plug", Tr("Порт или адрес"), Tr("SSH, почта, игровой сервер")),
        new(AddKind.Link, "Link", Tr("Ссылка"), Tr("Кнопка в каталоге, без проверки")),
    ];

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPicking), nameof(IsForm), nameof(IsSite), nameof(IsServer), nameof(IsPort), nameof(IsLink), nameof(IsDatabase), nameof(HasMore), nameof(Title), nameof(CanGoBack),
        nameof(AddressLabel), nameof(AddressHint), nameof(AddressNote), nameof(ShowName), nameof(IsChecked), nameof(SaveText), nameof(CanForce))]
    public partial AddKind? Kind { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(CanGoBack), nameof(ShowName), nameof(SaveText), nameof(ShowCommand))]
    public partial bool IsEditing { get; private set; }

    public bool IsPicking => Kind is null;
    public bool IsForm => Kind is not null;
    public bool IsSite => Kind == AddKind.Site;
    public bool IsServer => Kind == AddKind.Server;
    public bool IsPort => Kind == AddKind.Port;
    public bool IsLink => Kind == AddKind.Link;
    public bool IsDatabase => Kind == AddKind.Database;
    public bool HasMore => IsSite || IsDatabase;
    public bool CanGoBack => IsForm && !IsEditing;
    public bool ShowCommand => IsServer && !IsEditing;
    public bool ShowAddress => serverCode is null;

    public string Title => (Kind, IsEditing) switch
    {
        (null, _) => Tr("Что добавить?"),
        (AddKind.Site, false) => Tr("Новый сайт"), (AddKind.Server, false) => Tr("Новый сервер"), (AddKind.Port, false) => Tr("Порт или адрес"), (AddKind.Link, false) => Tr("Новая ссылка"), (AddKind.Database, false) => Tr("Новая база данных"),
        (AddKind.Site, _) => Tr("Сайт"), (AddKind.Server, _) => Tr("Сервер"), (AddKind.Port, _) => Tr("Порт или адрес"), (AddKind.Database, _) => Tr("База данных"), _ => Tr("Ссылка"),
    };

    public string AddressLabel => Kind switch { AddKind.Site => Tr("Адрес сайта"), AddKind.Server => Tr("Адрес сервера"), AddKind.Port => Tr("Адрес и порт"), AddKind.Database => Tr("Где база"), _ => Tr("Адрес") };
    public string AddressHint => Kind switch { AddKind.Site => "example.org", AddKind.Server => "192.168.1.10", AddKind.Port => "192.168.1.5:22", AddKind.Database => $"192.168.1.5:{DbKind.Port}", _ => "hosting.example.com" };
    public string? AddressNote => Kind switch
    {
        AddKind.Site => Tr("Можно без https"),
        AddKind.Database => Tr($"Порт можно не писать, обычно это {DbKind.Port}"),
        AddKind.Link => Tr("Ссылка просто открывается из каталога. Rynda её не проверяет и уведомлений не присылает."),
        _ => null,
    };

    public const string InstallCommand = "sudo apt install prometheus-node-exporter";
    public string Command => InstallCommand;

    // ---------- поля ----------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(SaveCommand))]
    public partial string Address { get; set; } = "";

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Group { get; set; } = "";

    /* Группы каталога, которые уже есть */
    [ObservableProperty]
    public partial IReadOnlyList<string> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial string Status { get; set; } = "";

    [ObservableProperty]
    public partial string Word { get; set; } = "";

    static readonly int[] Seconds = [30, 60, 180];
    public IReadOnlyList<string> Every { get; } = [Tr("30 с"), Tr("1 мин"), Tr("3 мин")];

    [ObservableProperty]
    public partial int EveryIndex { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsMoreOpen { get; set; }

    // ---------- база данных ----------

    public IReadOnlyList<string> DbTypes { get; } = DatabaseKind.All.Select(k => k.Title).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressHint), nameof(AddressNote), nameof(UserCommand), nameof(UserWhere), nameof(UserNote), nameof(HasDbName))]
    public partial int DbTypeIndex { get; set; }

    DatabaseKind DbKind => DatabaseKind.All[Math.Clamp(DbTypeIndex, 0, DatabaseKind.All.Count - 1)];
    public bool HasDbName => DbKind.Type != DatabaseType.Redis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserCommand))]
    public partial string User { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string DbName { get; set; } = "";

    public IReadOnlyList<string> TlsModes { get; } = [Tr("Если можно"), Tr("Обязательно"), Tr("С проверкой")];

    [ObservableProperty]
    public partial int TlsIndex { get; set; }

    [ObservableProperty]
    public partial string Warn { get; set; } = "80";

    /* С какого адреса к базе придёт Rynda: MySQL различает пользователей и по нему */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserCommand))]
    public partial string? Source { get; private set; }

    public bool ShowUserCommand => IsDatabase && !IsEditing;
    public string UserWhere => DbKind.Where;
    public string UserNote => DbKind.Note + Tr(" Пароль уже придуман и подставлен ниже.");
    public string UserCommand => DbKind.Command(User.Trim().Length > 0 ? User.Trim() : DatabaseKind.DefaultUser, Password, Source);
    public string PasswordHint => IsEditing ? Tr("Прежний, не меняется") : "";

    partial void OnDbTypeIndexChanged(int value) => DropCheck();
    partial void OnUserChanged(string value) => DropCheck();
    partial void OnPasswordChanged(string value) => DropCheck();
    partial void OnDbNameChanged(string value) => DropCheck();
    partial void OnTlsIndexChanged(int value) => DropCheck();

    DatabaseOptions? Database()
    {
        if (!IsDatabase) return null;
        var warn = Warn.Trim().TrimEnd('%').Trim();
        return DatabaseKind.Check(new DatabaseOptions(DbKind.Type, User, DbName, (DatabaseTls)Math.Clamp(TlsIndex, 0, 2),
            warn.Length == 0 ? 0 : int.TryParse(warn, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new ArgumentException(Tr("Доля занятых соединений - число от 1 до 100, пусто - не предупреждать."))));
    }

    /* Адрес дописали - узнать, откуда к нему придёт Rynda. Не вышло - команда подойдёт для любого адреса */
    async Task AskSourceAsync(string address)
    {
        asking?.Cancel();
        var current = asking = new CancellationTokenSource();
        if (!IsDatabase || IsEditing || data.Editor is not { } editor) return;
        try
        {
            var target = WatchTargets.Database(DbKind.Type, address);
            await Task.Delay(500, current.Token);
            var source = await editor.SourceAsync(target, current.Token);
            if (!current.IsCancellationRequested) Source = source;
        }
        catch (Exception e) when (e is ArgumentException or OperationCanceledException or ApiException or ApiUnavailableException or TokenStoreException) { }
    }

    partial void OnAddressChanged(string value)
    {
        DropCheck();
        _ = AskSourceAsync(value);
    }

    partial void OnStatusChanged(string value) => DropCheck();
    partial void OnWordChanged(string value) => DropCheck();

    /* Поменяли то, что проверялось, - прежний итог больше ни о чём не говорит */
    void DropCheck()
    {
        if (check is null && Steps.Count == 0) return;
        check = null;
        Steps = [];
        Refresh();
    }

    // ---------- проверка и сохранение ----------

    [ObservableProperty]
    public partial IReadOnlyList<StepRow> Steps { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(SaveCommand), nameof(RemoveCommand))]
    [NotifyPropertyChangedFor(nameof(SaveText), nameof(CheckText))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }
    public bool HasError => Error is not null;

    /* «Убрать» спрашивает ещё раз на той же кнопке */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveText))]
    public partial bool IsRemoveAsked { get; private set; }
    public string RemoveText => IsRemoveAsked ? Tr("Точно убрать?") : serverCode is null ? Tr("Убрать из Rynda") : Tr("Скрыть из списка");

    public bool IsChecked => check is { Ok: true };
    /* Проверка не прошла: добавить всё равно можно - сайт или сервер ещё настраивают */
    public bool CanForce => check is { Ok: false } && !IsEditing;
    /* Название сайта спрашиваем после проверки: оно берётся со страницы */
    public bool ShowName => Kind != AddKind.Site || IsEditing || check is not null;
    public string CheckText => IsBusy ? Tr("Проверяю") : check is null ? Tr("Проверить") : Tr("Проверить ещё раз");
    public string SaveText => IsEditing ? Tr("Сохранить") : CanForce ? Tr("Всё равно добавить") : Tr("Добавить");
    public bool ShowSave => IsForm && (IsLink || IsEditing || check is not null);
    /* Главная кнопка - сохранить; после неудачной проверки - проверить ещё раз */
    public bool IsSaveMain => ShowSave && !CanForce;
    public bool ShowCheck => IsForm && !IsLink && serverCode is null;

    void Refresh()
    {
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(CanForce));
        OnPropertyChanged(nameof(ShowName));
        OnPropertyChanged(nameof(CheckText));
        OnPropertyChanged(nameof(SaveText));
        OnPropertyChanged(nameof(ShowSave));
        OnPropertyChanged(nameof(ShowCheck));
        OnPropertyChanged(nameof(ShowAddress));
        OnPropertyChanged(nameof(ShowCommand));
        OnPropertyChanged(nameof(IsSaveMain));
        OnPropertyChanged(nameof(ShowUserCommand));
        OnPropertyChanged(nameof(PasswordHint));
        OnPropertyChanged(nameof(RemoveText));
        CheckCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }

    /* Открыть лист: без вида - выбор плиткой */
    [RelayCommand]
    public void Open(AddKind? kind)
    {
        if (!CanAdd) return;
        Reset();
        IsEditing = false;
        Kind = kind;
        if (kind == AddKind.Database) (User, Password) = (DatabaseKind.DefaultUser, DatabaseKind.NewPassword());
        IsOpen = true;
        Refresh();
    }

    [RelayCommand]
    void Pick(KindTile tile) => Open(tile.Kind);

    [RelayCommand]
    void Back() => Open(null);

    public void SetGroups(IEnumerable<string> titles) => Groups = titles.ToList();

    public void Edit(WatchEntry entry)
    {
        if (!CanAdd || entry.Managed)
        {
            if (entry.Managed) Said?.Invoke(entry.Found ? Tr("Эту базу Rynda нашла в Prometheus, она меняется там") : Tr("Запись из файла rynda.yml, она меняется на сервере"));
            return;
        }
        Reset();
        watch = entry;
        IsEditing = true;
        Kind = entry.Kind switch { WatchKind.Site => AddKind.Site, WatchKind.Port => AddKind.Port, WatchKind.Database => AddKind.Database, _ => AddKind.Server };
        if (entry.Database is { } db)
        {
            (DbTypeIndex, User, DbName) = (DatabaseKind.All.ToList().FindIndex(k => k.Type == db.Type), db.User ?? "", db.Name ?? "");
            (TlsIndex, Warn) = ((int)db.Tls, db.WarnPercent == 0 ? "" : db.WarnPercent.ToString(CultureInfo.InvariantCulture));
        }
        (Address, Name) = (entry.Kind == WatchKind.Server && entry.Target.EndsWith(":9100", StringComparison.Ordinal) ? entry.Target[..^5] : entry.Target, entry.Title);
        (Status, Word) = (entry.Options.Status?.ToString(CultureInfo.InvariantCulture) ?? "", entry.Options.Word ?? "");
        EveryIndex = Nearest(entry.Options.EverySeconds ?? WatchOptions.DefaultEvery);
        IsMoreOpen = entry.Options != new WatchOptions() || entry.Database is { } own && own with { User = null } != new DatabaseOptions(own.Type);
        IsOpen = true;
        Refresh();
    }

    public void Edit(CatalogItemEntry entry, string? group)
    {
        if (!CanAdd || entry.Managed) { if (entry.Managed) Said?.Invoke(Tr("Запись из файла rynda.yml, она меняется на сервере")); return; }
        Reset();
        link = entry;
        IsEditing = true;
        Kind = AddKind.Link;
        (Address, Name, Group) = (entry.Url, entry.Title, group ?? "");
        IsOpen = true;
        Refresh();
    }

    /* Сервер по коду: добавленный через Rynda правится целиком, остальным можно дать название или скрыть */
    public void EditServer(string code, string title)
    {
        if (!CanAdd) return;
        if (Watches?.Items.FirstOrDefault(w => w.Kind == WatchKind.Server && w.Server == code) is { } entry)
        {
            Edit(entry);
            return;
        }
        Reset();
        serverCode = code;
        IsEditing = true;
        Kind = AddKind.Server;
        (Address, Name) = (code, title);
        IsOpen = true;
        Refresh();
    }

    static int Nearest(int seconds) => Seconds.Select((s, i) => (Away: Math.Abs(s - seconds), i)).Min().i;

    void Reset()
    {
        work?.Cancel();
        work = null;
        (watch, link, check, serverCode) = (null, null, null, null);
        newId = Guid.NewGuid();
        asking?.Cancel();
        (DbTypeIndex, User, Password, DbName, TlsIndex, Warn, Source) = (0, "", "", "", 0, "80", null);
        (Address, Name, Group, Status, Word) = ("", "", "", "", "");
        (EveryIndex, IsMoreOpen, IsBusy, IsRemoveAsked, Error, Steps) = (1, false, false, false, null, []);
    }

    /* true - было что закрывать (Esc и системная «Назад») */
    public bool CloseOrBack()
    {
        if (!IsOpen) return false;
        if (CanGoBack) Back();
        else Close();
        return true;
    }

    [RelayCommand]
    void Close()
    {
        if (!IsOpen) return;
        Reset();
        IsOpen = false;
    }

    [RelayCommand]
    void Preset(string text)
    {
        /* «SSH:22»: порт - к тому, что уже набрано, название - если его ещё нет */
        var (name, port) = (text.Split(':')[0], text.Split(':')[1]);
        var host = Address.Split(':') is [var h, ..] && Address.Count(c => c == ':') <= 1 ? h.Trim() : Address;
        Address = $"{host}:{port}";
        if (Name.Length == 0 || Presets.Any(p => p.Split(':')[0] == Name)) Name = name;
    }

    public IReadOnlyList<string> Presets { get; } = ["SSH:22", Tr("Почта:993"), "Minecraft:25565"];

    bool CanRun() => !IsBusy && !string.IsNullOrWhiteSpace(Address);

    WatchKind WatchKindOf => Kind switch { AddKind.Site => WatchKind.Site, AddKind.Port => WatchKind.Port, AddKind.Database => WatchKind.Database, _ => WatchKind.Server };

    string Target(string address) => IsDatabase ? WatchTargets.Database(DbKind.Type, address) : WatchTargets.Normalize(WatchKindOf, address);

    WatchOptions Options()
    {
        int? status = null;
        if (IsSite && Status.Trim() is { Length: > 0 } s)
            status = int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new ArgumentException(Tr("Код ответа - число, например 200."));
        /* Частоту не меняли - оставить свою, даже если в списке такой нет (задана командой) */
        var every = IsServer ? watch?.Options.EverySeconds : watch?.Options.EverySeconds is { } own && Nearest(own) == EveryIndex ? own : (int?)Seconds[Math.Clamp(EveryIndex, 0, Seconds.Length - 1)];
        return WatchTargets.Options(WatchKindOf, new WatchOptions(status, IsSite ? Word : null, every));
    }

    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = false)]
    Task CheckAsync() => RunAsync(async (editor, ct) =>
    {
        var options = Options();
        var database = Database();
        _ = Target(Address);   // явная опечатка - ответить сразу, не спрашивая сервер
        Steps = [];
        var asked = (Address, Status, Word, DbTypeIndex, User, Password, DbName, TlsIndex);
        var r = await editor.CheckAsync(new CheckRequest(WatchKindOf, Address, options, database, IsDatabase ? Password : null, watch?.Id), ct);
        if (ct.IsCancellationRequested || asked != (Address, Status, Word, DbTypeIndex, User, Password, DbName, TlsIndex)) return;   // пока проверяли, в форме уже другое
        check = r;
        Steps = r.Steps.Select(s => new StepRow(s.State, s.Text, s.Hint)).ToList();
        if (Name.Trim().Length == 0 && r.Title is { } title) Name = title;
        Refresh();
    });

    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = false)]
    Task SaveAsync() => RunAsync(async (editor, ct) =>
    {
        if (serverCode is { } code) await editor.RenameServerAsync(code, WatchTargets.Title(Name, code), ct);
        else if (IsLink)
        {
            var url = LinkEditor.Url(Address);
            await editor.SaveLinkAsync(link?.Id ?? newId, link, url, LinkEditor.Title(Name, url), Group, ct);
        }
        else
        {
            var options = Options();
            var database = Database();
            var target = check?.Target ?? Target(Address);
            var password = IsDatabase && Password.Length > 0 ? Password : null;
            string Fallback() => IsDatabase ? $"{DbKind.Short} {WatchTargets.Split(target).Host}" : WatchTargets.DefaultTitle(WatchKindOf, target);
            if (watch is { } entry) await editor.EditAsync(entry, new EditWatch(entry.Version, WatchTargets.Title(Name, entry.Title), target, options, database, password), ct);
            else await editor.AddAsync(new NewWatch(newId, WatchKindOf, target, WatchTargets.Title(Name, Fallback()), options, check?.Server, database, password), ct);
        }
        if (ct.IsCancellationRequested) return;
        Done(IsEditing ? Tr("Сохранено") : IsLink ? Tr("Ссылка добавлена") : Tr("Добавлено. Графики появятся через минуту"));
    });

    [RelayCommand(CanExecute = nameof(CanRemove), AllowConcurrentExecutions = false)]
    Task RemoveAsync()
    {
        if (!IsRemoveAsked)
        {
            IsRemoveAsked = true;
            return Task.CompletedTask;
        }
        return RunAsync(async (editor, ct) =>
        {
            if (serverCode is { } code) await editor.HideServerAsync(code, ct);
            else if (watch is { } entry) await editor.RemoveAsync(entry, ct);
            else if (link is { } item) await editor.RemoveLinkAsync(item, ct);
            if (ct.IsCancellationRequested) return;
            var server = serverCode ?? watch?.Server;
            Done(Tr("Убрано"));
            if (server is not null) ServerRemoved?.Invoke(server);
        });
    }

    bool CanRemove() => !IsBusy;

    void Done(string text)
    {
        Close();
        Said?.Invoke(text);
        _ = session.RefreshCommand.ExecuteAsync(null);
    }

    async Task RunAsync(Func<IEditor, CancellationToken, Task> action)
    {
        if (data.Editor is not { } editor) return;
        var current = work = new CancellationTokenSource();
        IsBusy = true;
        Error = null;
        try { await action(editor, current.Token); }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (SignInRequiredException) { Close(); _ = session.RefreshCommand.ExecuteAsync(null); }   // вход отозван - это покажет сам сеанс
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException or ArgumentException)
        {
            if (!current.IsCancellationRequested) Error = e.Message;
        }
        finally
        {
            if (work == current)
            {
                IsBusy = false;
                Refresh();
            }
        }
    }
}

/* «SSH:22» на кнопке - просто «SSH» */
public sealed class PresetName : Avalonia.Data.Converters.IValueConverter
{
    public static readonly PresetName Instance = new();
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => (value as string)?.Split(':')[0];
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
