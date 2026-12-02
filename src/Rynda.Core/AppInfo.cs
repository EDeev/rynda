using System.Reflection;

namespace Rynda.Core;

/* Название и версия — одно место для окна, телефона и CLI: чтобы «О программе» и `rynda --version` не расходились.
   Версия берётся из сборки (Directory.Build.props), а не пишется второй раз руками. */
public static class AppInfo
{
    public const string Name = "Rynda";

    /* Не прочиталась версия — так и пишем, а не «0.0.0»: правдоподобная выдуманная версия хуже честного «неизвестна» */
    public const string UnknownVersion = "неизвестна";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? UnknownVersion;
}
