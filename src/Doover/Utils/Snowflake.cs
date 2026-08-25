namespace Doover.Utils;

/// <summary>The resource type encoded in bits 4..8 of a snowflake ID.</summary>
public enum SnowflakeType : byte
{
    Unknown = 0,
    Agent = 1,
    Message = 2,
    Channel = 3,
    WssSession = 4,
    ProcessorSchedule = 5,
    Token = 6,
    NotificationEndpoint = 7,
    NotificationSubscription = 8,
    Attachment = 9,
    Alarm = 10,
    OneShotMessage = 11,
}

/// <summary>
/// Doover snowflake IDs — a port of <c>pydoover/utils/snowflake.py</c>.
/// <para>
/// Layout: <c>millis_since_doover_epoch &lt;&lt; 22 | region &lt;&lt; 18 |
/// instance &lt;&lt; 8 | type &lt;&lt; 4 | rand</c>, where <c>rand</c> cycles
/// through a shuffled 0..16 sequence (here: an atomic counter, which serves the
/// same purpose — distinguishing IDs minted in the same millisecond).
/// </para>
/// </summary>
public static class Snowflake
{
    /// <summary>00:00:00, Jan 1 2025 — the doover epoch, in unix milliseconds.</summary>
    public const ulong DooverEpoch = 1_735_689_600_000;

    private static int _sequence;

    private static ulong NextRand() =>
        (ulong)(Interlocked.Increment(ref _sequence) & 0x0F);

    internal static ulong Assemble(
        ulong millis,
        SnowflakeType typeId,
        byte regionId,
        ushort instanceId,
        ulong rand) =>
        (millis << 22)
        | (((ulong)regionId & 0x0F) << 18)
        | (((ulong)instanceId & 0x3FF) << 8)
        | ((ulong)typeId << 4)
        | rand;

    /// <summary>Generate a snowflake ID stamped with the current time.</summary>
    public static ulong Generate(SnowflakeType typeId, byte regionId = 0, ushort instanceId = 0)
    {
        var millis = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - DooverEpoch;
        return Assemble(millis, typeId, regionId, instanceId, NextRand());
    }

    /// <summary>
    /// Generate a snowflake ID stamped with an explicit unix-millisecond time.
    /// <para>
    /// <paramref name="useRand"/> <c>false</c> (pydoover's default for
    /// <c>generate_snowflake_id_at</c>) zeroes the sequence bits, which is what
    /// <c>before</c>/<c>after</c> message-listing bounds want.
    /// </para>
    /// </summary>
    public static ulong GenerateAt(
        ulong unixMillis,
        SnowflakeType typeId = SnowflakeType.Unknown,
        byte regionId = 0,
        ushort instanceId = 0,
        bool useRand = false)
    {
        // pydoover's subtraction is signed, so a pre-epoch time gives a negative
        // id that protobuf then refuses to put in a uint64 field — loud, if
        // late. The same subtraction here is unsigned and would wrap to a huge
        // valid-looking id, turning "list messages before 2024" into a bound
        // above every real message. Fail at the source instead.
        if (unixMillis < DooverEpoch)
        {
            throw new ArgumentOutOfRangeException(
                nameof(unixMillis),
                unixMillis,
                $"a snowflake id cannot predate the doover epoch ({DooverEpoch} ms, 2025-01-01)");
        }

        return Assemble(unixMillis - DooverEpoch, typeId, regionId, instanceId, useRand ? NextRand() : 0);
    }

    /// <summary>Recover the unix-millisecond timestamp embedded in a snowflake ID.</summary>
    public static ulong UnixMillisFrom(ulong snowflakeId) => (snowflakeId >> 22) + DooverEpoch;

    /// <summary>Recover the timestamp embedded in a snowflake ID.</summary>
    public static DateTimeOffset TimestampFrom(ulong snowflakeId) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)UnixMillisFrom(snowflakeId));
}
