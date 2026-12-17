using System.Collections.Concurrent;
using System.Net;
using Rynda.Core;
using Tmds.DBus.Protocol;

namespace Rynda.App.Desktop;

sealed class LinuxNotifications(string address, Action<long> open) : IAsyncDisposable
{
    const string Service = "org.freedesktop.Notifications";
    const string Path = "/org/freedesktop/Notifications";
    static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(3);
    readonly ConcurrentDictionary<(string Owner, uint Id), long> events = new();
    DBusConnection? connection;
    bool subscribed;

    public static LinuxNotifications? TryCreate(Action<long> open) =>
        DBusAddress.Session is { Length: > 0 } address ? new(address, open) : null;

    /* silent — без звука и с низкой срочностью (тихие часы: «критичные придут тихо», «тихий канал ночью») */
    public async Task ShowAsync(NotificationEvent alert, bool silent = false)
    {
        try
        {
            if (connection is null)
            {
                connection = new DBusConnection(address);
                await connection.ConnectAsync().AsTask().WaitAsync(ReplyTimeout);
            }
            var bus = connection;
            string[] flags;
            try
            {
                flags = await bus.CallMethodAsync(Request(bus, "GetCapabilities"),
                    static (message, _) => message.GetBodyReader().ReadArrayOfString()).WaitAsync(ReplyTimeout);
            }
            catch (DBusExceptionBase) { flags = []; }
            if (flags.Contains("actions") && !subscribed)
            {
                try { await WatchActionsAsync(bus).WaitAsync(ReplyTimeout); subscribed = true; }
                catch (DBusExceptionBase) { }
            }

            var actions = subscribed && flags.Contains("actions");
            var (owner, id) = await bus.CallMethodAsync(Notify(bus, alert, actions, flags.Contains("body-markup"), silent),
                static (message, _) => (message.SenderAsString, message.GetBodyReader().ReadUInt32())).WaitAsync(ReplyTimeout);
            if (actions && owner is not null) events[(owner, id)] = alert.Id;
        }
        catch (DBusErrorReplyException)
        {
            // Ошибка ответа сервиса не разрывает действующую подписку.
        }
        catch (Exception e) when (e is DBusExceptionBase or InvalidOperationException or IOException or TimeoutException)
        {
            ResetConnection();
        }
    }

    async Task WatchActionsAsync(DBusConnection bus)
    {
        var activation = await bus.AddMatchAsync(Rule("ActionInvoked"), static (message, _) =>
        {
            var reader = message.GetBodyReader();
            return (message.SenderAsString, reader.ReadUInt32(), reader.ReadString());
        }, action =>
        {
            if (!action.HasValue) return;
            var (owner, id, command) = action.Value;
            if (owner is not null && command == "default" && events.TryRemove((owner, id), out var eventId))
                open(eventId);
        }, emitOnCapturedContext: false);

        try
        {
            await bus.AddMatchAsync(Rule("NotificationClosed"), static (message, _) =>
                (message.SenderAsString, message.GetBodyReader().ReadUInt32()), closed =>
            {
                if (!closed.HasValue) return;
                var (owner, id) = closed.Value;
                if (owner is not null) events.TryRemove((owner, id), out _);
            }, emitOnCapturedContext: false);
        }
        catch
        {
            activation.Dispose();
            throw;
        }
    }

    static MatchRule Rule(string member) => new()
    {
        Type = MessageType.Signal, Sender = Service, Path = Path, Interface = Service, Member = member
    };

    static MessageBuffer Request(DBusConnection bus, string member)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: member);
        return writer.CreateMessage();
    }

    static MessageBuffer Notify(DBusConnection bus, NotificationEvent alert, bool actions, bool markup, bool silent)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: "Notify",
            signature: "susssasa{sv}i");
        writer.WriteString("Rynda");
        writer.WriteUInt32(0);
        writer.WriteString("");
        writer.WriteString(alert.Title);
        writer.WriteString(markup ? WebUtility.HtmlEncode(alert.Body) : alert.Body);
        writer.WriteArray(actions ? new[] { "default", Tr("Открыть инцидент") } : System.Array.Empty<string>());
        var hints = writer.WriteDictionaryStart();
        if (silent)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString("suppress-sound");
            writer.WriteVariantBool(true);
            writer.WriteDictionaryEntryStart();
            writer.WriteString("urgency");
            writer.WriteVariantByte(0);
        }
        writer.WriteDictionaryEnd(hints);
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    static async Task TryCloseAsync(DBusConnection bus, (string Owner, uint Id) notification)
    {
        try { await bus.CallMethodAsync(Close(bus, notification)).WaitAsync(ReplyTimeout); }
        catch (Exception e) when (e is DBusExceptionBase or InvalidOperationException or IOException or TimeoutException) { }
    }

    static MessageBuffer Close(DBusConnection bus, (string Owner, uint Id) notification)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: notification.Owner, path: Path, @interface: Service,
            member: "CloseNotification", signature: "u");
        writer.WriteUInt32(notification.Id);
        return writer.CreateMessage();
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is { } bus)
            await Task.WhenAll(events.Keys.Select(key => TryCloseAsync(bus, key)));
        ResetConnection();
        events.Clear();
    }

    void ResetConnection()
    {
        connection?.Dispose();
        connection = null;
        subscribed = false;
    }
}
