using Doover.Docker;

namespace Doover.Tests;

/// <summary>
/// Option resolution: a CLI flag beats its environment variable, which beats the
/// default.
/// <para>
/// This is deployment-critical and invisible when wrong — an app that silently
/// dials the default agent URI instead of the configured one looks like a network
/// problem, not a parsing one. The env-var reads are process-global, so each case
/// sets and clears them around itself.
/// </para>
/// </summary>
[Collection(nameof(RunOptionsTests))]
[CollectionDefinition(nameof(RunOptionsTests), DisableParallelization = true)]
public class RunOptionsTests : IDisposable
{
    private static readonly string[] Variables =
    [
        "DDA_URI", "PLT_URI", "MODBUS_URI", "APP_KEY", "CONFIG_FP",
        "HEALTHCHECK_PORT", "REMOTE_DEV", "DEBUG",
    ];

    private readonly Dictionary<string, string?> _saved = Variables
        .ToDictionary(name => name, Environment.GetEnvironmentVariable);

    public RunOptionsTests()
    {
        foreach (var name in Variables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void TheDefaultsMatchPydoovers()
    {
        var options = RunOptions.FromEnvironment();

        Assert.Equal("localhost:50051", options.DdaUri);
        Assert.Equal("localhost:50053", options.PlatformUri);
        Assert.Equal("localhost:50054", options.ModbusUri);
        Assert.Equal(string.Empty, options.AppKey);
        Assert.Null(options.ConfigFilePath);
        Assert.Equal(49200, options.HealthcheckPort);
        Assert.False(options.Debug);
    }

    [Fact]
    public void EnvironmentVariablesAreRead()
    {
        Environment.SetEnvironmentVariable("DDA_URI", "10.0.0.5:50051");
        Environment.SetEnvironmentVariable("APP_KEY", "level_app");
        Environment.SetEnvironmentVariable("CONFIG_FP", "/etc/doover/config.json");
        Environment.SetEnvironmentVariable("HEALTHCHECK_PORT", "9999");
        Environment.SetEnvironmentVariable("DEBUG", "1");

        var options = RunOptions.FromEnvironment();

        Assert.Equal("10.0.0.5:50051", options.DdaUri);
        Assert.Equal("level_app", options.AppKey);
        Assert.Equal("/etc/doover/config.json", options.ConfigFilePath);
        Assert.Equal(9999, options.HealthcheckPort);
        Assert.True(options.Debug);
    }

    [Fact]
    public void AFlagBeatsItsEnvironmentVariable()
    {
        Environment.SetEnvironmentVariable("DDA_URI", "from-env:50051");
        Environment.SetEnvironmentVariable("APP_KEY", "from_env");

        var options = RunOptions.FromEnvironment(
            ["--dda-uri", "from-flag:50051", "--app-key", "from_flag"]);

        Assert.Equal("from-flag:50051", options.DdaUri);
        Assert.Equal("from_flag", options.AppKey);
    }

    [Fact]
    public void SnakeCaseFlagsAreAcceptedToo()
    {
        // pydoover's argparse accepted both spellings; device scripts use either.
        var options = RunOptions.FromEnvironment(["--dda_uri", "snake:50051", "--app_key", "snake"]);

        Assert.Equal("snake:50051", options.DdaUri);
        Assert.Equal("snake", options.AppKey);
    }

    [Fact]
    public void AnEmptyEnvironmentVariableFallsBackToTheDefault()
    {
        // An unset-but-exported variable is a real deployment shape, and must not
        // resolve to an empty URI.
        Environment.SetEnvironmentVariable("DDA_URI", string.Empty);
        Assert.Equal("localhost:50051", RunOptions.FromEnvironment().DdaUri);
    }

    [Fact]
    public void RemoteDevRewritesEveryLocalUri()
    {
        Environment.SetEnvironmentVariable("REMOTE_DEV", "192.168.1.50");

        var options = RunOptions.FromEnvironment();

        Assert.Equal("192.168.1.50:50051", options.DdaUri);
        Assert.Equal("192.168.1.50:50053", options.PlatformUri);
        Assert.Equal("192.168.1.50:50054", options.ModbusUri);
    }

    [Fact]
    public void RemoteDevRewritesLoopbackLiteralsAsWellAsLocalhost()
    {
        Environment.SetEnvironmentVariable("DDA_URI", "127.0.0.1:50051");
        Environment.SetEnvironmentVariable("REMOTE_DEV", "remote-host");

        Assert.Equal("remote-host:50051", RunOptions.FromEnvironment().DdaUri);
    }

    [Fact]
    public void RemoteDevIsAppliedAfterTheOtherUrisResolve()
    {
        // Order matters: a flag-supplied URI must still be rewritten, or
        // --remote-dev silently does nothing for the one URI you overrode.
        var options = RunOptions.FromEnvironment(
            ["--dda-uri", "localhost:60051", "--remote-dev", "10.1.1.1"]);

        Assert.Equal("10.1.1.1:60051", options.DdaUri);
    }

    [Fact]
    public void AMalformedHealthcheckPortKeepsTheDefault()
    {
        // A bad port should not take the app down before it starts; the default
        // endpoint is more useful than a crash.
        Environment.SetEnvironmentVariable("HEALTHCHECK_PORT", "not-a-port");
        Assert.Equal(49200, RunOptions.FromEnvironment().HealthcheckPort);
    }

    [Fact]
    public void DebugIsOnlySetByTheExactValueOne()
    {
        Environment.SetEnvironmentVariable("DEBUG", "0");
        Assert.False(RunOptions.FromEnvironment().Debug);

        Environment.SetEnvironmentVariable("DEBUG", "true");
        Assert.False(RunOptions.FromEnvironment().Debug);

        // ...but the flag always works.
        Assert.True(RunOptions.FromEnvironment(["--debug"]).Debug);
    }

    [Fact]
    public void TheWellKnownChannelNamesAreThePydooverOnes()
    {
        Assert.Equal("deployment_config", DooverChannels.DeploymentConfig);
        Assert.Equal("tag_values", DooverChannels.TagValues);
        Assert.Equal("ui_state", DooverChannels.UiState);
        Assert.Equal("ui_cmds", DooverChannels.UiCmds);
        Assert.Equal("dv-ui-sub", DooverChannels.UiSub);
        Assert.Equal("dv-rpc", DooverChannels.Rpc);
        Assert.Equal("notifications", DooverChannels.Notifications);
    }
}
