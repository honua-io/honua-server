// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class PublishResultMaterializerTests
{
    private static readonly PublishResultSource InlineResult = new()
    {
        JobId = "job-1",
        ResultPackageId = "package-1",
        Artifact = new ArtifactRef
        {
            ArtifactId = "artifact-1",
            Kind = ArtifactKind.FeatureLayer,
            Label = "Result",
            Uri = "inline:job-1/artifact-1",
        },
    };

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public void ImportCommand_DifferentApprovers_ShareOneLedgerScopeAndTable()
    {
        var first = PublishResultMaterializer.ImportCommand(ApproverContext("alice"), InlineResult, targetSrid: 4326);
        var second = PublishResultMaterializer.ImportCommand(ApproverContext("bob"), InlineResult, targetSrid: 4326);

        second.ActorId.Should().Be(first.ActorId, "the import receipt guarding the shared table must be found by every approver");
        second.TenantId.Should().Be(first.TenantId);
        second.IntentId.Should().Be(first.IntentId);
        second.Table.Should().Be(first.Table);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public async Task ResolveConnectionIdAsync_FreshInstallWithoutPreRegisteredConnection_EnsuresBuiltInCatalogConnection()
    {
        var builtInId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var importedData = Substitute.For<IImportedDataConnection>();
        importedData.EnsureConnectionIdAsync(Arg.Any<CancellationToken>()).Returns(builtInId);
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<DataConnection>());
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua"
                })
                .Build())
            .AddSingleton(importedData)
            .AddSingleton(registry)
            .AddSingleton(Substitute.For<ISecureConnectionResolver>())
            .AddSingleton(Substitute.For<ICatalogConnectionIdentityMatcher>())
            .BuildServiceProvider();

        var resolved = await PublishResultMaterializer.ResolveConnectionIdAsync(
            services, requested: null, CancellationToken.None);

        resolved.Should().Be(builtInId.ToString("D"));
        await importedData.Received(1).EnsureConnectionIdAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public async Task ResolveConnectionIdAsync_RegistryFailure_ThrowsStoreUnavailableNotPreconditionFailed()
    {
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("registry unavailable"));
        var services = BuildCatalogDiscoveryServices(registry, Substitute.For<ISecureConnectionResolver>());

        var act = () => PublishResultMaterializer.ResolveConnectionIdAsync(
            services, requested: null, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingStoreUnavailableException>();
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public async Task ResolveConnectionIdAsync_SecretStoreFailure_ThrowsStoreUnavailableNotPreconditionFailed()
    {
        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetActiveConnectionsAsync(Arg.Any<CancellationToken>())
            .Returns([new DataConnection { Name = "catalog", IsActive = true }]);
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("catalog", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("secret store offline"));
        var services = BuildCatalogDiscoveryServices(registry, resolver);

        var act = () => PublishResultMaterializer.ResolveConnectionIdAsync(
            services, requested: null, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingStoreUnavailableException>();
    }

    private static ServiceProvider BuildCatalogDiscoveryServices(
        ISecureConnectionRegistry registry,
        ISecureConnectionResolver resolver)
        => new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua"
                })
                .Build())
            .AddSingleton(registry)
            .AddSingleton(resolver)
            .AddSingleton(Substitute.For<ICatalogConnectionIdentityMatcher>())
            .BuildServiceProvider();

    private static Microsoft.AspNetCore.Http.DefaultHttpContext ApproverContext(string approver)
        => McpTestFactory.AuthenticatedHttpContextWithServices(
            services => services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-a")),
            user: approver);

    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public TenantContextSource Source => TenantContextSource.Claim;

        public bool RequireTenantId(out string outTenantId, out string? reason)
        {
            outTenantId = TenantId!;
            reason = null;
            return true;
        }
    }
}
