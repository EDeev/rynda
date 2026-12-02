using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;
using Rynda.App.Services;
using Rynda.App.ViewModels;

namespace Rynda.App.Controls;

/* Страница, которая сама анимирует свой уход (экран «Сервер» сворачивается в карточку) */
public interface IPageMotion
{
    Task PlayExitAsync(CancellationToken cancellationToken);
}

/* Смена страницы без наложения: старая быстро гаснет (120 мс), в промежутке виден только фон, затем новая появляется
   на чистом фоне со сдвигом и прозрачностью (180 мс). Вперёд — выезжает справа, назад — слева, между разделами —
   чуть снизу. Если новая страница в первый раз грузит данные дольше 300 мс, по центру крутится знак Rynda (Loader)
   до готовности. Kind выставляет оболочка перед сменой страницы. */
public sealed class ShiftFadeTransition : IPageTransition
{
    static readonly TimeSpan Out = TimeSpan.FromMilliseconds(120);
    static readonly TimeSpan In = TimeSpan.FromMilliseconds(180);
    static readonly TimeSpan LoaderDelay = TimeSpan.FromMilliseconds(300);
    static readonly TimeSpan LoaderLimit = TimeSpan.FromSeconds(10);

    public NavigationKind Kind { get; set; }

    /* Знак загрузки поверх страницы (кладёт оболочка); null — без него */
    public ArcMark? Loader { get; set; }

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (to is null && from is null) return;
        if (Motion.Reduced || cancellationToken.IsCancellationRequested)
        {
            if (from is not null) from.IsVisible = false;
            if (to is not null) to.IsVisible = true;
            return;
        }
        if (Kind is NavigationKind.Expand or NavigationKind.Collapse)
        {
            await StartExpand(from, to, cancellationToken);
            return;
        }
        var easing = new SplineEasing(0.2, 0.9, 0.25, 1);
        // Новая страница скрыта, пока уходит старая: двух страниц на экране сразу не бывает
        if (to is not null)
        {
            to.Opacity = 0;
            to.IsVisible = false;
        }
        try
        {
            if (from is not null && from.IsVisible && from.Opacity > 0)
            {
                var fade = new Animation
                {
                    Duration = Out, Easing = easing, FillMode = FillMode.Forward,
                    Children = { new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, from.Opacity) } },
                                 new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 0.0) } } },
                };
                await fade.RunAsync(from, cancellationToken);
            }
            if (from is not null)
            {
                from.IsVisible = false;
                from.Opacity = 1;
            }
            if (to is null) return;
            await WaitForData(to, cancellationToken);

            var shiftX = Kind switch { NavigationKind.Forward => 40.0, NavigationKind.Back => -40.0, _ => 0.0 };
            var shiftY = Kind == NavigationKind.Switch ? 12.0 : 0.0;
            to.RenderTransform = new TranslateTransform();
            to.IsVisible = true;
            var enter = new Animation
            {
                Duration = In, Easing = easing, FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0.0), new Setter(TranslateTransform.XProperty, shiftX), new Setter(TranslateTransform.YProperty, shiftY) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1.0), new Setter(TranslateTransform.XProperty, 0.0), new Setter(TranslateTransform.YProperty, 0.0) } },
                },
            };
            await enter.RunAsync(to, cancellationToken);
        }
        catch (OperationCanceledException) { }
        finally { SetLoader(false); }
        if (cancellationToken.IsCancellationRequested) return;
        to?.Opacity = 1;
        to?.RenderTransform = null;
        to?.IsVisible = true;
    }

    /* Страница ещё грузит данные впервые: ждём до 300 мс, затем показываем знак загрузки, пока не будет готова */
    async Task WaitForData(Visual to, CancellationToken cancellationToken)
    {
        if (!Loading(to)) return;
        var waited = TimeSpan.Zero;
        var step = TimeSpan.FromMilliseconds(30);
        while (Loading(to) && waited < LoaderLimit)
        {
            if (waited >= LoaderDelay) SetLoader(true);
            await Task.Delay(step, cancellationToken);
            waited += step;
        }
        SetLoader(false);
    }

    static bool Loading(Visual page) =>
        (page as Avalonia.Controls.Presenters.ContentPresenter)?.Content is ScreenViewModel { HasLoaded: false, IsLoading: true };

    void SetLoader(bool on)
    {
        if (Loader is not { } mark || mark.IsVisible == on) return;
        mark.IsPlaying = on;
        mark.IsVisible = on;
    }

    /* «Карточка разворачивается»: список под страницей гаснет, а подложку и содержимое ведёт сама страница.
       Назад — зеркально: страница сворачивается в карточку (PlayExitAsync), список проявляется */
    async Task StartExpand(Visual? from, Visual? to, CancellationToken cancellationToken)
    {
        var expand = Kind == NavigationKind.Expand;
        var easing = new SplineEasing(0.2, 0.9, 0.25, 1);
        var tasks = new List<Task>();
        if (to is not null) to.IsVisible = true;
        if (expand && from is not null)
        {
            var fade = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(420), Easing = easing, FillMode = FillMode.Forward,
                Children = { new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 1.0) } },
                             new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 0.0) } } },
            };
            tasks.Add(fade.RunAsync(from, cancellationToken));
        }
        if (!expand)
        {
            if (to is not null)
            {
                var show = new Animation
                {
                    Duration = TimeSpan.FromMilliseconds(300), Delay = TimeSpan.FromMilliseconds(150), Easing = easing, FillMode = FillMode.Both,
                    Children = { new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0.0) } },
                                 new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1.0) } } },
                };
                tasks.Add(show.RunAsync(to, cancellationToken));
            }
            var motion = from as IPageMotion ?? (from as Avalonia.Controls.Presenters.ContentPresenter)?.Child as IPageMotion;
            if (motion is not null) tasks.Add(motion.PlayExitAsync(cancellationToken));
            else tasks.Add(Task.Delay(380, cancellationToken));
        }
        else tasks.Add(Task.Delay(480, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default));
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
        if (cancellationToken.IsCancellationRequested) return;
        if (from is not null)
        {
            from.IsVisible = false;
            from.Opacity = 1;
        }
        if (to is not null)
        {
            to.IsVisible = true;
            to.Opacity = 1;
        }
    }
}
