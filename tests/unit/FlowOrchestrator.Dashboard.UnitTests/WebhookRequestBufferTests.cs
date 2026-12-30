using System.Text;
using System.Text.Json;
using FlowOrchestrator.Dashboard.Webhooks;
using Microsoft.AspNetCore.Http;

namespace FlowOrchestrator.Dashboard.Tests;

/// <summary>What the webhook endpoint makes of a body that JSON allows and .NET cannot read.</summary>
public sealed class WebhookRequestBufferTests
{
    private static HttpRequest Request(byte[] body)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Request.ContentType = "application/json";
        return context.Request;
    }

    [Fact]
    public async Task Half_an_emoji_is_replaced_in_the_payload_and_not_in_the_signed_bytes()
    {
        // Arrange - a sender that cuts texts. Looking for a property next to such a name threw, and the endpoint answered 500.
        const string sent = """{"\ud83d\ud83d\ud83d":1,"status":"open \ud83d"}""";
        var request = Request(Encoding.UTF8.GetBytes(sent));

        // Act
        var buffered = await WebhookRequestBuffer.ReadAsync(request, 1024);

        // Assert
        var body = Assert.IsType<JsonElement>(buffered.Parsed);
        Assert.Equal("open \uFFFD", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("runTimeoutSeconds", out _));
        Assert.Equal(sent, Encoding.UTF8.GetString(buffered.Bytes));
    }

    [Fact]
    public async Task Bytes_that_are_no_UTF8_are_invalid_JSON()
    {
        // Arrange
        var request = Request([.. """{"a":"""u8, (byte)'"', 0xC3, 0x28, (byte)'"', (byte)'}']);

        // Act
        var buffered = await WebhookRequestBuffer.ReadAsync(request, 1024);

        // Assert
        Assert.Equal(WebhookRequestBuffer.BufferStatus.InvalidJson, buffered.Status);
        Assert.Null(buffered.Parsed);
    }
}
