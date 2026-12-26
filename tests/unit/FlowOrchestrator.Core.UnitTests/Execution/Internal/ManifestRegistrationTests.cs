using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using NSubstitute;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>Tests for <see cref="ManifestRegistration"/>.</summary>
public sealed class ManifestRegistrationTests
{
    private static readonly IFlowDefinition Flow = ManifestDeployHarness.Flow(Guid.NewGuid(), "1", new StepCollection { ["s1"] = ManifestDeployHarness.Work() });

    private readonly IFlowStore _store = Substitute.For<IFlowStore>();

    private ManifestRegistration Create(IFlowDefinition? flow = null) => new(new FlowRegistry([flow ?? Flow]), _store, new FlowGraphPlanner());

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 0)]
    public async Task EnsureWritten_WritesOnlyWhileTheHostStarts(bool begun, bool completed, int writes)
    {
        // Arrange
        var registration = Create();
        if (begun)
        {
            registration.Begin();
        }

        if (completed)
        {
            registration.Complete();
        }

        // Act
        await registration.EnsureWrittenAsync(Flow.Id);
        await registration.EnsureWrittenAsync(Flow.Id);

        // Assert
        await _store.Received(writes).SaveAsync(Arg.Any<FlowDefinitionRecord>());
    }

    [Fact]
    public async Task EnsureWritten_SeveralAtOnce_WriteOnce_AndAllWaitForIt()
    {
        // Arrange
        var saving = new TaskCompletionSource<FlowDefinitionRecord>();
        _store.SaveAsync(Arg.Any<FlowDefinitionRecord>()).Returns(saving.Task);
        var registration = Create();
        registration.Begin();

        // Act
        var callers = Enumerable.Range(0, 8).Select(_ => registration.EnsureWrittenAsync(Flow.Id).AsTask()).ToList();
        var anyWentAhead = callers.Any(static c => c.IsCompleted);
        saving.SetResult(new FlowDefinitionRecord());
        await Task.WhenAll(callers);

        // Assert
        Assert.False(anyWentAhead);
        await _store.Received(1).SaveAsync(Arg.Any<FlowDefinitionRecord>());
    }

    [Fact]
    public async Task EnsureWritten_WhenTheStoreFails_Throws_AndTheNextCallTriesAgain()
    {
        // Arrange
        var isAway = true;
        _store.SaveAsync(Arg.Any<FlowDefinitionRecord>()).Returns(call => isAway ? throw new TimeoutException() : call.Arg<FlowDefinitionRecord>());
        var registration = Create();
        registration.Begin();

        // Act
        await Assert.ThrowsAsync<TimeoutException>(() => registration.EnsureWrittenAsync(Flow.Id).AsTask());
        isAway = false;
        await registration.EnsureWrittenAsync(Flow.Id);

        // Assert
        await _store.Received(2).SaveAsync(Arg.Any<FlowDefinitionRecord>());
    }

    [Fact]
    public async Task EnsureWritten_FlowThatIsNotRegistered_WritesNothing()
    {
        // Arrange
        var registration = Create();
        registration.Begin();

        // Act
        await registration.EnsureWrittenAsync(Guid.NewGuid());

        // Assert
        await _store.DidNotReceive().SaveAsync(Arg.Any<FlowDefinitionRecord>());
    }

    [Fact]
    public async Task EnsureWritten_InvalidFlow_Throws_AndStoresNothing()
    {
        // Arrange
        var invalid = ManifestDeployHarness.Flow(Guid.NewGuid(), "1", new StepCollection { ["s1"] = ManifestDeployHarness.Work("missing") });
        var registration = Create(invalid);
        registration.Begin();

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.EnsureWrittenAsync(invalid.Id).AsTask());

        // Assert
        await _store.DidNotReceive().SaveAsync(Arg.Any<FlowDefinitionRecord>());
    }

    [Fact]
    public async Task EnsureWritten_KeepsWhetherTheFlowIsEnabled()
    {
        // Arrange
        _store.GetByIdAsync(Flow.Id).Returns(new FlowDefinitionRecord { Id = Flow.Id, IsEnabled = false });
        var registration = Create();
        registration.Begin();

        // Act
        await registration.EnsureWrittenAsync(Flow.Id);

        // Assert
        await _store.Received(1).SaveAsync(Arg.Is<FlowDefinitionRecord>(r => !r!.IsEnabled && r.ManifestJson == RegisteredManifest.Serialize(Flow)));
    }
}
