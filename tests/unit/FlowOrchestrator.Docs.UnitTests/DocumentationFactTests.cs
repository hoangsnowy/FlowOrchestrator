using System.Reflection;
using System.Text.RegularExpressions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Observability;
using FlowOrchestrator.Dashboard;
using FlowOrchestrator.Dashboard.Webhooks;
using FlowOrchestrator.Dashboard.Webhooks.RateLimit;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.ServiceBus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Docs.Tests;

/// <summary>Facts that the documentation states and that go out of date without a word: event ids, metrics, endpoints, options, webhook inputs and links.</summary>
public sealed partial class DocumentationFactTests
{
    private const string Observability = "docs/articles/observability.md";

    [Fact]
    public void EventIds_AreThoseThatTheCodeLogs()
    {
        // Arrange
        var logged = LoggedId().Matches(Documentation.AllSource).Select(m => m.Groups["id"].Value).ToHashSet();
        var listed = ListedId().Matches(Documentation.Pages[Observability]).ToDictionary(m => m.Groups["id"].Value, m => m.Groups["note"].Value);

        // Act
        var notListed = logged.Where(id => !listed.ContainsKey(id)).Order();
        var notLogged = listed.Where(l => !logged.Contains(l.Key) && !l.Value.Contains("reserved", StringComparison.OrdinalIgnoreCase)).Select(l => l.Key).Order();

        // Assert - an id that nothing logs is marked "reserved" in the list.
        Assert.True(logged.Count > 50, $"Only {logged.Count} event ids were found in the source.");
        Assert.Empty(notListed);
        Assert.Empty(notLogged);
    }

    [Fact]
    public void Metrics_AreThoseThatTheCodeHas()
    {
        // Arrange
        var created = CreatedMetric().Matches(Documentation.AllSource).Select(m => m.Groups[1].Value).ToHashSet();

        // Act
        var notDocumented = created.Where(m => !Documentation.Pages[Observability].Contains(m, StringComparison.Ordinal));
        var unknown = Documentation.Pages.SelectMany(p => NamedMetric().Matches(p.Value).Select(m => (p.Key, Name: m.Groups[1].Value))).Where(m => !created.Contains(m.Name) && !created.Contains(TotalSuffix().Replace(m.Name, ""))).Distinct();

        // Assert
        Assert.True(created.Count > 10, $"Only {created.Count} metrics were found in the source.");
        Assert.Empty(notDocumented);
        Assert.Empty(unknown);
    }

    [Fact]
    public async Task Endpoints_AreThoseOfTheDashboard()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
        });
        builder.Services.AddFlowDashboard(o => o.AllowAnonymousOperators = true);
        await using var app = builder.Build();
        app.MapFlowDashboard("/flows");

        // Act
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(method => Normalise($"{method} /{e.RoutePattern.RawText!.Trim('/')}")))
            .Where(e => e.Contains("/api/", StringComparison.Ordinal))
            .ToHashSet();
        var listed = ListedEndpoint().Matches(Documentation.Pages["docs/articles/dashboard.md"]).Select(m => Normalise($"{m.Groups["method"].Value} {m.Groups["path"].Value}")).Where(e => e.Contains("/api/", StringComparison.Ordinal)).ToHashSet();

        // Assert
        Assert.True(mapped.Count > 20, $"Only {mapped.Count} endpoints are mapped.");
        Assert.Empty(mapped.Except(listed).Order());
        Assert.Empty(listed.Except(mapped).Order());
    }

    // The name of a route value is a detail: {id} and {runId} are the same endpoint.
    private static string Normalise(string endpoint) => RouteValue().Replace(endpoint, "{}");

    [Fact]
    public void Options_AreDocumented()
    {
        // Arrange
        Type[] types =
        [
            typeof(FlowOrchestratorBuilder), typeof(FlowRunControlOptions), typeof(FlowRetentionOptions), typeof(FlowObservabilityOptions), typeof(FlowSchedulerOptions), typeof(FlowServerOptions), typeof(FlowSignalOptions),
            typeof(ManifestPinningOptions), typeof(RunSearchIndexOptions), typeof(FlowDashboardOptions), typeof(FlowDashboardAuthorizationOptions), typeof(WebhookSecurityOptions), typeof(WebhookRateLimitOptions),
            typeof(ServiceBusRuntimeOptions), typeof(FlowOrchestratorOpenTelemetryOptions),
        ];

        // Act
        var missing = types.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(p => p.GetCustomAttribute<ObsoleteAttribute>() is null).Select(p => (Type: t.Name, p.Name)))
            .Where(p => !Regex.IsMatch(Documentation.AllPages, $@"\b{p.Name}\b"))
            .Select(p => $"{p.Type}.{p.Name}");

        // Assert
        Assert.Empty(missing);
    }

    [Fact]
    public void WebhookInputs_AreThoseThatTheCodeReads()
    {
        // Arrange
        var read = Regex.Matches(Documentation.AllSource, "(?<!name=)\"(webhook[A-Z]\\w+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        var named = Regex.Matches(Documentation.AllPages, @"\bwebhook[A-Z]\w+").Select(m => m.Value).ToHashSet();

        // Act
        var notDocumented = read.Except(named).Order();
        var unknown = named.Where(n => !Documentation.AllSource.Contains(n, StringComparison.Ordinal)).Order();

        // Assert
        Assert.True(read.Count > 10, $"Only {read.Count} inputs were found in the source.");
        Assert.Empty(notDocumented);
        Assert.Empty(unknown);
    }

    [Fact]
    public void Links_LeadSomewhere()
    {
        // Arrange
        var links = Documentation.Pages.SelectMany(p =>
        {
            var text = Documentation.WithoutFences(p.Value);
            return RelativeLink().Matches(text).Select(m => (Page: p.Key, Line: Documentation.LineOf(text, m.Index), Target: m.Groups[1].Value));
        }).ToList();

        // Act
        var broken = links.Where(l => !Resolves(l.Page, l.Target)).Select(l => $"{l.Page}:{l.Line}: {l.Target}");

        // Assert
        Assert.True(links.Count > 50, $"Only {links.Count} links were found.");
        Assert.Empty(broken);
    }

    private static bool Resolves(string page, string target)
    {
        var parts = target.Split('#', 2);
        var file = parts[0].Length == 0 ? Path.Combine(Documentation.Root, page) : Path.Combine(Documentation.Root, Path.GetDirectoryName(page)!, Uri.UnescapeDataString(parts[0]));
        if (!File.Exists(file) && !Directory.Exists(file))
        {
            return false;
        }

        return parts.Length == 1 || !file.EndsWith(".md", StringComparison.Ordinal) || Anchors(File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal)).Contains(parts[1].ToLowerInvariant());
    }

    // As GitHub and DocFX make them: lower case, only letters, digits, "_", "-" and spaces, and each space is a "-". The second heading of the same name gets "-1".
    private static HashSet<string> Anchors(string text)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match heading in Heading().Matches(Documentation.WithoutFences(text)))
        {
            var name = LinkText().Replace(heading.Groups[1].Value, "$1").Replace("`", "", StringComparison.Ordinal).ToLowerInvariant();
            var anchor = string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-' or ' ')).Replace(' ', '-');
            for (var (unique, i) = (anchor, 1); !anchors.Add(unique); i++)
            {
                unique = $"{anchor}-{i}";
            }
        }

        return anchors;
    }

    [GeneratedRegex(@"EventId(\s*=\s*|\()(?<id>\d{4})", RegexOptions.ExplicitCapture)]
    private static partial Regex LoggedId();

    [GeneratedRegex(@"^\s*[\w.]+\s*=\s*(?<id>\d{4})\s*(?<note>//.*)?$", RegexOptions.Multiline)]
    private static partial Regex ListedId();

    [GeneratedRegex("""Create\w+<\w+>\(\s*"([a-z_]+)["]""")]
    private static partial Regex CreatedMetric();

    [GeneratedRegex(@"`((?:flow|webhook)_[a-z_]+(?:_total|_ms|_bytes|_seconds))(?=[`{])")]
    private static partial Regex NamedMetric();

    // Prometheus adds it to the name of a counter.
    [GeneratedRegex("_total$")]
    private static partial Regex TotalSuffix();

    [GeneratedRegex(@"^\|\s*`?(?<method>GET|POST|PUT|DELETE|PATCH)`?\s*\|\s*`(?<path>/[^`?]*)", RegexOptions.Multiline)]
    private static partial Regex ListedEndpoint();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteValue();

    [GeneratedRegex(@"\]\((?!https?:|mailto:)([^)\s]+)\)")]
    private static partial Regex RelativeLink();

    [GeneratedRegex(@"^#{1,6}\s+(.*?)\s*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkText();
}
