using Doover.Docker;
using Doover.Utils;

namespace Doover.Tests;

public class PayloadValidationTests
{
    [Fact]
    public void MatchesPydoover()
    {
        var cases = Fixture.LoadCompatArray("payload_validation.json");
        Assert.NotEmpty(cases);

        foreach (var entry in cases)
        {
            var payload = JsonUtil.Get(entry, "payload");
            var expected = JsonUtil.AsBool(JsonUtil.Get(entry, "valid"))!.Value;

            bool actual;
            try
            {
                DeviceAgentClient.ValidatePayload(payload);
                actual = true;
            }
            catch (InvalidPayloadException)
            {
                actual = false;
            }

            Assert.True(
                actual == expected,
                $"payload {PythonJson.Dump(payload)}: expected valid={expected}, got {actual}");
        }
    }
}
