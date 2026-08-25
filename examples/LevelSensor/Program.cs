using Doover.Docker;

namespace LevelSensor;

/// <summary>
/// The analog level sensor, on the full declarative framework — a faithful port
/// of the Python <c>analog-level-sensor</c> (<c>app_config.py</c> /
/// <c>app_tags.py</c> / <c>app_ui.py</c> / <c>application.py</c>).
/// <para>Export its <c>doover_config.json</c> schemas without connecting to anything:</para>
/// <code>
/// dotnet run --project examples/LevelSensor -- export /tmp/doover_config.json \
///   --app-name analog_level_sensor
/// </code>
/// <para>Run against a live agent:</para>
/// <code>
/// DDA_URI=127.0.0.1:50051 PLT_URI=127.0.0.1:50053 APP_KEY=analog_level_sensor_1 \
///   dotnet run --project examples/LevelSensor -c Release
/// </code>
/// </summary>
internal static class Program
{
    private static Task<int> Main(string[] args) =>
        DooverHost.RunAsync<AnalogLevelSensorApp>(args);
}
