using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Tests;

/// <summary>
/// The Python-compatible JSON writer. It is the byte-format engine under the
/// config export, the <c>data_json</c> wire encoding and every tag-reference
/// string, so its formatting rules are a contract rather than a style choice.
/// </summary>
public class PythonJsonTests
{
    [Theory]
    // Compact mode is `json.dumps(separators=(',', ':'))`.
    [InlineData("""{"a":1,"b":"x"}""", """{"a": 1, "b": "x"}""")]
    // An empty container stays on one line, indented or not.
    [InlineData("{}", "{}")]
    [InlineData("[]", "[]")]
    // `/` is not escaped, and neither is anything else JSON doesn't require.
    [InlineData("""{"url":"https://a/b?c=1&d=2"}""", """{"url": "https://a/b?c=1&d=2"}""")]
    public void CompactModeMatchesJsonDumps(string expected, string input) =>
        Assert.Equal(expected, PythonJson.Dump(JsonUtil.Parse(input)));

    [Fact]
    public void IndentedModeMatchesJsonDumpsIndentFour()
    {
        var value = new JsonObject
        {
            ["name"] = "app",
            ["nested"] = new JsonObject { ["a"] = 1 },
            ["list"] = new JsonArray(1, 2),
            ["empty_object"] = new JsonObject(),
            ["empty_list"] = new JsonArray(),
        };

        // Four-space indent, `": "` after a key, `,` before the newline, and no
        // trailing newline — exactly what `json.dumps(indent=4)` produces.
        Assert.Equal(
            """
            {
                "name": "app",
                "nested": {
                    "a": 1
                },
                "list": [
                    1,
                    2
                ],
                "empty_object": {},
                "empty_list": []
            }
            """.ReplaceLineEndings("\n").TrimEnd('\n'),
            PythonJson.Dump(value, indent: 4));
    }

    [Theory]
    // A float keeps its point: this is the difference between a JSON-Schema
    // `number` default and an `integer` one.
    [InlineData(4.0, "4.0")]
    [InlineData(0.0, "0.0")]
    [InlineData(-0.5, "-0.5")]
    [InlineData(0.1, "0.1")]
    [InlineData(100000.0, "100000.0")]
    // Python switches to an exponent above 1e16 and below 1e-4, signing and
    // padding the exponent to two digits.
    [InlineData(1e16, "1e+16")]
    [InlineData(1e-5, "1e-05")]
    [InlineData(1.5e30, "1.5e+30")]
    public void FloatsPrintAsPythonRepr(double value, string expected) =>
        Assert.Equal(expected, PythonJson.PythonFloat(value));

    [Fact]
    public void IntegersAndFloatsStayDistinctThroughANode()
    {
        // Both spellings of "four" survive to the output, which is what makes an
        // exported schema match pydoover's.
        Assert.Equal("4", PythonJson.Dump(JsonUtil.Number(4L)));
        Assert.Equal("4.0", PythonJson.Dump(JsonUtil.Number(4.0)));

        // Including when the node came from a boxed CLR value rather than text.
        Assert.Equal("4.0", PythonJson.Dump(JsonUtil.FromClr(4.0)));
        Assert.Equal("4", PythonJson.Dump(JsonUtil.FromClr(4)));

        // And when it was parsed from a document.
        Assert.Equal("""{"a":4.0,"b":4}""", PythonJson.Dump(JsonUtil.Parse("""{"a": 4.0, "b": 4}""")));
    }

    [Fact]
    public void StringsEscapeLikeEnsureAscii()
    {
        var value = new JsonObject
        {
            ["quote"] = "say \"hi\"",
            ["backslash"] = @"a\b",
            ["control"] = "line\nbreak\ttab",
            ["unicode"] = "\u00b0C \u2014 \u00b15",
        };

        // ensure_ascii=True: everything above US-ASCII becomes \uXXXX, the control
        // characters take their short escapes, and `/` is left alone.
        Assert.Equal(
            """
            {"quote":"say \"hi\"","backslash":"a\\b","control":"line\nbreak\ttab","unicode":"\u00b0C \u2014 \u00b15"}
            """.ReplaceLineEndings("\n").TrimEnd('\n'),
            PythonJson.Dump(value));
    }

    [Fact]
    public void AstralCodePointsBecomeASurrogatePair()
    {
        // Python writes an astral code point as the two \u escapes of its
        // surrogate pair, which is what a UTF-16 string already holds.
        Assert.Equal(
            "\"\\ud83d\\udca7\"",
            PythonJson.Dump(JsonValue.Create("\U0001F4A7")));
    }

    [Fact]
    public void NullAndBooleansUseJsonSpelling()
    {
        Assert.Equal("null", PythonJson.Dump(null));
        Assert.Equal("""{"a":null,"b":true,"c":false}""", PythonJson.Dump(new JsonObject
        {
            ["a"] = null,
            ["b"] = true,
            ["c"] = false,
        }));
    }

    /// <summary>
    /// A differential check against real CPython <c>repr</c> over the whole
    /// exponent range, including random bit patterns.
    /// <para>
    /// The fixture carries each value as its IEEE-754 bits, so the comparison is
    /// against the exact double Python printed rather than one a decimal literal
    /// happened to round to. This is the test that catches a formatting rule that
    /// was guessed instead of ported — the scientific-notation threshold differs
    /// between .NET and Python, and nothing narrower would have shown it.
    /// </para>
    /// </summary>
    [Fact]
    public void FloatReprMatchesCPythonAcrossTheExponentRange()
    {
        var cases = Fixture.LoadCompatArray("float_reprs.json");
        Assert.True(cases.Count >= 500, $"fixture corpus unexpectedly small: {cases.Count}");

        foreach (var entry in cases)
        {
            var bits = JsonUtil.AsId(JsonUtil.Get(entry, "bits"))!.Value;
            var expected = JsonUtil.GetString(entry, "repr")!;
            var value = BitConverter.UInt64BitsToDouble(bits);

            Assert.True(
                expected == PythonJson.PythonFloat(value),
                $"bits {bits:X16}: expected {expected}, got {PythonJson.PythonFloat(value)}");
        }
    }
}
