using System.Text.Json.Nodes;

namespace Doover.Models;

/// <summary>
/// Notification severity (pydoover <c>NotificationSeverity</c>). Subscribers
/// only receive notifications at or above their subscription severity.
/// <para>
/// The values are the integers the database stores. The server has a
/// hand-written deserialiser for severity that accepts <em>either</em> the
/// integer or the member name, so <see cref="Notification.ToJson"/> keeps
/// sending the historical integer;
/// <see cref="NotificationEnums.Wire(NotificationSeverity)"/> gives the name for
/// the paths that need it.
/// </para>
/// </summary>
public enum NotificationSeverity
{
    Trace = 3,
    Debug = 4,
    Info = 5,
    Warn = 6,
    Critical = 7,
}

/// <summary>
/// The transport a notification endpoint delivers over (pydoover
/// <c>NotificationType</c>).
/// <para>
/// Unlike <see cref="NotificationSeverity"/>, the server has <em>no</em> integer
/// deserialiser for this one — anything sent as a type must be the member name.
/// The numbers here are the database's internal storage only.
/// </para>
/// </summary>
public enum NotificationType
{
    Email = 1,
    Sms = 2,
    WebPush = 3,
    Http = 4,
    Placeholder = 5,
    FirebasePush = 6,
}

/// <summary>Wire names and lenient parsing for the notification enums.</summary>
public static class NotificationEnums
{
    public static readonly NotificationSeverity[] AllSeverities =
    [
        NotificationSeverity.Trace,
        NotificationSeverity.Debug,
        NotificationSeverity.Info,
        NotificationSeverity.Warn,
        NotificationSeverity.Critical,
    ];

    public static readonly NotificationType[] AllTypes =
    [
        NotificationType.Email,
        NotificationType.Sms,
        NotificationType.WebPush,
        NotificationType.Http,
        NotificationType.Placeholder,
        NotificationType.FirebasePush,
    ];

    /// <summary>The member name — how the API represents this severity in JSON.</summary>
    public static string Wire(this NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Trace => "Trace",
        NotificationSeverity.Debug => "Debug",
        NotificationSeverity.Info => "Info",
        NotificationSeverity.Warn => "Warn",
        NotificationSeverity.Critical => "Critical",
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, null),
    };

    /// <summary>The value to put on the wire for this type — the member name.</summary>
    public static string Wire(this NotificationType type) => type switch
    {
        NotificationType.Email => "Email",
        NotificationType.Sms => "Sms",
        NotificationType.WebPush => "WebPush",
        NotificationType.Http => "Http",
        NotificationType.Placeholder => "Placeholder",
        NotificationType.FirebasePush => "FirebasePush",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>Parse from the stored integer, or <c>null</c> if unrecognised.</summary>
    public static NotificationSeverity? SeverityFromValue(long value) =>
        AllSeverities.Cast<NotificationSeverity?>().FirstOrDefault(s => (long)s! == value);

    /// <summary>Parse from the stored integer, or <c>null</c> if unrecognised.</summary>
    public static NotificationType? TypeFromValue(long value) =>
        AllTypes.Cast<NotificationType?>().FirstOrDefault(t => (long)t! == value);

    /// <summary>
    /// Parse a severity from its name, case-insensitively, plus the misspellings
    /// people reach for — pydoover <c>_NameWireEnum._missing_</c> and
    /// <c>NotificationSeverity._aliases</c>.
    /// <para>
    /// <c>Warn</c> and <c>Critical</c> are the two guessed wrong most often,
    /// since Python's logging module spells them <c>warning</c>/<c>critical</c>
    /// and most people write <c>error</c>. The server matches names exactly and
    /// rejects all three — and on the notifications channel that rejection is
    /// <em>silent</em>, the payload being replaced by its own raw JSON, which
    /// surfaces as an unreadable notification on a subscriber's phone. Resolving
    /// it here is what stops that.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidPayloadException">The name matches nothing.</exception>
    public static NotificationSeverity ParseSeverity(string text)
    {
        var key = text.Trim().ToLowerInvariant();
        foreach (var member in AllSeverities)
        {
            if (member.Wire().ToLowerInvariant() == key)
            {
                return member;
            }
        }

        return key switch
        {
            "warning" => NotificationSeverity.Warn,
            "error" or "err" or "fatal" or "crit" => NotificationSeverity.Critical,
            _ => throw new InvalidPayloadException(
                $"\"{text}\" is not a valid NotificationSeverity — expected one of "
                + string.Join(", ", AllSeverities.Select(Wire))),
        };
    }

    /// <summary>Parse a notification type from its name, case-insensitively.</summary>
    /// <exception cref="InvalidPayloadException">The name matches nothing.</exception>
    public static NotificationType ParseType(string text)
    {
        var key = text.Trim().ToLowerInvariant();
        foreach (var member in AllTypes)
        {
            if (member.Wire().ToLowerInvariant() == key)
            {
                return member;
            }
        }

        throw new InvalidPayloadException(
            $"\"{text}\" is not a valid NotificationType — expected one of "
            + string.Join(", ", AllTypes.Select(Wire)));
    }
}

/// <summary>
/// A notification message sent via the <c>notifications</c> channel — mirrors
/// the server-side <c>NotificationChannelMessagePayload</c>. Publishing a
/// message with this payload causes the Doover cloud to fan the notification out
/// to matching subscriptions (email / SMS / web push / http).
/// <para>
/// A payload the server cannot deserialise is <em>not</em> rejected — it is
/// quietly replaced by one whose message is the raw JSON, surfacing as an
/// unreadable notification on a subscriber's phone long after the fact. Failing
/// in <see cref="Validate"/> before the write keeps the mistake in the
/// application, where it is visible.
/// </para>
/// </summary>
public sealed class Notification
{
    public Notification(string message)
    {
        Message = message;
    }

    /// <summary>The channel notifications are published on.</summary>
    public const string Channel = "notifications";

    /// <summary>The notification body. Required.</summary>
    public string Message { get; set; }

    /// <summary>Optional title / headline.</summary>
    public string? Title { get; set; }

    public NotificationSeverity? Severity { get; set; }

    /// <summary>
    /// Optional topic string matched against subscription <c>topic_filter</c>s.
    /// </summary>
    public string? Topic { get; set; }

    public Notification WithTitle(string title)
    {
        Title = title;
        return this;
    }

    public Notification WithSeverity(NotificationSeverity severity)
    {
        Severity = severity;
        return this;
    }

    public Notification WithTopic(string topic)
    {
        Topic = topic;
        return this;
    }

    /// <summary>
    /// Reject a payload the server would silently mangle — pydoover validates
    /// the same things in <c>Notification.__init__</c>. Called by the send
    /// paths, so applications rarely call it directly.
    /// </summary>
    /// <exception cref="InvalidPayloadException">The message is empty.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Message))
        {
            throw new InvalidPayloadException("notification message must not be empty");
        }
    }

    /// <summary>
    /// pydoover <c>Notification.to_dict()</c>:
    /// <c>message[, title][, severity][, topic]</c> — set keys only, severity as
    /// its integer value.
    /// </summary>
    public JsonObject ToJson()
    {
        var payload = new JsonObject { ["message"] = Message };
        if (Title is not null)
        {
            payload["title"] = Title;
        }

        if (Severity is { } severity)
        {
            payload["severity"] = (int)severity;
        }

        if (Topic is not null)
        {
            payload["topic"] = Topic;
        }

        return payload;
    }

    public static implicit operator Notification(string message) => new(message);
}
