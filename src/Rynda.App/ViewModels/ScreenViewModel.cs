using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Services;
using Rynda.Client;

namespace Rynda.App.ViewModels;

/* Основа модели экрана раздела. Контракт для того, кто делает экран:
     • модель получает AppSession и IRyndaData через конструктор (DI), наследует эту основу;
     • данные читает в LoadAsync — оболочка вызывает его, когда экран показан и при каждом обновлении
       (логотип, R, F5, автообновление). Сама по таймеру опрашивать не нужно;
     • вид — Views/<Имя>View.axaml по имени модели (ViewLocator), без регистрации;
     • открыть другой экран поверх этого — Session.Navigator.Push(модель), «Назад» и Esc работают сами. */
public abstract partial class ScreenViewModel : ViewModelBase
{
    CancellationTokenSource? loading;

    protected ScreenViewModel(AppSession session, IRyndaData data)
    {
        Session = session;
        Data = data;
        session.SourceChanged += (_, _) => OnSourceChanged();
    }

    public AppSession Session { get; }

    /* Демо ↔ свои данные, вход отозван: прежняя загрузка отменяется, листы закрываются, экран забывает показанное */
    protected virtual void OnSourceChanged()
    {
        loading?.Cancel();
        while (CloseSheet()) { }
        ForgetShown();
        HasLoaded = false;
        IsStale = true;
    }

    /* Показанное — от прежнего источника: оболочка не показывает экран, пока он не загрузится из нового (или покажет причину) */
    [ObservableProperty]
    public partial bool IsStale { get; private set; }

    /* Забыть данные прежнего источника (экраны с карточками и списками переопределяют) */
    protected virtual void ForgetShown() { }

    /* «Назад» / Esc: сначала закрыть открытый на экране лист (карточку, форму, подтверждение). true — было что закрыть */
    public virtual bool CloseSheet() => false;
    protected IRyndaData Data { get; }

    public abstract string Title { get; }

    /* Данные идут по сети (для индикатора) */
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /* Данные экрана хотя бы раз прочитаны (после этого повторное чтение идёт «на месте», страницу не прячем) */
    public bool HasLoaded { get; private set; }

    /* Что пошло не так, словами для человека; null — всё хорошо. Нет связи — не ошибка: там есть кеш и баннер */
    [ObservableProperty]
    public partial string? Error { get; private set; }

    /* Прочитать данные экрана. Бросать ApiUnavailableException можно — основа покажет её текст в Error */
    protected virtual Task LoadAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task ReloadAsync()
    {
        loading?.Cancel();
        var attempt = loading = new CancellationTokenSource();
        IsLoading = true;
        try
        {
            await LoadAsync(attempt.Token);
            if (!attempt.IsCancellationRequested)
            {
                Error = null;
                IsStale = false;
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (SignInRequiredException) { }   // вход обработает AppSession: покажет экран входа
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            if (!attempt.IsCancellationRequested) Error = e.Message;
        }
        finally
        {
            if (loading == attempt)
            {
                HasLoaded = true;
                loading = null;
                IsLoading = false;
            }
        }
    }

    /* Экран стал видимым (смена раздела, возврат «Назад»): по умолчанию — перечитать данные */
    public virtual void OnShown() => _ = ReloadAsync();
}
