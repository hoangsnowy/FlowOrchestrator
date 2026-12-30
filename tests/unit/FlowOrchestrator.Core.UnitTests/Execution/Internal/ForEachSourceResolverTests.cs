using System.Globalization;
using System.Text.Json;
using FlowOrchestrator.Core.Execution.Internal;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>
/// Locks the boundary behaviours of <see cref="ForEachSourceResolver"/> that the
/// canonical <c>TriggerExpressionResolver</c> does NOT yet share — specifically the
/// header-bracket length guard. These tests document why the local copy still exists
/// and protect against accidental unification regressions.
/// </summary>
public class ForEachSourceResolverTests
{
    [Fact]
    public void Resolve_LiteralCollection_ReturnsValueUnchanged()
    {
        // Arrange
        var literal = new[] { 1, 2, 3 };

        // Act
        var resolved = ForEachSourceResolver.Resolve(literal, triggerData: null, triggerHeaders: null);

        // Assert
        Assert.Same(literal, resolved);
    }

    [Fact]
    public void Resolve_TriggerBodyExpression_ReturnsTriggerData()
    {
        // Arrange
        var triggerData = new[] { "a", "b" };

        // Act
        var resolved = ForEachSourceResolver.Resolve("@triggerBody()", triggerData, triggerHeaders: null);

        // Assert
        Assert.Same(triggerData, resolved);
    }

    [Fact]
    public void Resolve_NonExpressionString_ReturnsStringUnchanged()
    {
        // Arrange
        const string literal = "not an expression";

        // Act
        var resolved = ForEachSourceResolver.Resolve(literal, triggerData: null, triggerHeaders: null);

        // Assert
        Assert.Equal(literal, resolved);
    }

    [Fact]
    public void Resolve_HeaderExpressionWithLengthThreeBrackets_DoesNotThrow()
    {
        // Arrange — `@triggerHeaders()[']` has remainder length 3; the canonical resolver
        // would throw on `[2..^2]`. The local guard at `Length >= 4` is the documented
        // divergence and the reason this resolver is not yet unified upstream.
        var headers = new Dictionary<string, string> { ["X-Test"] = "value" };

        // Act + Assert
        var resolved = ForEachSourceResolver.Resolve("@triggerHeaders()[']", triggerData: null, headers);
        Assert.Equal("@triggerHeaders()[']", resolved);
    }

    [Fact]
    public void Resolve_HeaderExpressionWithSingleQuotedKey_ReturnsHeaderValue()
    {
        // Arrange
        var headers = new Dictionary<string, string> { ["X-Custom"] = "matched" };

        // Act
        var resolved = ForEachSourceResolver.Resolve("@triggerHeaders()['X-Custom']", triggerData: null, headers);

        // Assert
        Assert.Equal(["matched"], ForEachSourceResolver.ToItemList(resolved));
    }

    [Fact]
    public void ToItemList_NullSource_ReturnsEmpty()
    {
        // Arrange + Act
        var items = ForEachSourceResolver.ToItemList(null);

        // Assert
        Assert.Empty(items);
    }

    [Fact]
    public void ToItemList_JsonArray_ReturnsClonedItems()
    {
        // Arrange
        using var doc = JsonDocument.Parse("[1, 2, 3]");
        var element = doc.RootElement;

        // Act
        var items = ForEachSourceResolver.ToItemList(element);

        // Assert
        Assert.Equal(3, items.Count);
    }

    [Fact]
    public void ToItemList_StringSource_ReturnsEmpty()
    {
        // Arrange — string is IEnumerable but excluded by `not string` guard so a literal
        // string is not iterated character-by-character.
        const string source = "abc";

        // Act
        var items = ForEachSourceResolver.ToItemList(source);

        // Assert
        Assert.Empty(items);
    }

    [Fact]
    public void ToItemList_NumbersDoubleWouldRound_KeepEveryDigit()
    {
        // Arrange — an id beyond long.MaxValue and an amount with more digits than double can hold.
        using var doc = JsonDocument.Parse("""[12345678901234567890, 12345678901234567.89, {"amount": 98765432109876543.21}]""");

        // Act
        var items = ForEachSourceResolver.ToItemList(doc.RootElement);

        // Assert
        Assert.Equal(12345678901234567890m, Assert.IsType<decimal>(items[0]));
        Assert.Equal(12345678901234567.89m, Assert.IsType<decimal>(items[1]));
        var nested = Assert.IsType<Dictionary<string, object?>>(items[2]);
        Assert.Equal(98765432109876543.21m, Assert.IsType<decimal>(nested["amount"]));
    }

    [Fact]
    public void TryGetItemAt_NumberDoubleWouldRound_MatchesToItemList()
    {
        // Arrange — later loop children are given their item through this path, not through ToItemList.
        using var doc = JsonDocument.Parse("[12345678901234567890]");

        // Act
        var found = ForEachSourceResolver.TryGetItemAt(doc.RootElement, 0, out var item);

        // Assert
        Assert.True(found);
        Assert.Equal(12345678901234567890m, Assert.IsType<decimal>(item));
    }

    [Fact]
    public void ToItemList_OrdinaryNumbers_KeepLongAndDouble()
    {
        // Arrange — only values that double would round may change type.
        using var doc = JsonDocument.Parse("[1, 1.5, 0.30000000000000004, 1e-300]");

        // Act
        var items = ForEachSourceResolver.ToItemList(doc.RootElement);

        // Assert
        Assert.Equal(1L, Assert.IsType<long>(items[0]));
        Assert.Equal(1.5, Assert.IsType<double>(items[1]));
        Assert.Equal(0.1 + 0.2, Assert.IsType<double>(items[2]));
        Assert.Equal(1e-300, Assert.IsType<double>(items[3]));
    }

    [Fact]
    public void ToItemList_ItemRepeatingAPropertyName_KeepsTheLastValue()
    {
        // Arrange — legal JSON that used to throw here and fail the whole loop.
        using var doc = JsonDocument.Parse("""[{"id": 1, "id": 2}]""");

        // Act
        var items = ForEachSourceResolver.ToItemList(doc.RootElement);

        // Assert
        var item = Assert.IsType<Dictionary<string, object?>>(Assert.Single(items));
        Assert.Equal(2L, item["id"]);
    }

    [Theory]
    [InlineData("12345678901234.5", false)]    // 16 characters, 15 digits: the longest text that skips the check
    [InlineData("-1234567890123.4", false)]
    [InlineData("1.2345678901e-20", false)]
    [InlineData("123456789012345.6", false)]   // 17 characters: checked, and double still holds it
    [InlineData("1234567890123456.7", true)]   // 17 digits: double would read ...456.75 and print ...456.8
    [InlineData("12345678901234567.8", true)]
    [InlineData("-12345678901234567.8", true)]
    [InlineData("0.12345678901234567891", true)]
    public void ToItemList_NumberAroundTheDigitLimit_IsNeverRounded(string number, bool needsDecimal)
    {
        // Arrange
        using var doc = JsonDocument.Parse($"[{number}]");

        // Act
        var item = Assert.Single(ForEachSourceResolver.ToItemList(doc.RootElement));

        // Assert
        Assert.Equal(needsDecimal ? typeof(decimal) : typeof(double), item!.GetType());
        var exact = decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
        var text = Convert.ToString(item, CultureInfo.InvariantCulture)!;
        Assert.Equal(exact, decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("A1, A2 ,,A3", "A1|A2|A3")]
    [InlineData(""" ["A1","A2"]""", "A1|A2")]
    [InlineData("[1,2]", "1|2")]
    [InlineData(" ", "")]
    [InlineData("[]", "")]
    public void Header_GivesTheSameItems_AsAListAndOneByOne(string header, string expected)
    {
        // Arrange
        var source = ForEachSourceResolver.Resolve("@triggerHeaders()['X']", null, new Dictionary<string, string> { ["X"] = header });

        // Act
        var all = ForEachSourceResolver.ToItemList(source);
        var each = Enumerable.Range(0, all.Count).Select(i => ForEachSourceResolver.TryGetItemAt(source, i, out var item) ? item : "none");

        // Assert
        Assert.Null(ForEachSourceResolver.DescribeIfNotAList(source));
        Assert.Equal(expected, string.Join("|", all));
        Assert.Equal(all, each);
        Assert.False(ForEachSourceResolver.TryGetItemAt(source, all.Count, out _));
    }

    [Theory]
    [InlineData("""{"id":1,"n":2}""")]
    [InlineData("\"Smith, John\", \"Doe\"")]
    [InlineData("[1,2],[3]")]
    [InlineData("[A1], [A2]")]
    public void Header_WhoseCommasMayBelongToAValue_IsNoList(string header)
    {
        // Arrange - the loop would run on pieces such as {"id":1 and "n":2}.
        var source = ForEachSourceResolver.Resolve("@triggerHeaders()['X']", null, new Dictionary<string, string> { ["X"] = header });

        // Act
        var kind = ForEachSourceResolver.DescribeIfNotAList(source);

        // Assert
        Assert.Equal("a text", kind);
    }

    [Fact]
    public void ItemOfAHeader_IsReadWithoutTheOthers()
    {
        // Arrange - each of 3,000 iterations asks for its item. All items together are some 100 KB.
        var source = ForEachSourceResolver.Resolve("@triggerHeaders()['X']", null, new Dictionary<string, string> { ["X"] = string.Join(',', Enumerable.Range(1000, 3000)) });
        ForEachSourceResolver.TryGetItemAt(source, 1, out _);

        // Act
        var before = GC.GetAllocatedBytesForCurrentThread();
        ForEachSourceResolver.TryGetItemAt(source, 2999, out var item);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.Equal("3999", item);
        Assert.InRange(allocated, 0, 500);
    }
}
