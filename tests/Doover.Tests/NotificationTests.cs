using Doover.Models;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The notification payload and its enums.
/// <para>
/// The stakes here are unusual: the server does not reject a payload it cannot
/// deserialise — it silently replaces it with one whose message is the raw JSON,
/// which surfaces as an unreadable notification on a subscriber's phone long
/// after the fact. So the shape and the lenient name parsing are both load-bearing.
/// </para>
/// </summary>
public class NotificationTests
{
    [Fact]
    public void ThePayloadShapeMatchesPydoover()
    {
        var full = new Notification("tank low")
            .WithTitle("Level alert")
            .WithSeverity(NotificationSeverity.Warn)
            .WithTopic("levels");

        // Set keys only, in pydoover's order, with severity as its integer.
        Assert.Equal(
            """{"message":"tank low","title":"Level alert","severity":6,"topic":"levels"}""",
            PythonJson.Dump(full.ToJson()));

        // A bare message carries only the required key.
        Assert.Equal("""{"message":"hi"}""", PythonJson.Dump(new Notification("hi").ToJson()));
    }

    [Fact]
    public void AnEmptyMessageIsRejectedBeforeTheWrite()
    {
        new Notification("hi").Validate();
        Assert.Throws<InvalidPayloadException>(() => new Notification("").Validate());
        Assert.Throws<InvalidPayloadException>(() => new Notification("   ").Validate());
    }

    [Theory]
    // Names, case-insensitively.
    [InlineData("Warn", NotificationSeverity.Warn)]
    [InlineData(" info ", NotificationSeverity.Info)]
    [InlineData("TRACE", NotificationSeverity.Trace)]
    // The aliases people actually reach for, which the server rejects: Python's
    // logging module spells these `warning`/`critical`, and most people write
    // `error`.
    [InlineData("warning", NotificationSeverity.Warn)]
    [InlineData("WARNING", NotificationSeverity.Warn)]
    [InlineData("error", NotificationSeverity.Critical)]
    [InlineData("err", NotificationSeverity.Critical)]
    [InlineData("fatal", NotificationSeverity.Critical)]
    [InlineData("crit", NotificationSeverity.Critical)]
    [InlineData("critical", NotificationSeverity.Critical)]
    public void SeverityParsesNamesAndTheCommonMisspellings(string text, NotificationSeverity expected) =>
        Assert.Equal(expected, NotificationEnums.ParseSeverity(text));

    [Fact]
    public void AnUnrecognisedSeverityListsTheValidOnes()
    {
        var error = Assert.Throws<InvalidPayloadException>(
            () => NotificationEnums.ParseSeverity("chatty"));
        Assert.Contains("chatty", error.Message, StringComparison.Ordinal);
        Assert.Contains("Critical", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SeverityGoesOnTheWireAsAnIntegerButHasAName()
    {
        // The server has a hand-written deserialiser for severity that takes
        // either form, so the payload keeps the historical integer.
        Assert.Equal(6, (int)NotificationSeverity.Warn);
        Assert.Equal("Warn", NotificationSeverity.Warn.Wire());
        Assert.Equal(NotificationSeverity.Warn, NotificationEnums.SeverityFromValue(6));
        Assert.Null(NotificationEnums.SeverityFromValue(99));
    }

    [Fact]
    public void NotificationTypeIsNameOnTheWire()
    {
        // Unlike severity, the server has no integer deserialiser for type.
        Assert.Equal("WebPush", NotificationType.WebPush.Wire());
        Assert.Equal("FirebasePush", NotificationType.FirebasePush.Wire());
        Assert.Equal(6, (int)NotificationType.FirebasePush);

        Assert.Equal(NotificationType.Email, NotificationEnums.ParseType("email"));
        Assert.Equal(NotificationType.FirebasePush, NotificationEnums.ParseType("firebasepush"));
        Assert.Throws<InvalidPayloadException>(() => NotificationEnums.ParseType("carrier-pigeon"));
    }

    [Fact]
    public void AStringConvertsToANotification()
    {
        Notification implicitly = "tank low";
        Assert.Equal("tank low", implicitly.Message);
        Assert.Null(implicitly.Severity);
    }
}
