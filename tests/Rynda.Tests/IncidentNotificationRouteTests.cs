using Rynda.App;

namespace Rynda.Tests;

public sealed class IncidentNotificationRouteTests
{
    static readonly Uri Api = new("https://monitor.test/rynda/api/");

    [Fact]
    public void Different_notifications_keep_their_own_event_id()
    {
        var first = IncidentNotificationRoute.Create(Api, 42);
        var second = IncidentNotificationRoute.Create(Api, 43);
        Assert.NotEqual(first, second);
        Assert.Equal(42L, IncidentNotificationRoute.ReadEventId(Api, first));
        Assert.Equal(43L, IncidentNotificationRoute.ReadEventId(Api, second));
    }

    [Fact]
    public void A_notification_from_another_api_does_not_open_history_here()
    {
        var other = new Uri("https://monitor.test/other/");
        Assert.Null(IncidentNotificationRoute.ReadEventId(other, IncidentNotificationRoute.Create(Api, 42)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://monitor.test/rynda/api/incidents/42")]
    [InlineData("42")]
    public void Unrelated_launch_intents_do_not_navigate(string? data) =>
        Assert.Null(IncidentNotificationRoute.ReadEventId(Api, data));
}
