using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Notifications;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>Releasing a run from its version (<see cref="FlowRunPinService"/>).</summary>
public sealed class FlowRunPinServiceTests
{
    private readonly Guid _runId = Guid.NewGuid();
    private readonly IFlowManifestPinStore _store = Substitute.For<IFlowManifestPinStore>();
    private readonly IFlowEventNotifier _events = Substitute.For<IFlowEventNotifier>();
    private readonly CapturingLogger<FlowRunPinService> _logger = new();

    private FlowRunPinService Create(bool withStore = true) => new(_events, _logger, withStore ? _store : null);

    [Theory]
    [InlineData("ann")]
    [InlineData(null)]
    public async Task ARunThatIsReleased_IsLoggedWithWhoAsked_AndAnnounced(string? requestedBy)
    {
        // Arrange
        _store.TryUnpinRunAsync(_runId, "abc", Arg.Any<CancellationToken>()).Returns(UnpinRunResult.Unpinned);

        // Act
        var result = await Create().UnpinAsync(_runId, "abc", requestedBy);

        // Assert
        Assert.Equal(UnpinRunResult.Unpinned, result);
        var line = Assert.Single(_logger.Lines);
        Assert.Equal((3044, LogLevel.Information), (line.Id, line.Level));
        Assert.Contains(requestedBy ?? "(unknown)", line.Message, StringComparison.Ordinal);
        await _events.Received(1).PublishAsync(Arg.Is<RunUnpinnedEvent>(e => e.RunId == _runId && e.ManifestHash == "abc"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(UnpinRunResult.AlreadyUnpinned)]
    [InlineData(UnpinRunResult.Conflict)]
    [InlineData(UnpinRunResult.NotRunning)]
    [InlineData(UnpinRunResult.NotFound)]
    public async Task ARunThatIsNotReleased_IsNeitherLoggedNorAnnounced(UnpinRunResult answer)
    {
        // Arrange
        _store.TryUnpinRunAsync(_runId, "abc", Arg.Any<CancellationToken>()).Returns(answer);

        // Act
        var result = await Create().UnpinAsync(_runId, "abc");

        // Assert
        Assert.Equal(answer, result);
        Assert.Empty(_logger.Lines);
        Assert.Empty(_events.ReceivedCalls());
    }

    [Fact]
    public async Task ANotifierThatFails_DoesNotHideThatTheRunWasReleased()
    {
        // Arrange
        _store.TryUnpinRunAsync(_runId, "abc", Arg.Any<CancellationToken>()).Returns(UnpinRunResult.Unpinned);
        _events.PublishAsync(Arg.Any<FlowLifecycleEvent>(), Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("hub down"));

        // Act
        var result = await Create().UnpinAsync(_runId, "abc");

        // Assert
        Assert.Equal(UnpinRunResult.Unpinned, result);
        Assert.Equal(2, _logger.Lines.Count);
    }

    [Fact]
    public async Task WhatCannotBeAsked_IsRefusedBeforeAnythingIsWritten()
    {
        // Arrange
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Create().UnpinAsync(_runId, " "));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create().UnpinAsync(_runId, "abc", cancellationToken: cancelled.Token));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(withStore: false).UnpinAsync(_runId, "abc"));

        // Assert
        Assert.Contains(nameof(IFlowManifestPinStore), ex.Message, StringComparison.Ordinal);
        Assert.Empty(_store.ReceivedCalls());
    }

    [Fact]
    public async Task OnceTheWriteHasBegun_ACallerThatGoesAwayDoesNotCancelIt()
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        var token = new CancellationToken(canceled: true);
        _store.TryUnpinRunAsync(_runId, "abc", Arg.Do<CancellationToken>(t => token = t)).Returns(UnpinRunResult.Unpinned);

        // Act
        await Create().UnpinAsync(_runId, "abc", cancellationToken: caller.Token);

        // Assert
        Assert.False(token.CanBeCanceled);
    }
}
