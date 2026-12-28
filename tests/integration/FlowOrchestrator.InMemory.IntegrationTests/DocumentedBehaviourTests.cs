using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary>Promises of the documentation that nothing had checked, on a host that is started as an application starts it.</summary>
public sealed class DocumentedBehaviourTests
{
    private sealed class TestFlow(StepCollection steps) : IFlowDefinition
    {
        public Guid Id { get; } = new("5f0e0000-0000-4000-8099-0000000000f2");

        public string Version => "1.0";

        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = steps
        };
    }

    private sealed class ItemHandler(List<object?> items) : IStepHandler
    {
        public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
        {
            items.Add(step.Inputs.TryGetValue("__loopItem", out var item) ? item : null);
            return new(new { ok = true });
        }
    }

    private sealed class Log : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, int Id, string Text)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add((logLevel, eventId.Id, formatter(state, exception)));
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class EndOfRun(TaskCompletionSource ended) : IFlowEventNotifier
    {
        public ValueTask PublishAsync(FlowLifecycleEvent evt, CancellationToken ct = default)
        {
            if (evt is RunCompletedEvent)
            {
                ended.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(FlowRunRecord Run, List<object?> Items, Log Log)> RunAsync(StepCollection steps, object? body = null, Dictionary<string, string>? headers = null)
    {
        var flow = new TestFlow(steps);
        var items = new List<object?>();
        var log = new Log();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(log);
        builder.Services.AddSingleton<IFlowDefinition>(flow);
        builder.Services.AddSingleton(items);
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
        });
        builder.Services.AddStepHandler<ItemHandler>("Item");
        builder.Services.AddSingleton<IFlowEventNotifier>(new EndOfRun(ended));
        using var host = builder.Build();
        await host.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var trigger = new TriggerContext { Flow = flow, Trigger = new Trigger("manual", "Manual", body, headers) };
        await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().TriggerAsync(trigger);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var run = (await host.Services.GetRequiredService<IFlowRunStore>().GetRunDetailAsync(trigger.RunId))!;
        await host.StopAsync();
        return (run, items, log);
    }

    private static StepCollection Loop(object? source) => new()
    {
        ["each"] = new LoopStepMetadata
        {
            Type = "ForEach",
            ForEach = source,
            Steps = new StepCollection { ["one"] = new StepMetadata { Type = "Item" } }
        }
    };

    [Theory]
    [InlineData("B1, B2,B3", "B1|B2|B3")]
    [InlineData("""["B1","B2"]""", "B1|B2")]
    [InlineData("[B1], [B2]", "[B1]|[B2]")]
    [InlineData("B1", "B1")]
    [InlineData("", "")]
    public async Task ForEach_OverAHeader_RunsOncePerValue(string header, string expected)
    {
        // Arrange
        var steps = Loop("@triggerHeaders()['X-Batch-Ids']");

        // Act
        var (run, items, _) = await RunAsync(steps, headers: new Dictionary<string, string> { ["X-Batch-Ids"] = header });

        // Assert
        Assert.Equal(expected, string.Join("|", items));
        Assert.Equal("Succeeded", run.Status);
    }

    [Fact]
    public async Task ForEach_OverSomethingThatIsNoList_FailsTheStep()
    {
        // Arrange - a payload field with one object, a number, and an expression with a typing error.
        (string Source, object Body, string Kind)[] cases =
        [
            ("@triggerBody()?.order", new { order = new { id = 1 } }, "an object"),
            ("@triggerBody()?.order", new { order = 7 }, "a single value"),
            ("@triggerBody()?.order", new { order = "A,B" }, "a text"),
            ("@triggerBdy()?.orders", new { orders = new[] { 1 } }, "a text"),
        ];

        // Act
        var results = new List<(FlowRunRecord Run, string Kind)>();
        foreach (var (source, body, kind) in cases)
        {
            results.Add(((await RunAsync(Loop(source), body)).Run, kind));
        }

        // Assert
        Assert.All(results, result =>
        {
            Assert.Equal("Failed", result.Run.Status);
            Assert.Contains($"is {result.Kind}, not a list", result.Run.Steps!.Single().ErrorMessage, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("blank")]
    [InlineData("empty")]
    public async Task ForEach_OverNothing_Succeeds(string field)
    {
        // Arrange

        // Act
        var (run, items, _) = await RunAsync(Loop($"@triggerBody()?.{field}"), new { @null = (string?)null, blank = " ", empty = Array.Empty<int>() });

        // Assert
        Assert.Equal(("Succeeded", 0), (run.Status, items.Count));
    }

    [Fact]
    public async Task StepWithoutAHandler_Fails_AndIsNamedWhenTheHostStarts()
    {
        // Arrange - one AddStepHandler was forgotten.
        var steps = new StepCollection { ["a"] = new StepMetadata { Type = "SubmitToWms" } };

        // Act
        var (run, _, log) = await RunAsync(steps);

        // Assert - as a failure it is seen, counted by the alerts, and can be retried once the handler is there.
        Assert.Equal(("Failed", "Failed"), (run.Status, run.Steps!.Single().Status));
        Assert.Contains("SubmitToWms", run.Steps!.Single().ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(log.Lines, l => l is { Id: 5036, Level: LogLevel.Warning } && l.Text.Contains("SubmitToWms", StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l is { Id: 2002, Level: LogLevel.Error } && l.Text.Contains("SubmitToWms", StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l is { Id: 1001, Level: LogLevel.Warning } && l.Text.Contains("Failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EventIdsOfTheDocumentation_AreLogged()
    {
        // Arrange
        var skipped = new StepMetadata { Type = "Item", RunAfter = new RunAfterCollection { ["a"] = new RunAfterCondition { When = "1 == 2" } } };
        var steps = new StepCollection { ["a"] = new StepMetadata { Type = "Item" }, ["b"] = skipped };

        // Act
        var (_, _, log) = await RunAsync(steps);

        // Assert
        var logged = log.Lines.Select(l => l.Id).ToHashSet();
        Assert.All([1000, 1001, 2000, 2001, 2003, 3000], id => Assert.Contains(id, logged));
        Assert.Equal(LogLevel.Information, log.Lines.Single(l => l.Id == 1001).Level);
        Assert.DoesNotContain(log.Lines, l => l.Id == 5036);
    }

    [Fact]
    public void StorageWithoutSignals_PassesTheValidationOfTheContainer()
    {
        // Arrange - a custom backend that leaves out the optional store. ASP.NET Core validates the services when it runs in Development.
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
            options.Services.RemoveAll<IFlowSignalStore>();
        });

        // Act
        using var host = builder.Build();

        // Assert
        Assert.NotNull(host.Services.GetRequiredService<IFlowSignalDispatcher>());
    }
}
