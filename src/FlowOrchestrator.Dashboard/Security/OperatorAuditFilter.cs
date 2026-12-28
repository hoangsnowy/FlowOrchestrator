using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Dashboard.Security;

/// <summary>
/// Logs who has changed what through the dashboard or its API: one line (EventId 4111) for each <c>POST</c>, <c>PUT</c>, <c>PATCH</c> and <c>DELETE</c> that got past
/// <see cref="DashboardAccessFilter"/>, with its outcome.
/// </summary>
/// <remarks>
/// The path names the flow, run, step, signal or schedule. The body is left out: it can hold payloads. A reading call goes straight on. Webhook deliveries are not part of the dashboard's group
/// and have a log of their own.
/// </remarks>
/// <param name="logger">The logger of the category <c>FlowOrchestrator.Dashboard.Audit</c>; <see langword="null"/> on a host without logging.</param>
internal sealed class OperatorAuditFilter(ILogger? logger) : IEndpointFilter
{
    /// <inheritdoc/>
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        => logger is null || HttpMethods.IsGet(context.HttpContext.Request.Method) || HttpMethods.IsHead(context.HttpContext.Request.Method)
            ? next(context)
            : InvokeAndLogAsync(logger, context, next);

    private static async ValueTask<object?> InvokeAndLogAsync(ILogger logger, EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var outcome = "failed";
        try
        {
            var result = await next(context).ConfigureAwait(false);
            outcome = context.HttpContext.Response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return result;
        }
        finally
        {
            var http = context.HttpContext;
            var access = http.Items[DashboardAccess.ItemKey] as DashboardAccess ?? DashboardAccess.Unprotected;
            DashboardAuthLog.OperatorAction(logger, outcome, OneLine(access.UserName ?? "anonymous").Replace('\'', '_'), access.Method, http.Request.Method, OneLine(http.Request.Path.Value ?? "/"));
        }
    }

    // The path is decoded, and the name comes from a token: neither may start a line of its own in the log, nor send commands to a terminal. The path is last in the line, so that it cannot
    // pretend to be another part of it.
    private static string OneLine(string value)
        => string.Create(value.Length, value, static (line, text) =>
        {
            for (var i = 0; i < line.Length; i++)
            {
                line[i] = char.IsControl(text[i]) || text[i] is '\u2028' or '\u2029' ? '_' : text[i];
            }
        }).Replace('\r', '_').Replace('\n', '_');
}
