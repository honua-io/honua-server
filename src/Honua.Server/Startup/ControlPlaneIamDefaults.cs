// Registration ordering: the durable PostgresRoleStore (registered in
// AddPostgreSqlServices via RegisterInfrastructureServices, earlier in Program.cs) must
// not be shadowed by a later unconditional AddSingleton<IRoleStore, InMemory...>. Using
// TryAdd makes the in-memory store a true default that durable providers override.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Startup;

internal static class ControlPlaneIamDefaults
{
    public static IServiceCollection AddInMemoryControlPlaneIamDefaults(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<OidcRuntimeProviderRegistry>();
        services.TryAddSingleton<IOidcRuntimeProviderSource>(static provider =>
            provider.GetRequiredService<OidcRuntimeProviderRegistry>());
        services.TryAddSingleton<IOidcProviderStore, InMemoryOidcProviderStore>();

        // The in-memory user store backs both the admin IUserStore surface and the SCIM
        // provisioning surface (IScimUserStore). Register the concrete singleton once
        // and project all three contracts onto the SAME instance so SCIM-provisioned users
        // are visible to the admin endpoints and group->role sync mutates a single record set.
        // These are no-database/test defaults only: on Postgres profiles the durable
        // PostgresUserStore / PostgresScimGroupStore registered earlier by
        // AddPostgreSqlServices win, making managed-identity membership shared
        // across replicas and restarts.
        services.TryAddSingleton<InMemoryUserStore>();
        services.TryAddSingleton<IUserStore>(static sp => sp.GetRequiredService<InMemoryUserStore>());
        services.TryAddSingleton<ILocalUserStore>(static sp => sp.GetRequiredService<InMemoryUserStore>());
        services.TryAddSingleton<IScimUserStore>(static sp => sp.GetRequiredService<InMemoryUserStore>());
        services.TryAddSingleton<IScimGroupStore>(static sp =>
            new InMemoryScimGroupStore(sp.GetRequiredService<InMemoryUserStore>()));

        // Deferred workflow and approval lanes use this provider-overridable seam to replace
        // the role claims captured at publication/submission with the managed identity's
        // CURRENT roles. Providers registered earlier win; identities not mirrored into the
        // managed-user store explicitly fall back to their documented durable snapshot.
        services.TryAddSingleton<IPrincipalMembershipSource, ManagedUserPrincipalMembershipSource>();

        services.TryAddSingleton<IRoleStore, InMemoryRoleStore>();
        services.TryAddSingleton<Honua.Core.Features.Admin.Abstractions.IRuntimeCorsSettingsStore, InMemoryRuntimeCorsSettingsStore>();
        services.TryAddSingleton<Honua.Core.Features.Admin.Abstractions.IRuntimeServerSettingsStore, InMemoryRuntimeServerSettingsStore>();
        services.AddHostedService<Honua.Server.Features.Admin.RuntimeServerSettingsStartupHydrator>();

        return services;
    }
}
