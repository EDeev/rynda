using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Rynda.App.Controls;

/* Логотип Rynda («Дуга»), он же кнопка «Обновить»: на телефоне — в шапке слева от «Rynda», на компьютере — вверху рельса
   (класс rail). Знак анимируется при наведении и всё время, пока идёт обновление (IsBusy); по нажатию — хотя бы один
   полный проход. Остановка мягкая (см. ArcMark). Шаблон — в Theme/Controls.axaml. */
public class LogoButton : Button
{
    public static readonly StyledProperty<bool> IsBusyProperty =
        AvaloniaProperty.Register<LogoButton, bool>(nameof(IsBusy));

    public bool IsBusy { get => GetValue(IsBusyProperty); set => SetValue(IsBusyProperty, value); }

    ArcMark? mark;

    protected override Type StyleKeyOverride => typeof(LogoButton);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        mark = e.NameScope.Find<ArcMark>("PART_Mark");
        Sync();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsBusyProperty || change.Property == IsPointerOverProperty) Sync();
    }

    void Sync()
    {
        if (mark is not null) mark.IsPlaying = IsBusy || IsPointerOver;
    }

    protected override void OnClick()
    {
        mark?.Kick();
        base.OnClick();
    }

    /* Выполнить то же, что нажатие (клавиши R и F5) */
    public void Activate()
    {
        mark?.Kick();
        if (Command?.CanExecute(CommandParameter) == true) Command.Execute(CommandParameter);
    }

    /* Совместимость со старым вызовом «качнуть колокол» */
    public void Shake() => mark?.Kick();
}
