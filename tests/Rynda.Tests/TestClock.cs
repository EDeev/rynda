using System.Runtime.CompilerServices;
using Rynda.App.Services;

namespace Rynda.Tests;

/* Проверки ждут московского времени на экранах, где бы их ни запустили */
static class TestClock
{
    [ModuleInitializer]
    internal static void Moscow() => LocalClock.Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
}
