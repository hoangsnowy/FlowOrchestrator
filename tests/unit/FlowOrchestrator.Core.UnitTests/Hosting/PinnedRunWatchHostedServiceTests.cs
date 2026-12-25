using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Execution.Internal;
using FlowOrchestrator.Core.Hosting;
using FlowOrchestrator.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static FlowOrchestrator.Core.Tests.Execution.ManifestDeployHarness;

namespace FlowOrchestrator.Core.Tests.Hosting;

/// <summary>What an operator is told about pinned runs that nobody finishes as they should be, and that it is not told over and over.</summary>
public sealed class PinnedRunWatchHostedServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly CapturingLogger<PinnedRunWatchHostedService> _logger = new();
    private readonly IFlowManifestPinStore _store = Substitute.For<IFlowManifestPinStore>();
    private readonly IFlowServerStore _servers = Substitute.For<IFlowServerStore>();
    private readonly IFlowDefinition _flow = Flow(new("5f0e0000-0000-4000-8099-0000000000f3"), "1", new StepCollection { ["a"] = Work() });

    public PinnedRunWatchHostedServiceTests()
    {
        Counts(0, 0);
        Servers();
        _store.GetVersionUsageAsync(_flow.Id, Arg.Any<CancellationToken>()).Returns([]);
    }

    private void Counts(int ofRegistered, int ofOthers)
        => _store.CountPinnedRunsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new PinnedRunCounts { OfRegisteredFlows = ofRegistered, OfOtherFlows = ofOthers });

    private void Servers(params (string Id, bool? Honours, int SecondsAgo)[] servers)
        => _servers.GetServersAsync(Arg.Any<CancellationToken>()).Returns([.. servers.Select(server => new FlowServerRecord
        {
            ServerId = server.Id, MachineName = "m", Runtime = "r", Version = "2.1.0", HonoursPins = server.Honours, ObservedAt = Now, LastHeartbeatAt = Now.AddSeconds(-server.SecondsAgo)
        })]);

    private PinnedRunWatchHostedService Create(bool honoursPins = true, bool withStore = true, bool withServers = true)
    {
        var options = new ManifestPinningOptions { Enabled = honoursPins }.PinAll();
        var services = new ServiceCollection();
        if (withStore)
        {
            services.AddSingleton(_store);
        }

        if (withServers)
        {
            services.AddSingleton(_servers);
        }

        return new PinnedRunWatchHostedService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new PinnedManifests(options, NullLogger<PinnedManifests>.Instance), new FlowRegistry([_flow]), new FlowServerOptions(), _logger);
    }

    [Fact]
    public async Task NothingIsWrong_NothingIsSaid()
    {
        // Arrange
        Counts(5, 0);
        Servers(("a", true, 0), ("b", true, 10));
        using var watch = Create();

        // Act
        var goesOn = await watch.LookOnceAsync(CancellationToken.None);

        // Assert
        Assert.True(goesOn);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task AHostThatIgnoresPins_SaysSoEveryTime_WhilePinnedRunsOfItsFlowsAreInFlight()
    {
        // Arrange
        using var watch = Create(honoursPins: false);
        await watch.LookOnceAsync(CancellationToken.None);
        var before = _logger.Lines.Count;
        Counts(3, 7);

        // Act
        await watch.LookOnceAsync(CancellationToken.None);
        await watch.LookOnceAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, before);
        Assert.Equal([1022, 1022], _logger.Ids);
        Assert.All(_logger.Lines, line => Assert.Equal(LogLevel.Error, line.Level));
        Assert.Contains("3 pinned runs", _logger.Lines[0].Message, StringComparison.Ordinal);
        Assert.Empty(_servers.ReceivedCalls());
    }

    [Fact]
    public async Task RunsOfAFlowThatIsNotRegistered_AreReportedOnce_AndAgainAfterTheyWereGone()
    {
        // Arrange
        using var watch = Create();
        var reported = new List<int>();

        // Act
        foreach (var others in new[] { 2, 3, 0, 1 })
        {
            Counts(0, others);
            await watch.LookOnceAsync(CancellationToken.None);
            reported.Add(_logger.Ids.Count(id => id == 1024));
        }

        // Assert
        Assert.Equal([1, 1, 1, 2], reported);
    }

    [Fact]
    public async Task HostsThatIgnorePins_AreNamed_OnceForEachSetOfThem()
    {
        // Arrange - "old" does not know about pins at all, "off" does and ignores them, "gone" has stopped
        using var watch = Create();
        Servers(("me-1", true, 0), ("old", null, 5), ("gone", null, 100_000));

        // Act
        await watch.LookOnceAsync(CancellationToken.None);
        await watch.LookOnceAsync(CancellationToken.None);
        Servers(("me-1", true, 0), ("old", null, 5), ("off", false, 5));
        await watch.LookOnceAsync(CancellationToken.None);

        // Assert
        Assert.Equal([1021, 1021], _logger.Ids);
        Assert.Contains("old (2.1.0)", _logger.Lines[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("me-1", _logger.Lines[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("gone", _logger.Lines[0].Message, StringComparison.Ordinal);
        Assert.Contains("off (2.1.0), old (2.1.0)", _logger.Lines[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoManifestsInUseUnderOneVersionName_AreReportedOnce()
    {
        // Arrange
        _store.GetVersionUsageAsync(_flow.Id, Arg.Any<CancellationToken>()).Returns(
        [
            Usage("aa", "1", 2), Usage("bb", "1", 1), Usage("cc", "1", 0), Usage("dd", "2", 1)
        ]);
        using var watch = Create(withServers: false);

        // Act
        await watch.LookOnceAsync(CancellationToken.None);
        await watch.LookOnceAsync(CancellationToken.None);

        // Assert
        var line = Assert.Single(_logger.Lines);
        Assert.Equal(1023, line.Id);
        Assert.Contains("2 different manifests", line.Message, StringComparison.Ordinal);

        static FlowVersionUsage Usage(string hash, string version, int active) => new() { ManifestHash = hash, FlowVersion = version, CreatedAt = Now, ActiveRuns = active };
    }

    [Fact]
    public async Task AStoreThatFails_IsAskedAgainNextTime_AndAStoreWithoutPinsNever()
    {
        // Arrange
        _store.CountPinnedRunsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        using var watch = Create();
        using var without = Create(withStore: false);

        // Act
        var goesOn = await watch.LookOnceAsync(CancellationToken.None);
        var goesOnWithout = await without.LookOnceAsync(CancellationToken.None);

        // Assert
        Assert.Equal((true, false), (goesOn, goesOnWithout));
        Assert.Equal([5075], _logger.Ids);
    }
}
