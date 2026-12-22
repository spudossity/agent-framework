using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgentSdk.Sessions;

public static class SessionServiceCollectionExtensions
{
    public static IServiceCollection AddInMemorySessionStore(
        this IServiceCollection services,
        Action<SessionStoreOptions>? configure = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        return services.AddSessionStore<InMemorySessionStore>(configure);
    }

    public static IServiceCollection AddSessionStore<TStore>(
        this IServiceCollection services,
        Action<SessionStoreOptions>? configure = null)
        where TStore : class, ISessionStore
    {
        var options = new SessionStoreOptions();
        configure?.Invoke(options);
        options.Validate();
        services.RemoveAll<SessionStoreOptions>();
        services.AddSingleton(options);
        services.RemoveAll<ISessionStore>();
        services.AddSingleton<ISessionStore, TStore>();
        return services;
    }
}
