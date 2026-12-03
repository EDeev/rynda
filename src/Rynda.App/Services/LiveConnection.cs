using Rynda.App.ViewModels;
using Rynda.Client;

namespace Rynda.App.Services;

/* Живое подключение компьютера (история инцидентов и уведомления) следует за источником данных: в демо и поверх снимка
   его нет — иначе уведомление открыло бы живой инцидент поверх файла; вернулись к своим данным — подключаемся заново */
public sealed class LiveConnection(AppSession session, SessionConnector connector, IncidentsViewModel incidents, Func<bool> hasToken)
{
    bool Local => session.IsDemo || session.IsSnapshot;

    public void Attach()
    {
        /* Каждый вход (в том числе повторный после отказа в доступе) заново поднимает подключение с новым токеном */
        session.SignedIn += (_, _) => { if (!Local) connector.Restart(); };
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppSession.IsSnapshot) or nameof(AppSession.IsDemo)) Sync();
        };
    }

    /* Подключить при старте, если входа достаточно; false — токена нет, ждём SignedIn */
    public bool Start()
    {
        if (Local) return false;
        if (!hasToken()) return false;
        connector.Restart();
        return true;
    }

    void Sync()
    {
        if (Local)
        {
            connector.Stop();
            incidents.EndSession();
            return;
        }
        try { if (hasToken()) connector.Restart(); }
        catch (TokenStoreException) { }
    }
}
