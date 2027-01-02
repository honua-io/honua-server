// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Middleware;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

public sealed class TenantStatusEnforcementMiddlewareTests
{
    [UnitTest]
    public async Task InvokeAsync_SuspendedTenant_Returns403AndDoesNotCallNext()
    {
        var nextCalled = false;
        var middleware = new TenantStatusEnforcementMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = CreateContext("acme", TenantStatus.Suspended);
        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        nextCalled.Should().BeFalse("a suspended tenant must be blocked before reaching the handler");
        var problem = await ReadProblemAsync(context);
        problem.GetProperty("code").GetString().Should().Be("tenant_suspended");
        problem.GetProperty("correlationId").GetString().Should().Be(context.TraceIdentifier);
    }

    [UnitTest]
    public async Task InvokeAsync_DeletedTenant_Returns403()
    {
        var middleware = new TenantStatusEnforcementMiddleware(_ => Task.CompletedTask);

        var context = CreateContext("acme", TenantStatus.Deleted);
        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var problem = await ReadProblemAsync(context);
        problem.GetProperty("code").GetString().Should().Be("tenant_deleted");
    }

    [UnitTest]
    public async Task InvokeAsync_ActiveTenant_PassesThrough()
    {
        var nextCalled = false;
        var middleware = new TenantStatusEnforcementMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = CreateContext("acme", TenantStatus.Active);
        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task InvokeAsync_UnmanagedTenant_PassesThrough()
    {
        var nextCalled = false;
        var middleware = new TenantStatusEnforcementMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        // "public" tenant resolved but not present in the catalog -> unmanaged -> allowed.
        var context = CreateContext("public", catalogTenant: null);
        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Deleted)]
    public async Task InvokeAsync_TenantIndependentEndpoint_BypassesTenantStatus(TenantStatus status)
    {
        var nextCalled = false;
        var middleware = new TenantStatusEnforcementMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = CreateContext("acme", status);
        context.SetEndpoint(new Endpoint(null,
            new EndpointMetadataCollection(TenantIndependentControlPlaneMetadata.Instance), "probe"));

        await middleware.InvokeAsync(context);

        nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task AddPostgresSharedState_WithSystemDataSource_ReplacesInMemoryTenantCatalog()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=honua;Username=honua;Password=honua");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IExecutionJobSecretProtector>(static provider => new DataProtectionExecutionJobSecrets(provider));
        services.AddSingleton(dataSource);
        services.AddHonuaTenantLifecycle();
        services.AddPostgresSharedState(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ITenantCatalog>().Should().NotBeOfType<InMemoryTenantCatalog>();
    }

    private static DefaultHttpContext CreateContext(string tenantId, TenantStatus catalogStatus)
        => CreateContext(tenantId, new TenantRecord
        {
            TenantId = tenantId,
            DisplayName = tenantId,
            Status = catalogStatus,
        });

    private static DefaultHttpContext CreateContext(string tenantId, TenantRecord? catalogTenant)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Response.StatusCode = StatusCodes.Status200OK;

        var catalog = new StubCatalog();
        if (catalogTenant is not null)
        {
            catalog.Add(catalogTenant);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantContext>(new StubTenantContext(tenantId));
        services.AddSingleton<ITenantCatalog>(catalog);
        context.RequestServices = services.BuildServiceProvider();

        return context;
    }

    private static async Task<JsonElement> ReadProblemAsync(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.Clone();
    }

    private sealed class StubCatalog : ITenantCatalog
    {
        private readonly ConcurrentDictionary<string, TenantRecord> _tenants =
            new(StringComparer.OrdinalIgnoreCase);

        public void Add(TenantRecord record) => _tenants[record.TenantId] = record;

        public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            _tenants.TryGetValue(tenantId, out var record);
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantRecord>>(_tenants.Values.ToList());

        public Task<bool> TryAddAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
            => Task.FromResult(_tenants.TryAdd(tenant.TenantId, tenant));

        public Task<TenantRecord?> UpdateAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
        {
            _tenants[tenant.TenantId] = tenant;
            return Task.FromResult<TenantRecord?>(tenant);
        }
    }

    private sealed class StubTenantContext(string? tenantId) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public TenantContextSource Source { get; } =
            tenantId is null ? TenantContextSource.Anonymous : TenantContextSource.Claim;

        public bool RequireTenantId(out string resolvedTenantId, out string? reason)
        {
            if (string.IsNullOrEmpty(TenantId))
            {
                resolvedTenantId = string.Empty;
                reason = "no tenant context resolved";
                return false;
            }

            resolvedTenantId = TenantId;
            reason = null;
            return true;
        }
    }
}
