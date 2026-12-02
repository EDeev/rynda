using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rynda.App.Controls;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ServersView : UserControl
{
    const double PhoneCardStep = 306 + 12;   // ширина карточки и просвет в карусели

    const double NarrowWidth = 880;   // уже этой ширины вида сводка и плитки не помещаются рядом

    ServersViewModel? model;

    public ServersView()
    {
        InitializeComponent();
        // Узкое окно компьютера: сводка и плитки перестраиваются в столбик (стили класса narrow — в разметке)
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
        scroll = this.FindControl<ScrollViewer>("CardScroll")!;
        scroll.ScrollChanged += (_, _) =>
        {
            if (model is null || scroll.Offset.X <= 0 && model.CarouselIndex == 0) return;
            model.CarouselIndex = Math.Clamp((int)Math.Round(scroll.Offset.X / PhoneCardStep), 0, LastCard);
        };
        // Листание карусели — своё: встроенные точки привязки вместе с инерцией на быстром жесте пролетали
        // через две карточки и вставали между ними. Здесь один жест — одна карточка, короткий — возврат на место
        scroll.AddHandler(InputElement.ScrollGestureEvent, OnSwipe, RoutingStrategies.Bubble, handledEventsToo: true);
        scroll.AddHandler(InputElement.ScrollGestureEndedEvent, OnSwipeEnded, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    readonly ScrollViewer scroll;
    int swipeId = -1, swipeFrom;
    double swipeSpeed;                                   // последняя скорость пальца, пикс./с (+ — листаем вперёд)
    long swipeTick;
    int glideToken;

    int LastCard => Math.Max((model?.Cards.Count ?? 1) - 1, 0);
    bool IsCarousel => scroll.Extent.Width > scroll.Viewport.Width + 1;   // на компьютере карточки — сетка, листать некуда

    /* Жест принадлежит самой карусели, а не вложенной прокрутке (строка плашек на карточке) */
    bool Own(RoutedEventArgs e) => (e.Source as Control)?.FindAncestorOfType<ScrollViewer>(includeSelf: true) == scroll;

    void OnSwipe(object? sender, ScrollGestureEventArgs e)
    {
        if (!IsCarousel || !Own(e)) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (e.Id != swipeId)
        {
            swipeId = e.Id;
            swipeFrom = Math.Clamp((int)Math.Round(scroll.Offset.X / PhoneCardStep), 0, LastCard);
            swipeSpeed = 0;
            glideToken++;                                // палец поймал карусель на ходу — анимацию бросаем
        }
        else
        {
            var dt = (double)(now - swipeTick) / System.Diagnostics.Stopwatch.Frequency;
            if (dt > 0) swipeSpeed = 0.6 * swipeSpeed + 0.4 * (e.Delta.X / dt);
        }
        swipeTick = now;
    }

    void OnSwipeEnded(object? sender, ScrollGestureEndedEventArgs e)
    {
        if (!IsCarousel) return;
        if (e.Id != swipeId || !Own(e))
        {
            // Чужой жест (строка плашек): если карусель всё же сдвинулась — довести до ближайшей карточки
            var nearest = (int)Math.Round(scroll.Offset.X / PhoneCardStep);
            if (swipeId == -1 && Math.Abs(scroll.Offset.X - nearest * PhoneCardStep) > 1) GlideTo(Math.Clamp(nearest, 0, LastCard));
            return;
        }
        swipeId = -1;
        var moved = scroll.Offset.X - swipeFrom * PhoneCardStep;
        var target = swipeFrom;
        if (moved > PhoneCardStep * 0.2 || swipeSpeed > 400) target++;
        else if (moved < -PhoneCardStep * 0.2 || swipeSpeed < -400) target--;
        GlideTo(Math.Clamp(target, 0, LastCard));
    }

    /* Довести карусель до карточки: короткое замедление к месту, при «меньше движения» — сразу */
    void GlideTo(int index, bool instant = false)
    {
        var to = Math.Min(index * PhoneCardStep, Math.Max(scroll.Extent.Width - scroll.Viewport.Width, 0));
        var from = scroll.Offset.X;
        var token = ++glideToken;
        var top = TopLevel.GetTopLevel(this);
        if (instant || Motion.Reduced || Math.Abs(to - from) < 1 || top is null)
        {
            scroll.Offset = new Vector(to, scroll.Offset.Y);
            return;
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        const double duration = 0.28;
        void Frame(TimeSpan _)
        {
            if (token != glideToken) return;
            var p = Math.Min(clock.Elapsed.TotalSeconds / duration, 1);
            var eased = 1 - Math.Pow(1 - p, 3);
            scroll.Offset = new Vector(from + (to - from) * eased, scroll.Offset.Y);
            if (p < 1) top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Attach();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Detach();
    }

    /* Подписка на модель — пока вид показан; модель живёт дольше вида (между «Серверами» и «Сервером» вид создаётся заново) */
    void Attach()
    {
        Detach();
        model = DataContext as ServersViewModel;
        if (model is null) return;
        model.PropertyChanged += OnModel;
        model.Cards.CollectionChanged += OnCards;
        model.CardLocator = Locate;
        RebuildPips();
        // Вид пересоздаётся при возврате с экрана сервера: вернуть карусель к той карточке, что была открыта,
        // иначе карточка «сворачивается» туда, где её не видно
        if (model.CarouselIndex > 0)
        {
            var index = model.CarouselIndex;
            Dispatcher.UIThread.Post(() => { if (IsCarousel) GlideTo(index, instant: true); }, DispatcherPriority.Loaded);
        }
    }

    void Detach()
    {
        if (model is null) return;
        model.PropertyChanged -= OnModel;
        model.Cards.CollectionChanged -= OnCards;
        if (model.CardLocator is { } locator && locator.Target == this) model.CardLocator = null;
        model = null;
    }

    void OnModel(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServersViewModel.CarouselIndex)) UpdatePips();
    }

    void OnCards(object? sender, NotifyCollectionChangedEventArgs e) => RebuildPips();

    /* Точки-индикатор карусели: по одной на карточку, активная — «пилюля» */
    void RebuildPips()
    {
        var pips = this.FindControl<StackPanel>("Pips")!;
        pips.Children.Clear();
        for (var i = 0; i < (model?.Cards.Count ?? 0); i++) pips.Children.Add(new Border { Classes = { "pip" } });
        UpdatePips();
    }

    void UpdatePips()
    {
        var pips = this.FindControl<StackPanel>("Pips")!;
        for (var i = 0; i < pips.Children.Count; i++) pips.Children[i].Classes.Set("on", i == model?.CarouselIndex);
    }

    /* Нажали карточку: экран сервера «вырастет» из неё */
    void OnCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerCardModel card }) model?.OpenServer(card.Id);
    }

    /* Где карточка сервера сейчас — в координатах окна (для анимации «разворота» и возврата) */
    (Rect Bounds, double Radius)? Locate(string id)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return null;
        UpdateLayout();
        var button = this.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is ServerCardModel c && c.Id == id && b.Bounds.Width > 0);
        if (button is null || button.TranslatePoint(new Point(0, 0), top) is not { } origin) return null;
        return (new Rect(origin, button.Bounds.Size), (button.DataContext as ServerCardModel)?.Corner.TopLeft ?? 40);
    }
}
