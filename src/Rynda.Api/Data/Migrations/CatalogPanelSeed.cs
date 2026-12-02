namespace Rynda.Api.Data.Migrations;

// Начальный набор ссылок каталога.
internal static class CatalogPanelSeed
{
    static readonly Guid Providers = new("c49a33b3-22e3-59db-bcef-174c7fa2c26e");
    static readonly Guid Development = new("245fd464-091f-50c0-a5aa-fdbceade23e6");
    static readonly Guid Monitoring = new("952324d7-0afb-5249-af84-2e039abc4229");
    static readonly Guid Vpn = new("0b39a288-0fb6-58ff-8835-0c0c1c998127");
    static readonly Guid Routers = new("33c07b70-2621-5389-b671-7c585064d99d");
    static readonly Guid Analytics = new("4000a7d4-906a-53aa-ba2b-a7bd9d2af0f3");
    static readonly Guid Mail = new("cf21e99e-fbe0-511f-8b6a-ecd221fe79f0");
    static readonly Guid Other = new("e39c09ed-6f10-59af-b770-a4430b2dbace");

    internal static readonly (Guid Id, string Code, string Title, int Sort)[] Groups =
    [
        (Providers, "providers", "Мои провайдеры", 1),
        (Development, "development", "Разработка", 2),
        (Monitoring, "monitoring", "Мониторинг", 3),
        (Vpn, "vpn", "VPN подключения", 4),
        (Routers, "routers", "Роутеры", 5),
        (Analytics, "analytics", "Аналитика deev.space", 6),
        (Mail, "mail", "Почта", 7),
        (Other, "other", "Другие ресурсы", 8),
    ];

    internal static readonly (Guid Id, Guid GroupId, string Title, string Url, int Sort, string? CheckKind, string? CheckTarget)[] Items =
    [
        (new("27345882-9f20-5643-b4f9-0dc1fc5ea2c0"), Providers, "Timeweb",
            "https://timeweb.cloud/my/projects", 1, null, null),
        (new("3f15f25a-dbcc-5aa8-b315-d3672c711eb3"), Providers, "Рег.ру",
            "https://cloud.reg.ru/panel/", 2, null, null),
        (new("3b41f8c5-305d-5b89-b5e7-64999b511cb0"), Providers, "SmartApe",
            "https://cp.smartape.ru/billmgr?startform=vds", 3, null, null),
        (new("ce753df0-7228-5fdd-ab54-c2d269183aed"), Development, "Forgejo",
            "https://git.deev.su", 1, "bb", "https://git.deev.su/"),
        (new("60e5326b-1b69-5fd4-b1f0-af2e0a0e7419"), Development, "Davi Web",
            "https://davi.deev.su", 2, "bb", "https://davi.deev.su/"),
        (new("104d8388-c13d-52d0-a3d7-e14637fbe978"), Development, "Packages",
            "https://git.deev.su/EDeev/-/packages", 3, "bb", "https://git.deev.su/"),
        (new("ec8c2be5-f11c-5e3b-9397-1e0057435b30"), Monitoring, "Prometheus",
            "https://prometheus.deev.su/targets", 1, "bb", "https://prometheus.deev.su/"),
        (new("b68b6715-f109-5a65-98b2-69cc4af9b3cc"), Monitoring, "Metabase",
            "https://mb.deev.su", 2, "bb", "https://mb.deev.su/"),
        (new("bc404ff1-fa8a-55b7-ae13-15082826ae37"), Vpn, "Remnawave",
            "https://remna.deev.su/", 1, "prom", "up{job=\"remnawave_msk\"}"),
        (new("c3059b8c-3136-578d-97a6-3278efa3738b"), Vpn, "WireGuard AMS",
            "https://wg.deev.su/", 2, "bb", "https://wg.deev.su/"),
        (new("74433965-5815-5854-ad51-ec048998f8fa"), Vpn, "OlcRTC VPN",
            "https://olcrtc.deev.su/admin", 3, "bb", "https://olcrtc.deev.su/admin"),
        (new("756dbf70-5877-56c3-836e-cf42562edd5f"), Vpn, "WireGuard PRG",
            "https://prgwg.deev.su/", 4, "bb", "https://prgwg.deev.su/"),
        (new("b4b07698-12b6-5eb9-9778-44dd2f7d20fa"), Routers, "Роутер в Рязани",
            "https://198.51.100.7:8443/", 1, null, null),
        (new("1f5676c6-b330-5b0a-b583-a9e2bded6ebf"), Routers, "Роутер в Москве",
            "https://192.168.1.1/", 2, null, null),
        (new("e68a7499-a683-5c60-847d-9e40f11fd8e0"), Analytics, "Админка Django",
            "https://deev.space/admin/", 1, "bb", "https://deev.space/"),
        (new("ad055031-2424-501e-acd4-dd25240cf0f4"), Analytics, "Яндекс Метрика",
            "https://metrika.yandex.ru/list", 2, null, null),
        (new("d00b89cd-16e4-518f-b1e7-b7935d3aa63a"), Analytics, "Яндекс Вебмастер",
            "https://webmaster.yandex.ru/sites/", 3, null, null),
        (new("d609a916-bc2c-5b49-97fd-8879eb74c1d8"), Analytics, "Google Analytics",
            "https://analytics.google.com/", 4, null, null),
        (new("3cff6d8b-e434-5072-a8bd-f87791fda510"), Analytics, "Google Search Console",
            "https://search.google.com/search-console", 5, null, null),
        (new("e18c04e6-35af-5955-b6ae-1b525b3c10b2"), Mail, "PostfixAdmin",
            "https://post.deev.su", 1, "bb", "https://post.deev.su/"),
        (new("b85135f2-d7ce-5213-9640-d8d324c4e5e0"), Mail, "Cypht",
            "https://mail.deev.su", 2, "bb", "https://mail.deev.su/"),
        (new("dfe31dc7-cdf6-5a76-9f16-39a02cdba7cb"), Other, "Облако",
            "https://cloud.deev.su/", 1, "bb", "https://cloud.deev.su/"),
        (new("2ad60d1f-c366-5b60-a8f5-586ee22d41a9"), Other, "КвизЛиз",
            "https://quiz.deev.su/", 2, "bb", "https://quiz.deev.su/"),
        (new("c653ee71-416b-52c6-a679-fe07d7899d97"), Other, "AI-расписания",
            "https://tablo.deev.su/", 3, "bb", "https://tablo.deev.su/"),
        (new("eea12cbe-0cda-5dfe-88d0-de5417c68c42"), Other, "Инструменты и утилиты",
            "https://fe0.ru/", 4, "bb", "https://fe0.ru/"),
        (new("a0092752-8a31-5d53-a323-8911c8623eaa"), Other, "CompileHub",
            "https://compilehub.ru/", 5, "bb", "https://compilehub.ru/"),
        (new("eea5231a-f9c4-575a-af21-ef0e81b7dddc"), Other, "Игровой сервер",
            "https://mine.deev.su/", 6, "http", "https://mine.deev.su/"),
        (new("d1fd4a3d-36b3-584d-9125-02f06d91a014"), Other, "CDN Server",
            "https://cdn.deev.space/", 7, "bb", "https://cdn.deev.space/"),
        (new("e10f633e-283d-588d-a5ad-9d74da27a5b4"), Other, "Старый сайт deev.space",
            "https://old.deev.su", 8, "bb", "https://old.deev.su/"),
        (new("c3eeebce-cafb-5b4b-af75-780d4a3172df"), Other, "Light Earth",
            "https://lightearth.ru/", 9, "bb", "https://lightearth.ru/"),
        (new("628be27a-a08f-585d-a6e2-6bcd48e6c5a1"), Other, "Сайт команды New-Devs",
            "https://new-devs.ru/", 10, "bb", "https://new-devs.ru/"),
    ];
}
