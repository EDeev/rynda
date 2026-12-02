using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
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
