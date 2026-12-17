using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

public partial class IncidentsViewModel(ClientOptions options, SettingsStore settings, HttpClient http) : ViewModelBase
{
    IncidentsSource? source;
    SessionTokenStore? sessionTokens;
    string? session;
    bool suspended;
    IncidentFilter? filter;
    DateTimeOffset? listCachedAt;
    (long Id, bool ByEvent)? destination;
    CancellationTokenSource? read;

    [ObservableProperty]
    public partial bool IsAuthorized { get; private set; }

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackLabel))]
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial bool IsShowingDetail { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListLines))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IncidentsResponse? List { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyPropertyChangedFor(nameof(Card))]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    [NotifyPropertyChangedFor(nameof(TimelineLines))]
    public partial IncidentDetailResponse? Detail { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string? Message { get; private set; } = Tr("Войдите, чтобы загрузить инциденты.");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CacheLabel))]
    [NotifyPropertyChangedFor(nameof(HasCacheLabel))]
    public partial DateTimeOffset? CachedAt { get; private set; }

    public Task ConnectSessionAsync(ITokenStore tokens)
    {
        suspended = false;
        string? token;
        try { token = tokens.Get(); }
        catch (TokenStoreException e)
        {
            EndSession();
            Message = e.Message;
            return Task.CompletedTask;
        }
        if (token is null)
        {
            EndSession();
            DropCaches(keep: null); // вышли из аккаунта — сохранённые инциденты удаляются
            return Task.CompletedTask;
        }
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        if (session == fingerprint)
            return !IsOpen ? Task.CompletedTask : destination is null ? (List is null ? OpenListAsync() : Task.CompletedTask)
                : (Detail is null ? OpenDetailAsync() : Task.CompletedTask);

        EndSession();
        session = fingerprint;
        // Кеши разных входов отделены, даже если адрес API совпадает.
        var path = ResponseCache.PathFor(Path.GetDirectoryName(settings.FilePath)!, options.ApiBase,
            $"incidents-{fingerprint[..24]}");
        DropCaches(keep: path); // кеши прежних входов больше не нужны
        sessionTokens = new SessionTokenStore(tokens, token);
        source = new IncidentsSource(new ApiClient(http, sessionTokens), new ResponseCache(path));
        IsAuthorized = true;
        return IsOpen ? RefreshAsync() : Task.CompletedTask;
    }

    /* Кеш инцидентов свой у каждого входа (incidents-<отпечаток>-<код API>.db). Лишние файлы удаляем, чтобы
       подробности сбоев не оставались на устройстве после выхода или смены токена. */
    void DropCaches(string? keep)
    {
        var directory = Path.GetDirectoryName(settings.FilePath)!;
        var suffix = $"-{ApiFiles.Suffix(options.ApiBase)}.db";
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "incidents-*" + suffix))
                if (keep is null || !string.Equals(file, keep, StringComparison.Ordinal))
                    try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (DirectoryNotFoundException) { }
    }

    public void Suspend()
    {
        suspended = true;
        CancelRead();
    }

    public void EndSession()
    {
        CancelRead();
        source = null;
        sessionTokens = null;
        session = null;
        IsAuthorized = false;
        List = null;
        Detail = null;
        listCachedAt = null;
        CachedAt = null;
        Message = destination is { ByEvent: true }
            ? Tr("Войдите, чтобы открыть уведомление.")
            : Tr("Войдите, чтобы загрузить инциденты.");
    }

    public Task OpenFromNotificationAsync(long eventId) => SelectDetailAsync(eventId, byEvent: true);

    public Task SelectIncidentAsync(long incidentId) => SelectDetailAsync(incidentId, byEvent: false);

    public Task OpenHistoryAsync()
    {
        IsOpen = true;
        return RefreshAsync();
    }

    public Task BackAsync()
    {
        if (IsShowingDetail) return ReturnToListAsync();
        CancelRead();
        IsOpen = false;
        return Task.CompletedTask;
    }

    public Task ReturnToListAsync()
    {
        CancelRead();
        destination = null;
        IsShowingDetail = false;
        Detail = null;
        CachedAt = listCachedAt;
        return OpenListAsync();
    }

    public Task FilterAsync(IncidentFilter selection)
    {
        filter = selection;
        listCachedAt = null;
        List = null;
        return ReturnToListAsync();
    }

    public Task RefreshAsync() => destination is null ? OpenListAsync() : OpenDetailAsync();

    public bool ValidateSession()
    {
        if (sessionTokens is null) return false;
        try { return sessionTokens.Get() is not null; }
        catch (Exception e) when (e is SignInRequiredException or TokenStoreException)
        {
            EndSession();
            Message = e.Message;
            return false;
        }
    }

    Task SelectDetailAsync(long id, bool byEvent)
    {
        if (id <= 0) return Task.CompletedTask;
        IsOpen = true;
        destination = (id, byEvent);
        IsShowingDetail = true;
        Detail = null;
        CachedAt = null;
        return OpenDetailAsync();
    }

    Task OpenDetailAsync()
    {
        if (suspended) return Task.CompletedTask;
        if (!ValidateSession() || source is not { } reader || destination is not { } request)
        {
            Message ??= Tr("Войдите, чтобы открыть инцидент.");
            return Task.CompletedTask;
        }
        return ReadAsync(ct => request.ByEvent ? reader.ForEventAsync(request.Id, ct) : reader.DetailAsync(request.Id, ct),
            data => Detail = data.Value);
    }

    Task OpenListAsync()
    {
        if (suspended) return Task.CompletedTask;
        if (!ValidateSession() || source is not { } reader)
        {
            Message ??= Tr("Войдите, чтобы загрузить инциденты.");
            return Task.CompletedTask;
        }
        var selection = filter;
        return ReadAsync(ct => reader.ListAsync(selection, ct), data =>
        {
            listCachedAt = data.Origin == DataOrigin.Cache ? data.At : null;
            List = data.Value;
        });
    }

    async Task ReadAsync<T>(Func<CancellationToken, Task<(Fetched<T> Data, string? OfflineReason)>> load, Action<Fetched<T>> show)
    {
        CancelRead();
        using var attempt = new CancellationTokenSource();
        read = attempt;
        IsLoading = true;
        Message = null;

        try
        {
            var (data, offlineReason) = await load(attempt.Token);
            if (read != attempt || !ValidateSession()) return;
            show(data);
            CachedAt = data.Origin == DataOrigin.Cache ? data.At : null;
            Message = offlineReason ?? source?.CacheProblem;
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            if (read != attempt) return;
            if (e is SignInRequiredException or PasswordChangeRequiredException) EndSession();
            Message = e.Message;
        }
        finally
        {
            if (read == attempt)
            {
                read = null;
                IsLoading = false;
            }
        }
    }

    void CancelRead()
    {
        var previous = read;
        read = null;
        previous?.Cancel();
        IsLoading = false;
    }

    sealed class SessionTokenStore(ITokenStore store, string token) : ITokenStore
    {
        public string? Get() => string.Equals(store.Get(), token, StringComparison.Ordinal) ? token
            : throw new SignInRequiredException("token_invalid", Tr("Вход больше не действует. Войдите заново."));

        public void Set(string value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
    }
}
