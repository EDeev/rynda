namespace Rynda.App.Services;

/* Разделы приложения; номера клавиш на компьютере — по порядку (1…7) */
public enum Section { Servers, Services, Sites, Bases, Alerts, History, Settings }

/* Как сменилась страница: от этого зависит анимация (вперёд и назад — сдвиг с прозрачностью, между разделами — плавная смена) */
public enum NavigationKind { Switch, Forward, Back, Expand, Collapse }

/* Страница, которая «вырастает» из карточки и возвращается в неё (экран «Сервер»): оболочка не двигает её сдвигом,
   анимацию ведёт сама страница (см. ShiftFadeTransition и IPageMotion) */
public interface IExpandingPage;

/* Навигация: у каждого раздела свой стек страниц (модель экрана на вершине — то, что показано). Серверы → Сервер:
   экран раздела вызывает Push(модель), кнопка «Назад» и Esc — Pop. Смена раздела стек не сбрасывает; повторный
   выбор текущего раздела возвращает его к корню. Страница — любая модель; вид подбирает ViewLocator по имени. */
public sealed class Navigator
{
    readonly Dictionary<Section, List<object>> stacks = [];

    public Section Current { get; private set; } = Section.Servers;

    /* Последний раздел, кроме «Настроек»: снимок сохраняют из настроек, а он про то, что человек смотрел до них */
    public Section LastContent { get; private set; } = Section.Servers;
    public NavigationKind LastKind { get; private set; } = NavigationKind.Switch;
    public event EventHandler? Changed;

    /* Страница на вершине стека текущего раздела */
    public object? Page => stacks.TryGetValue(Current, out var s) && s.Count > 0 ? s[^1] : null;
    public bool CanGoBack => stacks.TryGetValue(Current, out var s) && s.Count > 1;

    /* Корневая страница раздела */
    public void SetRoot(Section section, object page)
    {
        stacks[section] = [page];
        if (section == Current) Raise(NavigationKind.Switch);
    }

    /* Источник данных сменился: все разделы — к корню, текущий — «Серверы» (вложенные экраны держали прежние данные) */
    public void Reset()
    {
        foreach (var s in stacks.Values) if (s.Count > 1) s.RemoveRange(1, s.Count - 1);
        Current = stacks.ContainsKey(Section.Servers) ? Section.Servers : Current;
        if (Current != Section.Settings) LastContent = Current;
        Raise(NavigationKind.Switch);
    }

    public object? Root(Section section) => stacks.TryGetValue(section, out var s) && s.Count > 0 ? s[0] : null;

    public void Select(Section section)
    {
        if (!stacks.ContainsKey(section)) return;
        if (section == Current)
        {
            PopToRoot();
            return;
        }
        Current = section;
        if (section != Section.Settings) LastContent = section;
        Raise(NavigationKind.Switch);
    }

    /* Страница на вершине стека любого раздела (не только текущего) */
    public object? Top(Section section) => stacks.TryGetValue(section, out var s) && s.Count > 0 ? s[^1] : null;

    /* Открыть страницу поверх текущей (в текущем разделе) */
    public void Push(object page)
    {
        if (!stacks.TryGetValue(Current, out var s)) return;
        s.Add(page);
        Raise(page is IExpandingPage ? NavigationKind.Expand : NavigationKind.Forward);
    }

    public bool Pop()
    {
        if (!CanGoBack) return false;
        var s = stacks[Current];
        var popped = s[^1];
        s.RemoveAt(s.Count - 1);
        Raise(popped is IExpandingPage ? NavigationKind.Collapse : NavigationKind.Back);
        return true;
    }

    public void PopToRoot()
    {
        if (!CanGoBack) return;
        var s = stacks[Current];
        s.RemoveRange(1, s.Count - 1);
        Raise(NavigationKind.Back);
    }

    void Raise(NavigationKind kind)
    {
        LastKind = kind;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
