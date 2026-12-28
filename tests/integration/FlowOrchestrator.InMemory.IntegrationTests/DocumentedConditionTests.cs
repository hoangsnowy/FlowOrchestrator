using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FlowOrchestrator.InMemory.Tests;

/// <summary>
/// The conditions of <c>docs/articles/conditional-execution.md</c> on a host that is started as an application starts it. The clause on the trigger had tests, but all of them built the
/// engine by hand, and nobody saw that a host refused the flow at startup.
/// </summary>
public sealed class DocumentedConditionTests
{
    private sealed class PriorityFlow : IFlowDefinition
    {
        public Guid Id { get; } = new("5f0e0000-0000-4000-8099-0000000000f1");

        public string Version => "1.0";

        public FlowManifest Manifest { get; set; } = new()
        {
            Triggers = new FlowTriggerCollection { ["manual"] = new TriggerMetadata { Type = TriggerType.Manual } },
            Steps = new StepCollection
            {
                ["escalate"] = new StepMetadata
                {
                    Type = "Note",
                    RunAfter = new RunAfterCollection { [""] = new RunAfterCondition { When = "@triggerBody()?.priority == 'high'" } }
                },
                ["report"] = new StepMetadata { Type = "Note", RunAfter = new RunAfterCollection { ["escalate"] = [] } }
            }
        };
    }

    private sealed class NoteHandler : IStepHandler
    {
        public ValueTask<object?> ExecuteAsync(IExecutionContext context, IFlowDefinition flow, IStepInstance step) => new(new { step.Key });
    }

    [Theory]
    [InlineData("high", "Succeeded", "Succeeded")]
    [InlineData("low", "Skipped", "Succeeded")]
    public async Task ConditionOnTheTrigger_DecidesWhetherTheEntryStepRuns(string priority, string escalate, string report)
    {
        // Arrange
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddFlowOrchestrator(options =>
        {
            options.UseInMemory();
            options.UseInMemoryRuntime();
            options.AddFlow<PriorityFlow>();
        });
        builder.Services.AddStepHandler<NoteHandler>("Note");
        builder.Services.AddSingleton<Core.Notifications.IFlowEventNotifier>(new EndOfRun(ended));
        using var host = builder.Build();
        await host.StartAsync();

        // Act
        await using var scope = host.Services.CreateAsyncScope();
        var trigger = new TriggerContext { Flow = new PriorityFlow(), Trigger = new Trigger("manual", "Manual", new { priority }) };
        await scope.ServiceProvider.GetRequiredService<IFlowOrchestrator>().TriggerAsync(trigger);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        var steps = (await host.Services.GetRequiredService<IFlowRunStore>().GetRunDetailAsync(trigger.RunId))!.Steps!.ToDictionary(s => s.StepKey, s => s.Status);
        Assert.Equal((escalate, report), (steps["escalate"], steps["report"]));
        await host.StopAsync();
    }

    private sealed class EndOfRun(TaskCompletionSource ended) : Core.Notifications.IFlowEventNotifier
    {
        public ValueTask PublishAsync(Core.Notifications.FlowLifecycleEvent evt, CancellationToken cancellationToken = default)
        {
            if (evt is Core.Notifications.RunCompletedEvent)
            {
                ended.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }
    }
}
