using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Storage;
using NSubstitute;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Execution.Internal;

/// <summary>
/// The manifest versions a process holds (<see cref="PinnedManifests"/>), and how a run's version is found (<see cref="RunManifestResolver"/>): read once, never
/// remembered when it is not there, and never used when its text is not the one it was stored with.
/// </summary>
public sealed class PinnedManifestsTests
{
    private static readonly Guid FlowId = new("5f0e0000-0000-4000-8099-0000000000f2");

    private readonly CapturingLogger<PinnedManifests> _logger = new();
    private readonly IFlowManifestPinStore _store = Substitute.For<IFlowManifestPinStore>();
    private readonly IFlowDefinition _latest = Flow(FlowId, "2", new StepCollection { ["b"] = Work() });
    private readonly FlowManifestVersion _old;
    private readonly PinnedManifests _manifests;

    public PinnedManifestsTests()
    {
        var snapshot = ManifestSnapshot.TryCreate(new StepCollection { ["a"] = Work() }, out _)!;
        _old = new FlowManifestVersion { FlowId = FlowId, ManifestHash = snapshot.Hash, FlowVersion = "1", FormatVersion = ManifestSnapshot.FormatVersion, SnapshotJson = snapshot.Json };
        _manifests = new PinnedManifests(new ManifestPinningOptions { Enabled = true }.PinAll(), _logger);
    }

    private RunPin Pin(string? version = "1") => new() { RunExists = true, ManifestHash = _old.ManifestHash, FlowVersion = version };

    private void StoreAnswers(FlowManifestVersion? version)
        => _store.GetVersionAsync(FlowId, _old.ManifestHash, Arg.Any<CancellationToken>()).Returns(version);

    private int Reads => _store.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IFlowManifestPinStore.GetVersionAsync));

    [Fact]
    public async Task ManyStepsAtOnce_ReadTheVersionOnce_AndShareIt()
    {
        // Arrange
        var answer = new TaskCompletionSource<FlowManifestVersion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.GetVersionAsync(FlowId, _old.ManifestHash, Arg.Any<CancellationToken>()).Returns(answer.Task);

        // Act
        var all = Enumerable.Range(0, 16).Select(_ => Task.Run(async () => await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None))).ToList();
        answer.SetResult(_old);
        var manifests = await Task.WhenAll(all);
        var later = await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);

        // Assert
        Assert.Equal(1, Reads);
        Assert.All(manifests, manifest => Assert.Same(later.Flow, manifest.Flow));
        Assert.Equal((RunManifestStatus.Resolved, _old.ManifestHash), (later.Status, later.ManifestHash));
        Assert.Equal("1", later.Flow!.Version);
        Assert.Equal(["a"], later.Flow.Manifest.Steps.Keys);
        Assert.Same(_latest, later.Flow.GetRegisteredDefinition());
    }

    [Fact]
    public async Task TheCurrentVersion_IsNotReadFromTheStore()
    {
        // Arrange
        var current = _manifests.GetCurrent(_latest).View;

        // Act
        var manifest = await _manifests.GetAsync(_store, _latest, new RunPin { RunExists = true, ManifestHash = current.ManifestHash, FlowVersion = "2" }, CancellationToken.None);

        // Assert
        Assert.Same(current, manifest.Flow);
        Assert.Equal(0, Reads);
    }

    [Fact]
    public async Task AFailedRead_IsThrown_AndNotRemembered()
    {
        // Arrange
        _store.GetVersionAsync(FlowId, _old.ManifestHash, Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<FlowManifestVersion?>(new TimeoutException()), _ => Task.FromResult<FlowManifestVersion?>(_old));

        // Act
        await Assert.ThrowsAsync<TimeoutException>(async () => await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None));
        var second = await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);

        // Assert
        Assert.Equal(RunManifestStatus.Resolved, second.Status);
    }

    [Theory]
    [InlineData("missing", RunManifestStatus.VersionMissing)]
    [InlineData("changed", RunManifestStatus.IntegrityMismatch)]
    [InlineData("other format", RunManifestStatus.VersionMissing)]
    public async Task AVersionThatCannotBeUsed_IsReported_AndFoundOnceItIsRight(string defect, RunManifestStatus expected)
    {
        // Arrange
        StoreAnswers(defect switch
        {
            "missing" => null,
            "changed" => _old with { SnapshotJson = _old.SnapshotJson.Replace("Work", "Wark", StringComparison.Ordinal) },
            _ => _old with { FormatVersion = 99 }
        });

        // Act
        var broken = await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);
        var held = _manifests.Count;
        StoreAnswers(_old);
        var repaired = await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);

        // Assert
        Assert.Equal((expected, null, 0), (broken.Status, broken.Flow, held));
        Assert.Contains(_old.ManifestHash, broken.Detail, StringComparison.Ordinal);
        Assert.Equal(expected == RunManifestStatus.IntegrityMismatch ? 1 : 0, _logger.Lines.Count);
        Assert.Equal(RunManifestStatus.Resolved, repaired.Status);
    }

    [Fact]
    public async Task TextThatIsNoManifest_IsReported_NotThrown()
    {
        // Arrange - its hash is right, so it was written like this
        const string Text = """{"steps":[1]}""";
        var hash = ManifestSnapshot.HashOf(Text);
        _store.GetVersionAsync(FlowId, hash, Arg.Any<CancellationToken>()).Returns(_old with { ManifestHash = hash, SnapshotJson = Text });

        // Act
        var manifest = await _manifests.GetAsync(_store, _latest, new RunPin { RunExists = true, ManifestHash = hash, FlowVersion = "1" }, CancellationToken.None);

        // Assert
        Assert.Equal(RunManifestStatus.VersionMissing, manifest.Status);
        Assert.Contains("cannot be read", manifest.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallerThatGivesUp_DoesNotTakeTheReadAwayFromTheOthers()
    {
        // Arrange
        var answer = new TaskCompletionSource<FlowManifestVersion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.GetVersionAsync(FlowId, _old.ManifestHash, Arg.Any<CancellationToken>()).Returns(answer.Task);
        using var givesUp = new CancellationTokenSource();
        var first = _manifests.GetAsync(_store, _latest, Pin(), givesUp.Token).AsTask();
        var second = _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None).AsTask();

        // Act
        await givesUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        answer.SetResult(_old);

        // Assert
        Assert.Equal(RunManifestStatus.Resolved, (await second).Status);
        Assert.Equal(1, Reads);
    }

    [Fact]
    public async Task AVersionThatWasMissing_WhenItsOnlyReaderHadGivenUp_IsLookedForAgain()
    {
        // Arrange - the dashboard gives up when its caller goes away
        var answer = new TaskCompletionSource<FlowManifestVersion?>();
        _store.GetVersionAsync(FlowId, _old.ManifestHash, Arg.Any<CancellationToken>()).Returns(_ => answer.Task, _ => Task.FromResult<FlowManifestVersion?>(_old));
        using var givesUp = new CancellationTokenSource();
        var first = _manifests.GetAsync(_store, _latest, Pin(), givesUp.Token).AsTask();
        await givesUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        answer.SetResult(null);

        // Act
        await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);
        var later = await _manifests.GetAsync(_store, _latest, Pin(), CancellationToken.None);

        // Assert
        Assert.Equal(RunManifestStatus.Resolved, later.Status);
    }

    [Fact]
    public async Task TheSameStepsUnderTwoVersionNames_KeepTheirNames()
    {
        // Arrange
        StoreAnswers(_old);

        // Act
        var one = await _manifests.GetAsync(_store, _latest, Pin("1"), CancellationToken.None);
        var other = await _manifests.GetAsync(_store, _latest, Pin("1-hotfix"), CancellationToken.None);

        // Assert
        Assert.Equal(("1", "1-hotfix"), (one.Flow!.Version, other.Flow!.Version));
    }

    [Theory]
    [InlineData("not registered")]
    [InlineData("not honoured")]
    [InlineData("no store")]
    [InlineData("not pinned")]
    [InlineData("pinned")]
    [InlineData("pinned and parked")]
    public async Task TheResolver_AnswersForEveryKindOfRun(string kind)
    {
        // Arrange
        StoreAnswers(_old);
        var pin = kind == "not pinned" ? new RunPin { RunExists = true, HasParks = true } : Pin() with { HasParks = kind == "pinned and parked" };
        _store.GetRunPinAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(pin));
        var manifests = kind == "not honoured" ? new PinnedManifests(new ManifestPinningOptions(), _logger) : _manifests;
        var resolver = new RunManifestResolver(new FlowRegistry([_latest]), manifests, kind == "no store" ? null : _store);

        // Act
        var manifest = await resolver.ResolveAsync(Guid.NewGuid(), kind == "not registered" ? Guid.NewGuid() : FlowId, CancellationToken.None);

        // Assert
        var isPinned = kind.StartsWith("pinned", StringComparison.Ordinal);
        Assert.Equal(kind == "not registered" ? RunManifestStatus.FlowNotRegistered : RunManifestStatus.Resolved, manifest.Status);
        Assert.Equal(isPinned ? _old.ManifestHash : null, manifest.ManifestHash);
        Assert.Equal(kind is "not pinned" or "pinned and parked", manifest.HasParks);
        Assert.Equal(kind == "not registered" ? null : isPinned ? "1" : "2", manifest.Flow?.Version);
        if (kind is "not honoured" or "not registered")
        {
            Assert.Empty(_store.ReceivedCalls());
        }
    }
}
