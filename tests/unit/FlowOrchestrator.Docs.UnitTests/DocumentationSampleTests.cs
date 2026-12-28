namespace FlowOrchestrator.Docs.Tests;

/// <summary>Every C# sample of the documentation compiles against the packages of this commit.</summary>
public sealed class DocumentationSampleTests
{
    [Fact]
    public void Samples_Compile()
    {
        // Arrange
        var samples = Documentation.Pages.SelectMany(p => SampleCompiler.SamplesOf(p.Key, p.Value)).ToList();

        // Act
        var errors = SampleCompiler.FindErrors(samples);

        // Assert - correct the sample. If it is a fragment on purpose, write "<!-- not compiled: reason -->" on the line above it.
        Assert.True(samples.Count > 100, $"Only {samples.Count} samples were found.");
        Assert.True(errors.Count == 0, $"{errors.Count} of {samples.Count} samples do not compile:\n\n{string.Join("\n\n", errors)}");
    }

    [Theory]
    [InlineData("README.md", "## Quick Start", 3)]
    [InlineData("docs/articles/getting-started.md", "# ", 3)]
    public void QuickStarts_AreCompleteApplications(string page, string from, int count)
    {
        // Arrange - somebody who copies the blocks of the page into a new web project has a program that compiles, and does not have to guess a class.
        var text = Documentation.Pages[page];
        var blocks = SampleCompiler.SamplesOf(page, text[text.IndexOf(from, StringComparison.Ordinal)..]).Select(s => s.Code).ToList();
        var programs = blocks.Where(b => b.Contains("AddFlowOrchestrator(", StringComparison.Ordinal))
            .Select(b => b.Contains("WebApplication.CreateBuilder", StringComparison.Ordinal) ? b : InsertBuilder(b)).ToList();
        var classes = blocks.Where(b => b.Contains("public sealed class", StringComparison.Ordinal));

        // Act
        var errors = programs.SelectMany(program => SampleCompiler.FindErrorsOfApplication([program, .. classes])).Distinct();

        // Assert
        Assert.Equal(count, programs.Count);
        Assert.Empty(errors);
    }

    // "The samples go between these two lines, with the using lines at the top of the file."
    private static string InsertBuilder(string block)
    {
        var lines = block.Split('\n');
        var usings = lines.Where(l => l.StartsWith("using ", StringComparison.Ordinal));
        var rest = lines.Where(l => !l.StartsWith("using ", StringComparison.Ordinal));
        return string.Join('\n', [.. usings, "var builder = WebApplication.CreateBuilder(args);", "var connectionString = \"\";", .. rest, "var app = builder.Build();", "app.Run();"]);
    }

    [Theory]
    [InlineData("options.UseInMemroy();", "UseInMemroy")]
    [InlineData("""new StepMetadata { Typ = "Log" }""", "Typ")]
    [InlineData("public sealed class Mine : IStepHandlr { }", "IStepHandlr")]
    [InlineData("""
        public sealed class Mine : IStepHandler
        {
            public Task ExecuteAsync(IExecutionContext context) => Task.CompletedTask;
        }
        """, "ExecuteAsync")]
    public void Sample_WithAnError_IsReported(string code, string named)
    {
        // Arrange - otherwise the test above could be green because it looks at nothing.
        var page = $"text\n```csharp\n{code}\n```\n";

        // Act
        var errors = SampleCompiler.FindErrors(SampleCompiler.SamplesOf("page.md", page));

        // Assert
        Assert.StartsWith("page.md:2", Assert.Single(errors), StringComparison.Ordinal);
        Assert.Contains(named, errors[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("options.UseInMemory();\noptions.AddFlow<OrderFlow>();")]
    [InlineData("""["ship"] = new StepMetadata { Type = "Ship" },""")]
    [InlineData("public sealed class ShipHandler : IStepHandler\n{\n    ...\n    public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step) => new(Shipping.Send());\n}\n\nbuilder.Services.AddStepHandler<ShipHandler>(\"Ship\");")]
    public void Sample_ThatIsAPart_Compiles(string code)
    {
        // Arrange
        var page = $"```csharp\n{code}\n```\n";

        // Act
        var errors = SampleCompiler.FindErrors(SampleCompiler.SamplesOf("page.md", page));

        // Assert
        Assert.Empty(errors);
    }
}
