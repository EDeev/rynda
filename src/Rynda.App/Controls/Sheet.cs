using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Rynda.App.Controls;

/* Лист поверх страницы (.sheet макета): затемнение и карточка. На телефоне прижат к низу, на компьютере — по центру.
   Клик по затемнению вызывает CloseCommand. Видимостью управляет тот, кто его положил (IsVisible).
     <Panel> <c:ScreenPage>…</c:ScreenPage> <c:Sheet IsVisible="{Binding IsOpen}" CloseCommand="{Binding CloseCommand}">…</c:Sheet> </Panel>
   Шаблон и стили — в Theme/Alerts.axaml. */
public class Sheet : ContentControl
{
    public static readonly StyledProperty<ICommand?> CloseCommandProperty = AvaloniaProperty.Register<Sheet, ICommand?>(nameof(CloseCommand));

    Border? scrim;

    public ICommand? CloseCommand { get => GetValue(CloseCommandProperty); set => SetValue(CloseCommandProperty, value); }

    protected override Type StyleKeyOverride => typeof(Sheet);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (scrim is not null) scrim.PointerPressed -= OnScrim;
        scrim = e.NameScope.Find<Border>("PART_Scrim");
        if (scrim is not null) scrim.PointerPressed += OnScrim;
    }

    // ---------- клавиатура телефона ----------

    TopLevel? top;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        top = TopLevel.GetTopLevel(this);
        if (top?.InputPane is { } pane) pane.StateChanged += OnKeyboard;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (top?.InputPane is { } pane) pane.StateChanged -= OnKeyboard;
        top = null;
        Padding = default;
        base.OnDetachedFromVisualTree(e);
    }

    /* Экранная клавиатура ложится поверх приложения и закрыла бы лист: поднимаем карточку на её высоту (Padding снизу) и
       возвращаем на вид поле, в которое печатают */
    void OnKeyboard(object? sender, InputPaneStateEventArgs e)
    {
        var rect = e.NewState == InputPaneState.Open ? e.EndRect : default;
        var above = rect.Height > 0 ? top?.TranslatePoint(new Point(0, rect.Top), this)?.Y : null;
        Padding = above is { } y ? new Thickness(0, 0, 0, Math.Max(0, Bounds.Height - y)) : default;
        if (above is not null)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => (top?.FocusManager?.GetFocusedElement() as Control)?.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
    }

    void OnScrim(object? sender, PointerPressedEventArgs e)
    {
        if (CloseCommand?.CanExecute(null) == true) CloseCommand.Execute(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && CloseCommand?.CanExecute(null) == true)
        {
            CloseCommand.Execute(null);
            e.Handled = true;
        }
    }
}
