using System.Text;
using System.Text.Json;
using FlowOrchestrator.Core.Serialization;

namespace FlowOrchestrator.Core.Tests.Serialization;

/// <summary><see cref="JsonHalves"/>: what is left of an emoji that a sender has cut is replaced, and nothing else.</summary>
public sealed class JsonHalvesTests
{
    [Theory]
    [InlineData("""{"a":"cut \ud83d"}""", """{"a":"cut \ufffd"}""")]
    [InlineData("""{"a":"\uDE80 at the start"}""", """{"a":"\ufffd at the start"}""")]
    [InlineData("""{"\ud83d":1,"b":2}""", """{"\ufffd":1,"b":2}""")]
    [InlineData("""["\ude80\ud83d"]""", """["\ufffd\ufffd"]""")]
    [InlineData("""["\ud83d\ud83d\ude80"]""", """["\ufffd\ud83d\ude80"]""")]
    [InlineData("""["\ud83dx\ude80"]""", """["\ufffdx\ufffd"]""")]
    [InlineData("""["\ud83d\n"]""", """["\ufffd\n"]""")]
    [InlineData("\"\\ud83d\"", "\"\\ufffd\"")]
    public void Halves_AreReplaced(string json, string expected)
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(json);
        var element = JsonDocument.Parse(json).RootElement;

        // Act
        var copy = JsonHalves.Clean(bytes);
        var cleaned = JsonHalves.Clean(element);
        var original = Encoding.UTF8.GetString(bytes);
        var isReplaced = JsonHalves.Replace(bytes);

        // Assert
        Assert.True(isReplaced);
        Assert.Equal(json, original);
        Assert.Equal((expected, expected, expected), (Encoding.UTF8.GetString(copy), Encoding.UTF8.GetString(bytes), cleaned.GetRawText()));
    }

    [Theory]
    [InlineData("""{"a":"whole \ud83d\ude80 \uD83D\uDE80"}""")]
    [InlineData("""{"a":"no escape \\ud83d"}""")]
    [InlineData("""{"a":"\\\\ud83d \u00e9 \"\\"}""")]
    [InlineData("""{"a":[1,true,null,"plain"]}""")]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void Everything_Else_StaysTheSame(string json)
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(json);
        var element = JsonDocument.Parse(json).RootElement;

        // Act
        var copy = JsonHalves.Clean(bytes);
        var isReplaced = JsonHalves.Replace(bytes);

        // Assert
        Assert.False(isReplaced);
        Assert.Same(bytes, copy);
        Assert.Equal(json, Encoding.UTF8.GetString(bytes));
        Assert.Equal(json, JsonHalves.Clean(element).GetRawText());
    }

    [Theory]
    [InlineData("\\")]
    [InlineData("\"\\u")]
    [InlineData("\"\\ud8")]
    [InlineData("\"\\ud83d")]
    [InlineData("\"\\ud83d\\")]
    [InlineData("\"\\uzzzz\\u")]
    public void TextThatIsNoJson_DoesNotThrow(string text)
    {
        // Arrange - the bytes are looked at before they are parsed.
        var bytes = Encoding.UTF8.GetBytes(text);

        // Act
        var exception = Record.Exception(() => JsonHalves.Replace(bytes));

        // Assert
        Assert.Null(exception);
    }

    [Fact]
    public void CleanedElement_CanBeRead()
    {
        // Arrange - reading either of them throws before.
        var element = JsonDocument.Parse("""{"\ud83d\ud83d\ud83d":1,"status":"\ud83d"}""").RootElement;

        // Act
        var cleaned = JsonHalves.Clean(element);

        // Assert
        Assert.Equal("\uFFFD", cleaned.GetProperty("status").GetString());
        Assert.False(cleaned.TryGetProperty("runTimeoutSeconds", out _));
    }
}
