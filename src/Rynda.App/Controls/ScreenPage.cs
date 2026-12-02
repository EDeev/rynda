using Avalonia.Controls;

namespace Rynda.App.Controls;

/* Страница экрана: вертикальная прокрутка без полосы, поля как в макете (на компьютере шире). Обновление данных —
   нажатием на знак в шапке (R/F5 на компьютере), «потяни вниз» убрано: мешало листать.
   Любой экран раздела кладёт своё содержимое сюда:
     <c:ScreenPage> <StackPanel> <c:ScreenHeader Title="…" /> … </StackPanel> </c:ScreenPage> */
public class ScreenPage : ContentControl
{
    protected override Type StyleKeyOverride => typeof(ScreenPage);
}
