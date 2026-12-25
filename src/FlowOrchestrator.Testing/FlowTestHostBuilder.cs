using FlowOrchestrator.Core.Abstractions;
using FlowOrchestrator.Core.Configuration;
using FlowOrchestrator.Core.Execution;
using FlowOrchestrator.Core.Storage;
using FlowOrchestrator.InMemory;
using FlowOrchestrator.Testing.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlowOrchestrator.Testing;

/// <summary>
/// Fluent builder returned by <see cref="FlowTestHost.For{TFlow}"/>.
/// Each <c>With*</c> call mutates and returns the same builder; <see cref="BuildAsync"/>
/// finalises configuration, starts the in-process host, and returns a <see cref="FlowTestHost{TFlow}"/>
/// ready to receive triggers.
/// </summary>
/// <typeparam name="TFlow">The flow under test.</typeparam>
public sealed class FlowTestHostBuilder<TFlow> where TFlow : class, IFlowDefinition, new()
{
    private readonly List<Action<IServiceCollection>> _serviceConfigurations = new();
    private readonly List<Action<FlowOrchestratorBuilder>> _orchestratorConfigurations = new();
    private Action<ILoggingBuilder>? _loggingConfiguration;
    private FrozenTimeProvider? _frozenTimeProvider;
    private TimeSpan? _fastPollingMaxDelay;

    internal FlowTestHostBuilder() { }

    /// <summary>
    /// Registers <typeparamref name="THandler"/> as the handler for steps whose <c>type</c> equals <paramref name="stepType"/>.
    /// </summary>
    /// <typeparam name="THandler">Concrete handler class (constructor-injected via the host's DI).</typeparam>
    /// <param name="stepType">Manifest step type label that selects this handler.</param>
    public FlowTestHostBuilder<TFlow> WithHandler<THandler>(string stepType) where THandler : class
    {
        _serviceConfigurations.Add(services => services.AddStepHandler<THandler>(stepType));
        return this;
    }

    /// <summary>
    /// Registers <paramref name="instance"/> as the resolved value for <typeparamref name="TService"/>.
    /// </summary>
    /// <typeparam name="TService">The service contract to satisfy.</typeparam>
    /// <param name="instance">A fake or real implementation supplied by the test.</param>
    public FlowTestHostBuilder<TFlow> WithService<TService>(TService instance) where TService : class
    {
        _serviceConfigurations.Add(services => services.AddSingleton<TService>(instance));
        return this;
    }

    /// <summary>
    /// Registers <typeparamref name="TImpl"/> as the singleton implementation for <typeparamref name="TService"/>,
    /// resolving its constructor dependencies from the host's DI container.
    /// </summary>
    public FlowTestHostBuilder<TFlow> WithService<TService, TImpl>()
        where TImpl : class, TService
        where TService : class
    {
        _serviceConfigurations.Add(services => services.AddSingleton<TService, TImpl>());
        return this;
    }

    /// <summary>Configures the logging pipeline used by the host (defaults: silent).</summary>
    public FlowTestHostBuilder<TFlow> WithLogging(Action<ILoggingBuilder> configure)
    {
        _loggingConfiguration = configure;
        return this;
    }

    /// <summary>
    /// Freezes the clock used by the in-memory cron dispatcher to <paramref name="now"/>.
    /// Call <see cref="FlowTestHost{TFlow}.FastForwardAsync"/> to advance the frozen clock.
    /// </summary>
    /// <remarks>
    /// The cron dispatcher's internal <c>PeriodicTimer(1s)</c> still ticks in real time;
    /// tests must wait at least one real second after a fast-forward for the next tick to read the new clock value.
    /// </remarks>
    public FlowTestHostBuilder<TFlow> WithSystemClock(DateTimeOffset now)
    {
        _frozenTimeProvider = new FrozenTimeProvider(now);
        return this;
    }

    /// <summary>
    /// Clamps the delay parameter passed to <c>IStepDispatcher.ScheduleStepAsync</c>
    /// so polling steps re-execute almost immediately instead of waiting their manifest-declared interval.
    /// Default cap: 100ms.
    /// </summary>
    /// <remarks>
    /// Only the reschedule delay changes; the runtime store is the production InMemory store, so the
    /// execute-time claim guard ("dispatch many, execute once") and every other store behaviour — the
    /// When-clause evaluation trace of a skipped step included — are exactly what production runs. The
    /// engine releases a step's claim on the Pending path, so a polling step re-claims each attempt.
    /// </remarks>
    /// <param name="maxDelay">Maximum delay allowed; <see langword="null"/> selects the default 100ms.</param>
    public FlowTestHostBuilder<TFlow> WithFastPolling(TimeSpan? maxDelay = null)
    {
        _fastPollingMaxDelay = maxDelay ?? TimeSpan.FromMilliseconds(100);
        return this;
    }

    /// <summary>
    /// Escape hatch for advanced configuration on the underlying <see cref="FlowOrchestratorBuilder"/>
    /// (e.g. enabling event persistence, tweaking retention, replacing services beyond <c>WithService</c>).
    /// </summary>
    public FlowTestHostBuilder<TFlow> WithCustomConfiguration(Action<FlowOrchestratorBuilder> configure)
    {
        _orchestratorConfigurations.Add(configure);
        return this;
    }

    /// <summary>
    /// Constructs the in-process host, starts hosted services, and returns a <see cref="FlowTestHost{TFlow}"/>
    /// ready to receive triggers.
    /// </summary>
    public Task<FlowTestHost<TFlow>> BuildAsync() => BuildOverAsync(previous: null, clock: null);

    /// <summary>Builds and starts the host, over the stores of the one it replaces if there is one.</summary>
    /// <param name="previous">Services of the host that is replaced; its stores hold the runs in flight.</param>
    /// <param name="clock">The frozen clock of that host. It goes on, set to the time of this builder's own clock if there is one.</param>
    /// <returns>The running host.</returns>
    internal async Task<FlowTestHost<TFlow>> BuildOverAsync(IServiceProvider? previous, FrozenTimeProvider? clock)
    {
        if (previous is not null && _frozenTimeProvider is { } own)
        {
            if (clock is null)
            {
                throw new InvalidOperationException("The host that is replaced runs on the system clock, and so do its stores. Call WithSystemClock on the first host too.");
            }

            // The stores were built with the clock of the first host, so it is that one which has to show the new time.
            clock.Advance(own.GetUtcNow() - clock.GetUtcNow());
        }

        _frozenTimeProvider = clock ?? _frozenTimeProvider;
        var hostBuilder = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                _loggingConfiguration?.Invoke(logging);
            })
            .ConfigureServices(services =>
            {
                if (_frozenTimeProvider is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_frozenTimeProvider));
                }

                services.AddFlowOrchestrator(opts =>
                {
                    opts.UseInMemory();
                    opts.UseInMemoryRuntime();
                    opts.AddFlow<TFlow>();

                    foreach (var configure in _orchestratorConfigurations)
                    {
                        configure(opts);
                    }
                });

                if (previous is not null)
                {
                    TakeOverStores(services, previous);
                }

                foreach (var configure in _serviceConfigurations)
                {
                    configure(services);
                }

                if (_fastPollingMaxDelay is { } cap)
                {
                    var existing = services.LastOrDefault(d => d.ServiceType == typeof(IStepDispatcher))
                        ?? throw new InvalidOperationException(
                            "WithFastPolling: no IStepDispatcher registered. Did UseInMemoryRuntime() get suppressed?");
                    services.Remove(existing);
                    services.AddSingleton<IStepDispatcher>(sp =>
                    {
                        IStepDispatcher inner;
                        if (existing.ImplementationFactory is { } factory)
                        {
                            inner = (IStepDispatcher)factory(sp);
                        }
                        else if (existing.ImplementationInstance is IStepDispatcher instance)
                        {
                            inner = instance;
                        }
                        else if (existing.ImplementationType is { } implType)
                        {
                            inner = (IStepDispatcher)ActivatorUtilities.CreateInstance(sp, implType);
                        }
                        else
                        {
                            throw new InvalidOperationException(
                                "WithFastPolling: existing IStepDispatcher descriptor has no implementation to wrap.");
                        }
                        return new FastPollingStepDispatcher(inner, cap);
                    });
                }
            });

        var host = hostBuilder.Build();
        await host.StartAsync().ConfigureAwait(false);
        return new FlowTestHost<TFlow>(host, _frozenTimeProvider);
    }

    /// <summary>The stores, which outlive a process in production. Resolved by their public interfaces, so any backend will do.</summary>
    private static readonly Type[] Stores =
    [
        typeof(IFlowStore), typeof(IFlowRunStore), typeof(IFlowRunRuntimeStore), typeof(IFlowRunControlStore), typeof(IFlowManifestPinStore), typeof(IOutputsRepository),
        typeof(IFlowSignalStore), typeof(IFlowServerStore), typeof(IFlowScheduleStateStore), typeof(IFlowRetentionStore)
    ];

    private static void TakeOverStores(IServiceCollection services, IServiceProvider previous)
    {
        foreach (var type in Stores)
        {
            services.RemoveAll(type);
            foreach (var store in previous.GetServices(type).Where(static store => store is not null))
            {
                services.Add(ServiceDescriptor.Singleton(type, store!));
            }
        }
    }
}
