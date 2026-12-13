using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Server.Hosting;

public static class LakonaGameGeneratedServiceRegistrationDiscovery
{
    public static void RegisterDiscovered(IServiceCollection services, Assembly applicationAssembly)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(applicationAssembly);
        var registrations = applicationAssembly.GetTypes()
            .Where(static type => typeof(ILakonaGameGeneratedServiceRegistration).IsAssignableFrom(type)
                && !type.IsAbstract
                && !type.IsInterface
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (var type in registrations)
        {
            var registration = (ILakonaGameGeneratedServiceRegistration)Activator.CreateInstance(type)!;
            registration.Register(services);
        }
    }
}
