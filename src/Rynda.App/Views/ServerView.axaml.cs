using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Rynda.App.Controls;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ServerView : UserControl, IPageMotion
{
    static readonly TimeSpan Expand = TimeSpan.FromMilliseconds(450);
    static readonly Easing Ease = new SplineEasing(0.2, 0.9, 0.25, 1);

    readonly Border backdrop;
    readonly Control body;
    bool playing;

    public ServerView()
    {
        InitializeComponent();
        backdrop = this.FindControl<Border>("Backdrop")!;
        body = this.FindControl<Control>("Body")!;
    }

    ServerViewModel? Model => DataContext as ServerViewModel;

    void OnChipClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerChip chip } && Model is { } model)
            _ = model.SelectAsync(chip.Card.Id);
    }

    // ---------- «карточка разворачивается» ----------

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // Пока подложка не встала на место карточки, экран не показываем — иначе он мелькнул бы целиком
        if (Model is { Origin: not null } && !Motion.Reduced)
        {
            playing = true;
            backdrop.Opacity = 0;
            body.Opacity = 0;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (playing) Dispatcher.UIThread.Post(PlayEnter, DispatcherPriority.Loaded);
    }

    Brush? Solid(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) && v is ISolidColorBrush b ? new SolidColorBrush(b.Color) : null;

    /* Прямоугольник из координат окна — в координаты этого вида, в виде отступов подложки от краёв */
    Thickness Insets(Rect window)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || this.TranslatePoint(new Point(0, 0), top) is not { } me) return default;
        var r = new Rect(window.Position - me, window.Size);
        return new Thickness(r.Left, r.Top, Bounds.Width - r.Right, Bounds.Height - r.Bottom);
    }

    void SetTransitions(bool on) =>
        backdrop.Transitions = on
            ?
            [
                new ThicknessTransition { Property = MarginProperty, Duration = Expand, Easing = Ease },
                new CornerRadiusTransition { Property = Border.CornerRadiusProperty, Duration = Expand, Easing = Ease },
                new BrushTransition { Property = Border.BackgroundProperty, Duration = Expand, Easing = Ease },
            ]
            : null;

    void PlayEnter()
    {
        var model = Model;
        if (model?.Origin is not { } origin)
        {
            playing = false;
            backdrop.Opacity = body.Opacity = 1;
            return;
        }
        model.Origin = null;
        // Старт: подложка — карточка (место, форма, цвет)
        SetTransitions(false);
        backdrop.Margin = Insets(origin);
        backdrop.CornerRadius = new CornerRadius(model.OriginRadius);
        backdrop.Background = Solid("Surface2");
        backdrop.Opacity = 1;
        body.Opacity = 0;
        body.RenderTransform = TransformOperations.Parse("translateY(14px)");
        // Финиш: весь экран; содержимое проявляется чуть позже и с лёгким подъёмом
        SetTransitions(true);
        body.Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(320), Delay = TimeSpan.FromMilliseconds(170), Easing = Ease },
            new TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(420), Delay = TimeSpan.FromMilliseconds(170), Easing = Ease },
        ];
        backdrop.Margin = default;
        backdrop.CornerRadius = default;
        backdrop.Background = Solid("Bg");
        body.Opacity = 1;
        body.RenderTransform = TransformOperations.Identity;
        playing = false;
    }

    /* Назад — зеркально: содержимое гаснет, подложка сжимается в карточку (если её видно), список проявляется под ней */
    public async Task PlayExitAsync(CancellationToken cancellationToken)
    {
        if (Motion.Reduced) return;
        body.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = Ease }];
        body.Opacity = 0;
        // Новый список мог ещё не встать на место — даём ему разложиться, затем спрашиваем, где карточка
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        SetTransitions(true);
        if (Model?.CurrentOrigin() is { } place)
        {
            backdrop.Margin = Insets(place.Bounds);
            backdrop.CornerRadius = new CornerRadius(place.Radius);
            backdrop.Background = Solid("Surface2");
        }
        else
        {
            backdrop.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = Expand, Easing = Ease }];
            backdrop.Opacity = 0;
        }
        try { await Task.Delay(Expand, cancellationToken); }
        catch (OperationCanceledException) { }
    }
}
