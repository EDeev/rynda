using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Пункт навигации: раздел, подпись, значок (имя из Theme/Icons.axaml без «Icon.»), клавиша на компьютере */
public sealed partial class NavItem(Section section, string title, string icon, string hotkey) : ObservableObject
{
    public Section Section { get; } = section;
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public string Hotkey { get; } = hotkey;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /* Число на бейдже (алерты); 0 — бейджа нет */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    public partial int Badge { get; set; }

    public bool HasBadge => Badge > 0;
}
