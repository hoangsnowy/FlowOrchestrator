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
        public Guid Id { get; init; } = new("5f0e0000-0000-4000-8099-0000000000f2");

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
        private readonly System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, int Id, string Text)> _lines = new();

        // A copy: the host goes on logging, for example the end of a request, while a test reads.
        public IReadOnlyList<(LogLevel Level, int Id, string Text)> Lines => [.. _lines];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _lines.Enqueue((logLevel, eventId.Id, formatter(state, exception)));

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

    private sealed class FailsOnceHandler(List<object?> calls) : IStepHandler
    {
        public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step)
            => Add(calls) == 1 ? throw new InvalidOperationException("first time") : new(new { ok = true });

        private static int Add(List<object?> calls)
        {
            calls.Add(null);
            return calls.Count;
        }
    }

    private sealed class EveryEnd(System.Threading.Channels.ChannelWriter<string> ends) : IFlowEventNotifier
    {
        public ValueTask PublishAsync(FlowLifecycleEvent evt, CancellationToken ct = default)
            => evt is RunCompletedEvent ended ? ends.WriteAsync(ended.Status, ct) : ValueTask.CompletedTask;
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
        var (run, items, _) = await RunAsync(Loop($"@triggerBody()?.{field}"), new Dictionary<string, object?> { ["null"] = null, ["blank"] = " ", ["empty"] = Array.Empty<int>() });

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

        // Assert - in the order in which it happened.
        var logged = log.Lines.Select(l => l.Id).ToList();
        Assert.True(logged.IndexOf(1000) < logged.IndexOf(1001));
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

    [Fact]
    public async Task StorageWithoutSignals_RunsAndRetriesEverythingButSignals()
    {
        // Arrange
        var flow = new TestFlow(new StepCollection { ["a"] = new StepMetadata { Type = "FailsOnce" } });
        var waiting = new TestFlow(new StepCollection { ["wait"] = new StepMetadata { Type = "WaitForSignal" } }) { Id = Guid.NewGuid() };
        var ends = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IFlowDefinition>(flow).AddSingleton<IFlowDefinition>(waiting);
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
            options.Services.RemoveAll<IFlowSignalStore>();
        });
        builder.Services.AddSingleton(new List<object?>());
        builder.Services.AddStepHandler<FailsOnceHandler>("FailsOnce");
        builder.Services.AddSingleton<IFlowEventNotifier>(new EveryEnd(ends.Writer));
        using var host = builder.Build();
        await host.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var engine = scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>();
        async Task<string> EndAsync() => await ends.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        TriggerContext Trigger(IFlowDefinition f) => new() { Flow = f, Trigger = new Trigger("manual", "Manual", null) };

        // Act
        var trigger = Trigger(flow);
        await engine.TriggerAsync(trigger);
        var first = await EndAsync();
        await engine.RetryStepAsync(flow.Id, trigger.RunId, "a");
        var second = await EndAsync();
        var waits = Trigger(waiting);
        await engine.TriggerAsync(waits);
        var third = await EndAsync();
        var delivery = await host.Services.GetRequiredService<IFlowSignalDispatcher>().DispatchAsync(waits.RunId, "wait", "{}");
        var waitRun = await host.Services.GetRequiredService<IFlowRunStore>().GetRunDetailAsync(waits.RunId);
        await host.StopAsync();

        // Assert - a step that waits says what is missing, and nobody waits for the signal.
        Assert.Equal(("Failed", "Succeeded", "Failed"), (first, second, third));
        Assert.Contains("IFlowSignalStore", waitRun!.Steps!.Single().ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(SignalDeliveryStatus.NotFound, delivery.Status);
    }

    [Fact]
    public async Task Log_KeepsThingsToItself_AndIsCompleteForALoop()
    {
        // Arrange - the clause compares a header that is a secret. The first run has a loop, the second nothing but a skipped step.
        var clause = new RunAfterCollection { [""] = new RunAfterCondition { When = "@triggerHeaders()['X-Api-Key'] == 'abc'" } };
        var headers = new Dictionary<string, string> { ["X-Api-Key"] = "S3CRET-KEY" };

        // Act
        var loop = await RunAsync(Loop(new[] { "B1", "B2" }));
        var skipped = await RunAsync(new StepCollection { ["secret"] = new StepMetadata { Type = "Item", RunAfter = clause } }, headers: headers);

        // Assert
        Assert.Contains(loop.Log.Lines, l => l.Id == 2001 && l.Text.Contains("each ", StringComparison.Ordinal));
        Assert.DoesNotContain(skipped.Log.Lines, l => l.Text.Contains("S3CRET", StringComparison.Ordinal));
        var order = skipped.Log.Lines.Select(l => l.Id).Where(id => id is 1000 or 1001 or 2003);
        Assert.Equal([1000, 2003, 1001], order);
    }

    [Fact]
    public async Task ForEach_SaysWhichExpressionIsNoList_AlsoWhenTheManifestWasReadFromJson()
    {
        // Arrange
        var source = System.Text.Json.JsonSerializer.SerializeToElement(" @triggerBdy()?.orders");

        // Act
        var (run, _, _) = await RunAsync(Loop(source));

        // Assert
        Assert.Contains("@triggerBdy()?.orders is a text, not a list", run.Steps!.Single().ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@triggerBody()?.amount >", true)]
    [InlineData("@triggerBdy()?.amount > 10", true)]
    [InlineData("@triggerBody()?.amount > 10 &&& true", true)]
    [InlineData("@steps('typo').status == 'Succeeded'", true)]
    [InlineData("@steps('A').status == 'Succeeded'", true)]
    [InlineData("@steps('a').result == 1", true)]
    [InlineData("@triggerBody()['amount'] == 20", true)]
    [InlineData("@triggerHeaders().X == '1'", true)]
    [InlineData("@steps('b').status == null || @triggerBody() == null || @triggerBody().amount == 20", false)]
    [InlineData("@triggerBody()?.amount > 10 && (@triggerHeaders()['X'] == null || @steps('a').status == 'Succeeded')", false)]
    public async Task When_WithAMistake_IsNamedWhenTheHostStarts(string clause, bool isNamed)
    {
        // Arrange - inside a loop as well. Such a step is skipped, and the run succeeds.
        var condition = new RunAfterCollection { ["a"] = new RunAfterCondition { When = clause } };
        var steps = new StepCollection
        {
            ["a"] = new StepMetadata { Type = "Item" },
            ["b"] = new StepMetadata { Type = "Item", RunAfter = condition },
            ["each"] = new LoopStepMetadata { Type = "ForEach", ForEach = Array.Empty<int>(), Steps = new StepCollection { ["a"] = new StepMetadata { Type = "Item" }, ["c"] = new StepMetadata { Type = "Item", RunAfter = condition } } },
        };

        // Act
        var (_, _, log) = await RunAsync(steps, new { amount = 20 });

        // Assert
        Assert.Equal(isNamed ? ["b", "c"] : [], log.Lines.Where(l => l.Id == 5037).Select(l => l.Text.Split('\'')[1]));
    }
}
