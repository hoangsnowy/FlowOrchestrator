using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.Dashboard.Security;

namespace FlowOrchestrator.Dashboard.UnitTests.Security;

/// <summary>What a caller who may only view reads of a step's error: the type of an exception, and a reason that somebody wrote.</summary>
public sealed class ViewerErrorTextTests
{
    private const string Hidden = "(operators can read the details)";

    private static string Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception ex) when (ReferenceEquals(ex, exception))
        {
            return ex.ToString();
        }
    }

    [Fact]
    public void Exception_IsReducedToItsType()
    {
        // Arrange - what the engine stores for a handler that threw, with an inner exception.
        var stored = Thrown(new InvalidOperationException("token val-1 was refused", new FormatException("val-2")));

        // Act
        var shown = ManifestSecretRedactor.RedactError(stored);

        // Assert
        Assert.Equal($"System.InvalidOperationException {Hidden}", shown);
    }

    [Theory]
    [InlineData("Microsoft.Data.SqlClient.SqlException (0x80131904): Login failed for user 'sa'.", "Microsoft.Data.SqlClient.SqlException")]
    [InlineData("Shop.Orders+DeclinedException: card 4111", "Shop.Orders+DeclinedException")]
    [InlineData("TimeoutException", "TimeoutException")]
    [InlineData("  \r\nSystem.FormatException: 'val-1'", "System.FormatException")]
    [InlineData("db.internal:5432 refused the connection\r\n   at Shop.Pay()", "Exception")]
    [InlineData("Payment failed: System.FormatException: 'val-1'\n   at Shop.Pay()", "Exception")]
    public void ExceptionText_InOtherShapes_ShowsAtMostATypeName(string stored, string type)
    {
        // Arrange

        // Act
        var shown = ManifestSecretRedactor.RedactError(stored);

        // Assert
        Assert.Equal($"{type} {Hidden}", shown);
    }

    [Theory]
    [InlineData("Violation of CHECK constraint, value (ann@shop.example), host db-7.internal")]
    [InlineData("see the log for its answer.")]
    public void RefusalOfTheStorage_IsShownWithoutWhatItSaid(string answer)
    {
        // Arrange - as FlowOrchestratorEngine writes it.
        const string start = "The storage refused the result of the step, which had ended as Succeeded:";

        // Act
        var shown = ManifestSecretRedactor.RedactError($"{start} {answer}");
        var inAClause = ManifestSecretRedactor.RedactError($"When clause '@steps('a').error == 'x'' evaluated to false ('{start} {answer}' == 'x').");

        // Assert
        Assert.Equal($"{start} {Hidden}", shown);
        Assert.Equal($"When clause evaluated to false {Hidden}", inAClause);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Card declined by the bank.")]
    [InlineData("Signal 'approve' not received within 30s.")]
    [InlineData("Prerequisites not met.")]
    public void Reason_IsShownAsWritten(string? stored)
    {
        // Arrange

        // Act
        var shown = ManifestSecretRedactor.RedactError(stored);

        // Assert
        Assert.Equal(stored, shown);
    }

    [Theory]
    [InlineData("The API key 'val-1' has expired.")]
    [InlineData("Refused: client_secret=val-1")]
    public void Reason_ThatSpeaksOfASecret_IsMasked(string stored)
    {
        // Arrange

        // Act
        var shown = ManifestSecretRedactor.RedactError(stored);

        // Assert
        Assert.Equal(ManifestSecretRedactor.Mask, shown);
    }

    [Theory]
    [InlineData("""{"body":"{\"apiKey\":\"val-1\",\"id\":7}"}""")]
    [InlineData("""{"body":"{\"inner\":\"{\\\"apiKey\\\":\\\"val-1\\\"}\"}"}""")]
    [InlineData("""["{\"apiKey\":\"val-1\"}"]""")]
    [InlineData("\"{\\\"apiKey\\\":\\\"val-1\\\"}\"")]
    [InlineData("""{"body":"{\"apiKey\":\"val-1\""}""")]
    [InlineData("""{"body":"{\u0022api\u005cu004bey\u0022:\u0022val-1\u0022}"}""")]
    public void JsonInAString_IsMasked_AtEveryDepth(string json)
    {
        // Arrange - the last but one is cut off, and cannot be read; the last one spells the name with an escape.

        // Act
        var shown = ManifestSecretRedactor.RedactJson(json);

        // Assert
        Assert.NotNull(shown);
        Assert.DoesNotContain("val-1", shown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"body":"{\"id\":7}","note":"[ok] done"}""")]
    [InlineData("""{"body":"plain text with a token in it"}""")]
    public void TextWithoutSecretNamesInsideJson_StaysAsItIs(string json)
    {
        // Arrange

        // Act
        var shown = ManifestSecretRedactor.RedactJson(json);

        // Assert
        Assert.Contains("body", shown, StringComparison.Ordinal);
        Assert.DoesNotContain(ManifestSecretRedactor.Mask, shown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@steps('login').output == null", """{"access_token":"val-1"} == null""")]
    [InlineData("@triggerBody()?.customer == null", """{"name":"x","\\u0061piKey":"val-1"} == null""")]
    [InlineData("@steps('pay').error == 'card_declined'", "'System.FormatException: val-1\n   at Shop.Pay()' == 'card_declined'")]
    [InlineData("@steps('pay').error == 'card_declined'", "'TimeoutException: host val-1' == 'card_declined'")]
    [InlineData("@steps('db').error == null", "'Microsoft.Data.SqlClient.SqlException (0x80131904): val-1' == null")]
    public void WhenTrace_AndTheSkipReasonMadeFromIt_HideValuesThatAreHiddenElsewhere(string expression, string resolved)
    {
        // Arrange - what the engine stores for a step whose clause is false. The clause names nothing secret; its values do.
        var trace = System.Text.Json.JsonSerializer.Serialize(new { expression, resolved, result = false });
        var reason = $"When clause '{expression}' evaluated to false ({resolved}).";

        // Act
        var shownTrace = ManifestSecretRedactor.RedactEvaluationTrace(trace);
        var shownReason = ManifestSecretRedactor.RedactError(reason);

        // Assert - the clause itself comes from the manifest, which a viewer can read.
        Assert.DoesNotContain("val-1", shownTrace, StringComparison.Ordinal);
        Assert.Contains(ManifestSecretRedactor.Mask, shownTrace, StringComparison.Ordinal);
        Assert.Equal($"When clause evaluated to false {Hidden}", shownReason);
    }

    [Fact]
    public void WhenTrace_AndSkipReason_WithOrdinaryValues_StayReadable()
    {
        // Arrange
        const string reason = "When clause '@triggerBody().amount > 1000' evaluated to false (500 > 1000).";
        const string trace = """{"expression":"@triggerBody().amount > 1000","resolved":"500 > 1000","result":false}""";

        // Act
        var shown = (ManifestSecretRedactor.RedactError(reason), ManifestSecretRedactor.RedactEvaluationTrace(trace));

        // Assert
        Assert.Equal((reason, trace), shown);
    }

    [Fact]
    public void InputsThatCannotBeRead_HideTheMessageOfTheConverter()
    {
        // Arrange - the engine writes this reason, and the end of it is the message of an exception.
        const string stored = "Failed to deserialize inputs for step 'pay' (type 'Pay') to 'Shop.PayInput': 'val-1' is not a currency.";

        // Act
        var shown = ManifestSecretRedactor.RedactError(stored);

        // Assert
        Assert.Equal($"Failed to deserialize inputs for step 'pay' (type 'Pay') to 'Shop.PayInput' {Hidden}", shown);
    }

    [Theory]
    [InlineData("""{"log":"HTTP 200: {\"access_token\":\"val-1\"}"}""")]
    [InlineData("""{"log":"\ufeff{\"access_token\":\"val-1\"}"}""")]
    public void JsonBehindOtherText_IsMaskedAsAWhole(string json)
    {
        // Arrange

        // Act
        var shown = ManifestSecretRedactor.RedactJson(json);

        // Assert
        Assert.Equal($$"""{"log":"{{ManifestSecretRedactor.Mask}}"}""", shown);
    }

    [Fact]
    public void ErrorOfInputsThatCannotBeRead_IsHiddenInAWhenClause_AsOnItsStep()
    {
        // Arrange - the converter of a type can put the value into its message, and "@steps('pay').error" reads the whole reason.
        const string error = "Failed to deserialize inputs for step 'pay' (type 'Pay') to 'Shop.PayInput': 'val-1' is not a currency.";
        var trace = System.Text.Json.JsonSerializer.Serialize(new { expression = "@steps('pay').error == null", resolved = $"{error} == null", result = false });

        // Act
        string?[] shown = [ManifestSecretRedactor.RedactError(error), ManifestSecretRedactor.RedactError($"When clause '@steps('pay').error == null' evaluated to false ({error} == null)."), ManifestSecretRedactor.RedactEvaluationTrace(trace)];

        // Assert
        Assert.All(shown, text => Assert.DoesNotContain("val-1", text, StringComparison.Ordinal));
    }

    [Fact]
    public void HeaderThatHoldsJson_IsMaskedLikeJson()
    {
        // Arrange - a proxy for sign-in passes on what it knows of the user.
        var headers = new Dictionary<string, string>
        {
            ["X-Userinfo"] = """{"name":"Ann","access_token":"val-1"}""",
            ["X-Cut-Off"] = """{"access_token":"val-1""",
            ["User-Agent"] = "curl/8.0 (token-less)",
        };

        // Act
        var shown = ManifestSecretRedactor.MaskHeaders(headers)!;

        // Assert
        Assert.All(shown.Values, value => Assert.DoesNotContain("val-1", value, StringComparison.Ordinal));
        Assert.Contains("Ann", shown["X-Userinfo"], StringComparison.Ordinal);
        Assert.Equal(headers["User-Agent"], shown["User-Agent"]);
    }
}
