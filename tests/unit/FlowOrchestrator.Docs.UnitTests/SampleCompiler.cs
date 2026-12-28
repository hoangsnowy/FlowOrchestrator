using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FlowOrchestrator.Docs.Tests;

/// <summary>One <c>csharp</c> block of a page.</summary>
/// <param name="Page">The page, as a path from the root of the repository.</param>
/// <param name="Line">The line of the opening fence.</param>
/// <param name="Code">The code.</param>
internal sealed record Sample(string Page, int Line, string Code);

/// <summary>Compiles a sample of the documentation against the packages.</summary>
/// <remarks>
/// A page shows a whole file, some members, some statements, or the entries of an initializer. Each is tried until one compiles. A name that the sample leaves to the reader
/// (<c>OrderService</c>) is no error; a name that looks like one of ours is, and so is a member that a type of ours does not have.
/// </remarks>
internal static partial class SampleCompiler
{
    private const string Usings =
        """
        using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Net.Http; using System.Net.Http.Json; using System.Text; using System.Text.Json; using System.Threading; using System.Threading.Tasks;
        using Microsoft.AspNetCore.Builder; using Microsoft.AspNetCore.Http; using Microsoft.Extensions.Configuration; using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Hosting; using Microsoft.Extensions.Logging;
        using Microsoft.Extensions.DependencyInjection.Extensions; using Microsoft.AspNetCore.Authentication.Cookies; using OpenTelemetry.Trace; using OpenTelemetry.Metrics; using OpenTelemetry.Resources; using OpenTelemetry.Logs; using Hangfire; using Hangfire.PostgreSql;
        using FlowOrchestrator.Core.Abstractions; using FlowOrchestrator.Core.Configuration; using FlowOrchestrator.Core.Execution; using FlowOrchestrator.Core.Storage; using FlowOrchestrator.Core.Observability; using FlowOrchestrator.Core.Notifications;
        using FlowOrchestrator.Core.Diagnostics; using FlowOrchestrator.Dashboard; using FlowOrchestrator.Dashboard.Webhooks; using FlowOrchestrator.Dashboard.Webhooks.Signature; using FlowOrchestrator.Hangfire; using FlowOrchestrator.InMemory;
        using FlowOrchestrator.PostgreSQL; using FlowOrchestrator.ServiceBus; using FlowOrchestrator.SqlServer; using FlowOrchestrator.Testing;
        using static KnownFromThePage;
        """;

    /// <summary>What a page has introduced before it shows some statements. A file has it too: with an unknown <c>options</c>, no mistake after the dot would be seen.</summary>
    private const string Known =
        """
        public static class KnownFromThePage {
        public static WebApplicationBuilder builder = null!; public static WebApplication app = null!; public static FlowOrchestratorBuilder options = null!; public static IServiceCollection services = null!; public static IConfiguration configuration = null!; public static FlowDashboardOptions opts = null!;
        public static string connectionString = null!, conn = null!, connStr = null!, hangfireSqlConnStr = null!, pgConnStr = null!, sqlConn = null!, serviceBusConnectionString = null!, hangfireConnStr = null!, hangfirePgConnStr = null!, pgConn = null!, sqlConnStr = null!, orderId = null!;
        public static Dictionary<string, object?> Inputs = null!; public static IExecutionContext context = null!, ctx = null!; public static IFlowDefinition flow = null!; public static IStepInstance step = null!; public static CancellationToken ct = default, stoppingToken = default;
        public static ILogger logger = null!; public static IServiceProvider sp = null!, serviceProvider = null!; public static IFlowOrchestrator engine = null!; public static Guid runId = default, flowId = default; public static IFlowRunStore runStore = null!, store = null!;
        public static IOutputsRepository outputs = null!; public static IFlowSignalDispatcher signals = null!; public static int itemCount = 0; public static HttpContext http = null!; public static FlowTestHost<FlowOfThePage> host = null!;
        }
        public sealed class FlowOfThePage : IFlowDefinition { public Guid Id => default; public string Version => ""; public FlowManifest Manifest { get; set; } = null!; }
        """;

    private static readonly string[] _initializers =
        ["StepCollection", "FlowTriggerCollection", "RunAfterCollection", "Dictionary<string, object?>", "StepMetadata", "LoopStepMetadata", "TriggerMetadata", "FlowManifest"];

    private static readonly MetadataReference[] _references =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p))];

    /// <summary>The samples of every page.</summary>
    /// <returns>Each <c>csharp</c> block, except those that say <c>&lt;!-- not compiled: reason --&gt;</c> on the line above.</returns>
    public static IEnumerable<Sample> SamplesOf(string page, string text)
        => CSharpFence().Matches(text).Where(m => !m.Groups["skip"].Success).Select(m => new Sample(page, Documentation.LineOf(text, m.Groups["fence"].Index), m.Groups["code"].Value));

    /// <summary>Compiles the samples, several at a time.</summary>
    /// <param name="samples">The samples.</param>
    /// <returns>One text per sample that does not compile, in the order of the pages.</returns>
    public static IReadOnlyList<string> FindErrors(IEnumerable<Sample> samples)
    {
        var failures = new ConcurrentBag<(Sample Sample, string Text)>();
        Parallel.ForEach(samples, sample =>
        {
            if (ErrorsOf(sample) is { Count: > 0 } errors)
            {
                failures.Add((sample, $"{sample.Page}:{sample.Line}\n" + string.Join('\n', errors.Select(Describe).Distinct().Take(4))));
            }
        });
        return [.. failures.OrderBy(f => f.Sample.Page, StringComparer.Ordinal).ThenBy(f => f.Sample.Line).Select(f => f.Text)];
    }

    /// <summary>Compiles samples together as the files of one application, where nothing is left to the reader.</summary>
    /// <param name="files">The files.</param>
    /// <returns>The errors.</returns>
    public static IReadOnlyList<string> FindErrorsOfApplication(IEnumerable<string> files)
    {
        const string ImplicitUsings =
            """
            global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Net.Http.Json; global using System.Threading;
            global using System.Threading.Tasks; global using Microsoft.AspNetCore.Builder; global using Microsoft.AspNetCore.Hosting; global using Microsoft.AspNetCore.Http; global using Microsoft.AspNetCore.Routing;
            global using Microsoft.Extensions.Configuration; global using Microsoft.Extensions.DependencyInjection; global using Microsoft.Extensions.Hosting; global using Microsoft.Extensions.Logging;
            """;
        var trees = files.Prepend(ImplicitUsings).Select(file => CSharpSyntaxTree.ParseText(file, new CSharpParseOptions(LanguageVersion.Latest)));
        var options = new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable);
        return [.. CSharpCompilation.Create("Application", trees, _references, options).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(Describe)];
    }

    private static List<Diagnostic> ErrorsOf(Sample sample)
    {
        var usings = string.Join('\n', UsingLine().Matches(sample.Code).Select(u => u.Value.Trim()));
        var body = UsingLine().Replace(sample.Code, "");
        body = LeftOutArguments().Replace(body, "()");
        body = LineThatStandsForMore().Replace(body, "");

        string InClass(string inner) => $"{Usings}\n{usings}\npublic partial class Doc {{\n{inner}\n}}\n{Known}";
        string InMethod(string statements) => InClass($"async Task M() {{\n{statements}\nawait Task.CompletedTask; }}");
        IEnumerable<string> shapes =
        [
            $"{Usings}\n{usings}\n{body}\n{Known}",
            InClass($"class Inner {{\n{body}\n}}"),
            InMethod(body),
            InMethod(body + "\n;"),
            InMethod($"options\n{body}\n;"),
            InClass($"async ValueTask<object?> M() {{\n{body}\nawait Task.CompletedTask; return null; }}"),
            .. _initializers.Select(type => InClass($"object M() => new {type} {{\n{body}\n}};")),
        ];

        List<Diagnostic>? best = null;
        var bestIsSyntax = true;
        foreach (var shape in shapes)
        {
            var tree = Parse(shape);
            var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            var isSyntax = errors.Count > 0;
            if (!isSyntax)
            {
                errors = Compile(tree);
                if (errors.Count == 0)
                {
                    return errors;
                }
            }

            // The shape that parses is the one that the author meant.
            if (best is null || (bestIsSyntax && !isSyntax) || (bestIsSyntax == isSyntax && errors.Count < best.Count))
            {
                (best, bestIsSyntax) = (errors, isSyntax);
            }
        }

        return best!;
    }

    // A page may show a class first and its registration after it, which one file may not do.
    private static SyntaxTree Parse(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
        var file = tree.GetCompilationUnitRoot();
        return file.Members.SkipWhile(m => m is GlobalStatementSyntax).Any(m => m is GlobalStatementSyntax)
            ? CSharpSyntaxTree.ParseText(file.WithMembers([.. file.Members.OrderBy(m => m is GlobalStatementSyntax ? 0 : 1)]).ToFullString(), new CSharpParseOptions(LanguageVersion.Latest))
            : tree;
    }

    private static List<Diagnostic> Compile(SyntaxTree tree)
    {
        var isProgram = tree.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax);
        var options = new CSharpCompilationOptions(isProgram ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        return [.. CSharpCompilation.Create("Sample", [tree], _references, options).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && !IsLeftToTheReader(d))];
    }

    private static bool IsLeftToTheReader(Diagnostic error) => error.Id switch
    {
        "CS0161" => true,                                                              // a body that was left out returns nothing
        "CS0103" => !OneOfOurs().IsMatch(error.GetMessage()) && !LowerCaseName().IsMatch(error.GetMessage()),   // a method or class of the reader; a variable has to come from the page
        "CS0234" or "CS0246" => !OneOfOurs().IsMatch(error.GetMessage()),
        _ => false,
    };

    private static string Describe(Diagnostic error)
    {
        var lines = error.Location.SourceTree!.GetText().Lines;
        return $"    {error.Id} {error.GetMessage()}   <<{lines.GetLineFromPosition(error.Location.SourceSpan.Start).ToString().Trim()}>>";
    }

    [GeneratedRegex(@"(?<skip>^[ ]*<!-- not compiled: [^\n]+ -->\n)?(?<fence>^(?<indent>[ ]*)```csharp[^\n]*\n)(?<code>.*?)^\k<indent>```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex CSharpFence();

    [GeneratedRegex(@"^\s*using [\w.]+;.*$", RegexOptions.Multiline)]
    private static partial Regex UsingLine();

    [GeneratedRegex(@"\(\s*\.\.\.\s*\)")]
    private static partial Regex LeftOutArguments();

    [GeneratedRegex(@"^\s*(//\s*)?(\.\.\.|…)\s*,?\s*$", RegexOptions.Multiline)]
    private static partial Regex LineThatStandsForMore();

    [GeneratedRegex("'[a-z]\\w*'")]
    private static partial Regex LowerCaseName();

    [GeneratedRegex("'(Flow|Step|RunAfter|Trigger|IFlow|IStep|IOutputs|IRecurring|IWebhook|Webhook|Loop|Pollable|Manifest|FlowOrchestrator)")]
    private static partial Regex OneOfOurs();
}
