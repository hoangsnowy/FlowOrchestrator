using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.Core.Tests.Configuration;

/// <summary><see cref="ManifestPinningOptions"/>: which flows are pinned, and which values are refused.</summary>
public sealed class ManifestPinningOptionsTests
{
    private abstract class FlowBase : IFlowDefinition
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Version => "1";
        public FlowManifest Manifest { get; set; } = new();
    }

    private sealed class FlowA : FlowBase;

    private sealed class FlowB : FlowBase;

    public static TheoryData<string, bool, bool> Selections() => new()
    {
        { "nothing", false, false },
        { "pin a", true, false },
        { "pin all", true, true },
        { "pin all, b follows", true, false },
        { "b follows, pin all", true, false },
        { "pin a, a follows", false, false },
        { "a follows, pin a", true, false },
        { "pin all, a follows, pin a", true, true }
    };

    [Theory]
    [MemberData(nameof(Selections))]
    public void TheLastWordAboutAFlowCounts(string selection, bool isAPinned, bool isBPinned)
    {
        // Arrange
        Action<ManifestPinningOptions> configure = selection switch
        {
            "nothing" => static _ => { },
            "pin a" => static pin => pin.Pin<FlowA>(),
            "pin all" => static pin => pin.PinAll(),
            "pin all, b follows" => static pin => pin.PinAll().FollowLatest<FlowB>(),
            "b follows, pin all" => static pin => pin.FollowLatest<FlowB>().PinAll(),
            "pin a, a follows" => static pin => pin.Pin<FlowA>().FollowLatest<FlowA>(),
            "a follows, pin a" => static pin => pin.FollowLatest<FlowA>().Pin<FlowA>(),
            _ => static pin => pin.PinAll().FollowLatest<FlowA>().Pin<FlowA>()
        };

        // Act
        var options = Build(builder => builder.UseManifestPinning(configure));

        // Assert
        Assert.Equal((isAPinned, isBPinned), (options.IsPinned(new FlowA()), options.IsPinned(new FlowB())));
        Assert.True(options.Enabled);
    }

    [Fact]
    public void WithoutUseManifestPinning_PinsAreNotHonoured()
    {
        // Arrange

        // Act
        var options = Build(static _ => { });

        // Assert
        Assert.False(options.Enabled);
        Assert.False(options.IsPinned(new FlowA()));
    }

    [Fact]
    public void Defaults_AreValid()
    {
        // Arrange

        // Act
        var options = Build(static builder => builder.UseManifestPinning());

        // Assert
        Assert.Equal((true, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), null), (options.RequireStepHandlers, options.ParkMaxDelay, options.ParkReportAfter, options.ParkTimeout));
    }

    [Theory]
    [InlineData(nameof(ManifestPinningOptions.ParkMaxDelay), 4.9)]
    [InlineData(nameof(ManifestPinningOptions.ParkMaxDelay), -1)]
    [InlineData(nameof(ManifestPinningOptions.ParkReportAfter), -1)]
    [InlineData(nameof(ManifestPinningOptions.ParkTimeout), 0)]
    [InlineData(nameof(ManifestPinningOptions.ParkTimeout), -1)]
    public void AValueThatCannotWork_IsRefusedAtRegistration(string option, double seconds)
    {
        // Arrange
        var value = TimeSpan.FromSeconds(seconds);

        // Act
        var ex = Assert.Throws<InvalidOperationException>(() => Build(builder => builder.UseManifestPinning(pin =>
        {
            switch (option)
            {
                case nameof(ManifestPinningOptions.ParkMaxDelay): pin.ParkMaxDelay = value; break;
                case nameof(ManifestPinningOptions.ParkReportAfter): pin.ParkReportAfter = value; break;
                default: pin.ParkTimeout = value; break;
            }
        })));

        // Assert
        Assert.Contains(option, ex.Message, StringComparison.Ordinal);
    }

    private static ManifestPinningOptions Build(Action<FlowOrchestratorBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFlowOrchestrator(builder =>
        {
            builder.UseInMemory();
            builder.UseInMemoryRuntime();
            configure(builder);
        });
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<ManifestPinningOptions>();
    }
}
