using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// Replays the pydoover-generated log-trigger fixtures: each case's value
/// sequence runs through the trigger set with pydoover's exact <c>prev</c>
/// semantics (the stored value, else the declared default, else "not set") and
/// must reproduce the recorded fire/no-fire decisions.
/// </summary>
public class LogTriggerTests
{
    /// <summary>Construct a trigger from the fixture's machine-readable spec.</summary>
    private static LogTrigger TriggerFromSpec(JsonNode? spec)
    {
        var kind = JsonUtil.GetString(spec, "kind");
        var deadband = JsonUtil.AsDouble(JsonUtil.Get(spec, "deadband"));

        double[] Thresholds() =>
            ((JsonArray)JsonUtil.Get(spec, "thresholds")!)
            .Select(t => JsonUtil.AsDouble(t)!.Value)
            .ToArray();

        LogTrigger WithDeadband(LogTrigger trigger) =>
            deadband is { } band ? trigger.WithDeadband(band) : trigger;

        return kind switch
        {
            "cross" => WithDeadband(LogTrigger.Cross(Thresholds())),
            "rise" => WithDeadband(LogTrigger.Rise(Thresholds())),
            "fall" => WithDeadband(LogTrigger.Fall(Thresholds())),
            "delta" => JsonUtil.AsDouble(JsonUtil.Get(spec, "amount")) is { } amount
                ? LogTrigger.DeltaAmount(amount)
                : LogTrigger.DeltaPercent(
                    JsonUtil.AsDouble(JsonUtil.Get(spec, "percent"))
                    ?? throw new InvalidOperationException("delta needs amount or percent")),
            "any_change" => LogTrigger.AnyChange(),
            "enter" => LogTrigger.Enter(JsonUtil.Get(spec, "value")),
            "exit" => LogTrigger.Exit(JsonUtil.Get(spec, "value")),
            _ => throw new InvalidOperationException($"unknown trigger kind '{kind}'"),
        };
    }

    [Fact]
    public void LogTriggersMatchPydoover()
    {
        var cases = Fixture.LoadCompatArray("log_triggers.json");
        Assert.True(cases.Count >= 29, $"fixture corpus unexpectedly small: {cases.Count}");

        foreach (var entry in cases)
        {
            var id = JsonUtil.GetString(entry, "case")!;
            var triggers = ((JsonArray)JsonUtil.Get(entry, "triggers")!)
                .Select(TriggerFromSpec)
                .ToList();

            // A "default" key that is absent is pydoover's NotSet; present —
            // even holding null — is a declared default.
            var hasDefault = entry is JsonObject obj && obj.ContainsKey("default");
            var declaredDefault = hasDefault ? JsonUtil.Get(entry, "default") : null;
            var set = new TriggerSet(triggers, declaredDefault, hasDefault);

            var values = (JsonArray)JsonUtil.Get(entry, "values")!;
            var expected = ((JsonArray)JsonUtil.Get(entry, "fired")!)
                .Select(f => JsonUtil.AsBool(f)!.Value)
                .ToArray();
            var explicitLog = JsonUtil.Get(entry, "explicit_log") is JsonArray flags
                ? flags.Select(f => JsonUtil.AsBool(f)!.Value).ToArray()
                : new bool[values.Count];

            // Replay pydoover `Tags._set_tag_value`: prev = the stored value (the
            // trigger set applies the declared-default fallback), evaluate every
            // trigger, OR with the caller's explicit log flag, then store.
            JsonNode? stored = null;
            var hasStored = false;
            for (var i = 0; i < values.Count; i++)
            {
                var value = values[i];
                var fired = set.Evaluate(stored, hasStored, value);
                var logged = fired || explicitLog[i];

                Assert.True(
                    logged == expected[i],
                    $"case {id}: step {i} (value {PythonJson.Dump(value)}) fired={fired} "
                    + $"explicit={explicitLog[i]}, expected {expected[i]}");

                stored = JsonUtil.Clone(value);
                hasStored = true;
            }
        }
    }

    [Fact]
    public void TriggersAreValidatedAgainstTheTagType()
    {
        // pydoover raises TypeError at declaration time for a mismatch.
        var mismatch = Assert.Throws<InvalidOperationException>(
            () => LogTriggerValidation.Validate("boolean", [LogTrigger.DeltaAmount(1.0)]));
        Assert.Contains("log_on accepts", mismatch.Message, StringComparison.Ordinal);

        var unsupported = Assert.Throws<InvalidOperationException>(
            () => LogTriggerValidation.Validate("object", [LogTrigger.AnyChange()]));
        Assert.Contains("not supported for tag_type", unsupported.Message, StringComparison.Ordinal);

        // And a threshold-less crossing is refused outright.
        Assert.Throws<ArgumentException>(() => LogTrigger.Cross());
    }
}
