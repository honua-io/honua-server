// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Drafts;
using Honua.Core.Features.Studio.Services;
using Honua.Core.Features.Studio.Services.Bridging;
using Honua.Core.Features.Styling.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Core.Features.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudioPackageLifecycle(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);

        // ADR-0076: the deterministic map/app draft factories
        // that replaced the retired server-side generation families. Registered
        // here so every host that composes the Studio slice can create drafts.
        services.AddStudioDraftFactories();

        services.TryAddSingleton<IStudioPackageStore, InMemoryStudioPackageStore>();
        services.TryAddScoped<ISharedStyleConsumerIndex, StoreSharedStyleConsumerIndex>();
        services.TryAddScoped<IStudioSourceReferenceIndex, StoreStudioSourceReferenceIndex>();
        // ADR-0069: the catalog decides at resolve time which family
        // persistence bridges are available (native forms/analysis stores may be registered
        // before or after this call depending on the host), and the lifecycle service and
        // family registry consume it to route the form/analysis families through their native
        // stores.
        services.TryAddScoped<StudioFamilyPersistenceBridgeCatalog>();
        services.TryAddScoped<StudioPackageFamilyRegistry>();
        services.TryAddScoped<IStudioPackageValidator, StudioPackageValidator>();
        services.TryAddScoped<IStudioPackageLifecycleService, StudioPackageLifecycleService>();
        // StudioAuthorizationService enforces the OAuth scope ceiling itself,
        // so the Studio slice must be able to resolve a scope authorizer even in a host that does
        // not run Honua.Server's authentication registration. TryAdd leaves the server's own
        // AddSingleton registration authoritative wherever it also runs.
        services.TryAddSingleton<Honua.Core.Features.Authorization.Abstractions.IOperatorScopeAuthorizer, OperatorScopeAuthorizer>();
        services.TryAddScoped<IStudioAuthorizationService, StudioAuthorizationService>();

        var optionsBuilder = services.AddOptions<StudioEndUserAuthorizationOptions>();

        // Admin-role recognition: bind from the same Oidc:*
        // config key OidcAuthenticationOptions.AdminRoles reads, so StudioAuthorizationService
        // recognizes configured OIDC admin-role aliases (for example "administrator") without
        // Honua.Core referencing Honua.Hosting's OidcAuthenticationOptions type. See
        // AdminRoleOptions for the full rationale.
        var adminRoleOptionsBuilder = services.AddOptions<AdminRoleOptions>();

        // Tenant ownership: bind from the same MultiTenancy config section
        // TenantContextOptions reads, so the Core-level tenant boundary agrees with the
        // resolution middleware on the default tenant and the multi-tenant admin roles. See
        // TenantIsolationOptions for the full rationale.
        var tenantIsolationOptionsBuilder = services.AddOptions<TenantIsolationOptions>();
        if (configuration is not null)
        {
            optionsBuilder.Bind(configuration.GetSection(StudioEndUserAuthorizationOptions.SectionName));
            adminRoleOptionsBuilder.Bind(configuration.GetSection(AdminRoleOptions.SectionName));
            tenantIsolationOptionsBuilder.Bind(configuration.GetSection(TenantIsolationOptions.SectionName));
        }

        return services;
    }
}
