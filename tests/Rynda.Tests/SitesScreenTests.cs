using Rynda.App.ViewModels;
using Rynda.Core;

namespace Rynda.Tests;

/* Поиск и адреса экрана «Сайты и админки» */
public sealed class SitesScreenTests
{
    static CatalogItemEntry Item(string title, string url, string? note = null, params string[] tags) =>
        new(Guid.NewGuid(), Guid.NewGuid(), title, url, note, tags, 1, null, 1, DateTimeOffset.UnixEpoch, null);

    [Theory]
    [InlineData("forg", true)]
    [InlineData("GIT.DEEV", true)]
    [InlineData("код", true)]       // метка
    [InlineData("репозитор", true)] // заметка
    [InlineData("разработка", true)] // название группы
    [InlineData("  ", true)]
    [InlineData("почта", false)]
    public void Search_looks_in_title_address_tags_note_and_group(string query, bool expected) =>
        Assert.Equal(expected, SitesViewModel.Matches(query, Item("Forgejo", "https://git.deev.su/", "Репозитории", "код"), "Разработка"));

    [Theory]
    [InlineData("https://git.deev.su/", "git.deev.su")]
    [InlineData("https://git.deev.su/EDeev/-/packages/", "git.deev.su/EDeev/-/packages")]
    [InlineData("не адрес", "не адрес")]
    public void Address_is_shown_without_scheme(string url, string expected) => Assert.Equal(expected, SitesViewModel.Address(url));
}
