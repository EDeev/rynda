namespace Rynda.Client;

/* Настройки клиента API. Адрес по умолчанию — panel.deev.su/rynda/api/ (решение владельца, #14); меняется в настройках
   приложения (#23) и ключом --api у CLI (#32), например на локальный API при разработке. */
public sealed record ClientOptions
{
    public static readonly Uri DefaultApiBase = new("https://panel.deev.su/rynda/api/");

    readonly Uri apiBase = DefaultApiBase;

    public Uri ApiBase
    {
        get => apiBase;
        init => apiBase = Normalize(value);
    }

    /* Адрес приводится к виду, с которым склеиваются относительные пути: без «/» в конце new Uri(base, "health")
       отбросил бы последний сегмент (/rynda/api → /rynda/health). И только HTTPS — иначе токен устройства ушёл бы
       открытым текстом; исключение — свой компьютер (разработка с локальным API). */
    public static Uri Normalize(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri)
            throw new ArgumentException($"Адрес API должен быть полным, например {DefaultApiBase}", nameof(address));
        /* Логин и пароль в адресе попали бы на экран и в журналы, а вход у API — по токену устройства. Проверка — первой,
           до любой другой: иначе текст другой ошибки показал бы адрес вместе с паролем */
        if (address.UserInfo.Length > 0)
            throw new ArgumentException("В адресе API не должно быть логина и пароля — вход по токену устройства", nameof(address));
        /* ?… и #… сломали бы склейку путей, а в ?token=… — тот же секрет. По исходной строке: у пустых «?» и «#»
           Query и Fragment пустые, а склейку они всё равно ломают */
        if (address.OriginalString.Contains('?') || address.OriginalString.Contains('#'))
            throw new ArgumentException($"В адресе API не должно быть «?…» и «#…»: «{Safe(address)}…»", nameof(address));
        if (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            throw new ArgumentException(
                $"Адрес API — только https:// (http:// — лишь для своего компьютера): «{Safe(address)}»", nameof(address));
        return address.AbsolutePath.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");
    }

    /* Адрес для текста ошибки — без логина, пароля, ?… и #…: текст попадает на экран и в журналы */
    static string Safe(Uri address) => address.GetComponents(
        UriComponents.Scheme | UriComponents.Host | UriComponents.Port | UriComponents.Path, UriFormat.UriEscaped);
}
