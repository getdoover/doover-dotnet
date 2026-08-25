using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// Loads the pydoover-generated compatibility fixtures.
/// <para>
/// These files are produced by running the real pydoover — they are not
/// hand-written expectations — so a test over them checks this library against
/// Python's actual behaviour rather than against someone's reading of it. They
/// are shared verbatim with doover-rs (<c>tests/compat/fixtures/</c>), which is
/// what keeps the three clients on one wire format.
/// </para>
/// </summary>
internal static class Fixture
{
    internal static JsonArray LoadCompatArray(string name) =>
        (JsonArray)Load(Path.Combine("Fixtures", "Compat", name))!;

    internal static JsonNode? Load(string relativePath)
    {
        var path = Path.Combine(AppContext.BaseDirectory, relativePath);
        return JsonUtil.Parse(File.ReadAllText(path));
    }

    internal static string LoadText(string relativePath) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, relativePath));
}
