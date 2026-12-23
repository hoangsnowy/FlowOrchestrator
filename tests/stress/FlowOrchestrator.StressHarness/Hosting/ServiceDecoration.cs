using Microsoft.Extensions.DependencyInjection;

namespace FlowOrchestrator.StressHarness.Hosting;

/// <summary>
/// Minimal decorator registration: replaces every registration of a service type
/// with one that builds the original and wraps it, keeping the original lifetime.
/// </summary>
internal static class ServiceDecoration
{
    /// <summary>Wraps every existing <typeparamref name="TService"/> registration.</summary>
    /// <typeparam name="TService">The service type to decorate.</typeparam>
    /// <param name="services">The service collection, after the library registered its services.</param>
    /// <param name="decorate">Builds the decorator around the original instance.</param>
    /// <returns>The number of registrations decorated (0 means the library did not register the type).</returns>
    public static int Decorate<TService>(IServiceCollection services, Func<IServiceProvider, TService, TService> decorate)
        where TService : class
    {
        var decorated = 0;
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(TService) || descriptor.IsKeyedService)
            {
                continue;
            }

            var original = descriptor;
            services[i] = ServiceDescriptor.Describe(
                typeof(TService),
                sp => decorate(sp, (TService)CreateOriginal(sp, original)),
                original.Lifetime);
            decorated++;
        }

        return decorated;
    }

    private static object CreateOriginal(IServiceProvider sp, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is { } instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return factory(sp);
        }

        return ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
    }
}
