namespace Rynda.Client;

/* Настройки клиента API. Адреса по умолчанию нет: у каждого свой сервер, его вводят при первом входе, меняют в настройках
   приложения или ключом --api командной строки */
public sealed record ClientOptions
{
    public const string Example = "https://rynda.example.org/rynda/api/";

    /* Адрес ещё не задан. Имя в зоне .invalid не существует и не появится (RFC 2606): запрос по ошибке никуда не уйдёт */
    static readonly Uri Unset = new("https://server.invalid/");

    readonly Uri apiBase = Unset;

    public bool IsSet => apiBase != Unset;

    /* Отпечаток ключа сервера с собственным сертификатом (ConnectCode.PinOf); null - сертификат обычный */
    public string? Pin { get; init; }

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
            throw new ArgumentException(Tr($"Адрес API должен быть полным, например {Example}"), nameof(address));
        /* Логин и пароль в адресе попали бы на экран и в журналы, а вход у API — по токену устройства. Проверка — первой,
           до любой другой: иначе текст другой ошибки показал бы адрес вместе с паролем */
        if (address.UserInfo.Length > 0)
            throw new ArgumentException(Tr("В адресе API не должно быть логина и пароля — вход по токену устройства"), nameof(address));
        /* ?… и #… сломали бы склейку путей, а в ?token=… — тот же секрет. По исходной строке: у пустых «?» и «#»
           Query и Fragment пустые, а склейку они всё равно ломают */
        if (address.OriginalString.Contains('?') || address.OriginalString.Contains('#'))
            throw new ArgumentException(Tr($"В адресе API не должно быть «?…» и «#…»: «{Safe(address)}…»"), nameof(address));
        if (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            throw new ArgumentException(
                Tr($"Адрес API — только https:// (http:// — лишь для своего компьютера): «{Safe(address)}»"), nameof(address));
        return address.AbsolutePath.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");
    }

    /* Адрес для текста ошибки — без логина, пароля, ?… и #…: текст попадает на экран и в журналы */
    static string Safe(Uri address) => address.GetComponents(
        UriComponents.Scheme | UriComponents.Host | UriComponents.Port | UriComponents.Path, UriFormat.UriEscaped);
}
