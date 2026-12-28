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
