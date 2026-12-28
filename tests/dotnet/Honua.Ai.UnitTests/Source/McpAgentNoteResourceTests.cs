// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpAgentNoteResourceTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://layers/{layerId}/agents")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task LayerAgentNoteResource_AuthorizedCaller_ReturnsValidNoteExcludingMaskedFieldsAndDisabledProtocols()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("owner_ssn"));

        using var services = BuildAllowedServices(maskSource: maskSource);
        var surface = BuildSurface();

        var response = await surface.DispatchAsync(
            BuildAuthenticatedContext(services, tenantId: "tenant-a"),
            ReadResource("note-1", McpResourceUris.LayerAgentNoteUri("pub-parcels")),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var contents = response.Result!.Value.GetProperty("contents");
        contents[0].GetProperty("text").GetString().Should().Contain(McpUntrustedDataFrame.OpeningMarkerPrefix);

        var noteJson = contents[1].GetProperty("text").GetString()!;
        var note = JsonSerializer.Deserialize(noteJson, AgentNoteJsonContext.Default.AgentNoteDocument);
        note.Should().NotBeNull();
        AgentNoteValidator.Validate(note!).Should().BeEmpty();
        note!.Kind.Should().Be(AgentNoteConstants.LayerKind);
        note.LayerDetails!.Fields.Select(static f => f.Name).Should().Equal("objectid", "parcel_name");
        note.LayerDetails.Fields.Select(static f => f.Name).Should().NotContain(["owner_ssn", "hidden_internal"]);
        note.DeclaredCapabilities.Should().NotContain("protocol:Wfs20");
        note.Caveats.Should().Contain(c => c.Contains("Field-level masking"));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://layers/{layerId}/agents")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task LayerAgentNoteResource_EnforcesAnonymousTenantAndAccessPolicyBoundaries()
    {
        using var allowedServices = BuildAllowedServices(maskSource: null);
        using var deniedServices = BuildDeniedServices();
        var surface = BuildSurface();
        var uri = McpResourceUris.LayerAgentNoteUri("pub-parcels");

        var anonymous = await surface.DispatchAsync(
            BuildAnonymousContext(allowedServices, tenantId: "tenant-a"),
            ReadResource("note-anon", uri),
            CancellationToken.None);
        anonymous!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.Unauthenticated);

        var crossTenant = await surface.DispatchAsync(
            BuildAuthenticatedContext(allowedServices, tenantId: "tenant-b"),
            ReadResource("note-tenant", uri),
            CancellationToken.None);
        crossTenant!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);

        var denied = await surface.DispatchAsync(
            BuildAuthenticatedContext(deniedServices, tenantId: "tenant-a"),
            ReadResource("note-denied", uri),
            CancellationToken.None);
        denied!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.PermissionDenied);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://operations/{operationId}/agents")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task OperationAgentNoteResource_ReturnsLiveBuiltInProcessNoteAndRejectsUnknown()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        using var services = BuildAllowedServices(maskSource: null);
        var surface = new McpDataAccessSurface(
            [],
            [new OperationAgentNoteResource(jobService, NullLogger<OperationAgentNoteResource>.Instance)],
            NullLogger<McpDataAccessSurface>.Instance);

        var knownProcessId = new BuiltInProcessCatalog().ListProcesses()[0].ProcessId;
        var response = await surface.DispatchAsync(
            BuildAuthenticatedContext(services, tenantId: "tenant-a"),
            ReadResource("op-1", McpResourceUris.OperationAgentNoteUri(knownProcessId)),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var noteJson = response.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!;
        var note = JsonSerializer.Deserialize(noteJson, AgentNoteJsonContext.Default.AgentNoteDocument);
        note.Should().NotBeNull();
        AgentNoteValidator.Validate(note!).Should().BeEmpty();
        note!.Kind.Should().Be(AgentNoteConstants.OperationKind);
        note.Id.Should().Be(knownProcessId);

        var missing = await surface.DispatchAsync(
            BuildAuthenticatedContext(services, tenantId: "tenant-a"),
            ReadResource("op-missing", McpResourceUris.OperationAgentNoteUri("does.not.exist")),
            CancellationToken.None);
        missing!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read honua://layers/{layerId}/agents")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task LayerAgentNoteResource_SameNameAcrossTenants_ResolvesCallersTenantWithoutShadowing()
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(BuildMultiTenantSameNameSnapshot());
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        var allowed = Honua.Core.Features.Security.Domain.AccessDecision.Allowed();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(allowed);
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Task.FromResult(allowed));
        using var services = new ServiceCollection()
            .AddSingleton(graphProvider)
            .AddSingleton(evaluator)
            .BuildServiceProvider();
        var surface = BuildSurface();

        foreach (var lookupKey in new[] { "parcels", "parcels:0" })
        {
            var uri = $"{McpResourceUris.LayersPrefix}{lookupKey}{McpResourceUris.AgentsSuffix}";
            var tenantAResp = await surface.DispatchAsync(
                BuildAuthenticatedContext(services, tenantId: "tenant-a"),
                ReadResource($"a-{lookupKey}", uri),
                CancellationToken.None);
            tenantAResp!.Error.Should().BeNull();
            DeserializeNote(tenantAResp).Id.Should().Be("pub-parcels-a");

            var tenantBResp = await surface.DispatchAsync(
                BuildAuthenticatedContext(services, tenantId: "tenant-b"),
                ReadResource($"b-{lookupKey}", uri),
                CancellationToken.None);
            tenantBResp!.Error.Should().BeNull();
            DeserializeNote(tenantBResp).Id.Should().Be("pub-parcels-b");
        }

        var crossTenantById = await surface.DispatchAsync(
            BuildAuthenticatedContext(services, tenantId: "tenant-b"),
            ReadResource("cross-id", McpResourceUris.LayerAgentNoteUri("pub-parcels-a")),
            CancellationToken.None);
        crossTenantById!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.NotFound);
    }

    private static AgentNoteDocument DeserializeNote(McpJsonRpcResponse response)
    {
        var noteJson = response.Result!.Value.GetProperty("contents")[1].GetProperty("text").GetString()!;
        var note = JsonSerializer.Deserialize(noteJson, AgentNoteJsonContext.Default.AgentNoteDocument);
        note.Should().NotBeNull();
        AgentNoteValidator.Validate(note!).Should().BeEmpty();
        return note!;
    }

    private static MetadataV2GraphSnapshot BuildMultiTenantSameNameSnapshot()
    {
        var (resA, svcA, pubA) = BuildTenantLayer("a", "tenant-a", "field_a");
        var (resB, svcB, pubB) = BuildTenantLayer("b", "tenant-b", "field_b");
        var graph = new MetadataV2Graph
        {
            Revision = 3,
            Resources = [resA, resB],
            Services = [svcA, svcB],
            Publications = [pubA, pubB],
        };
        return new MetadataV2GraphSnapshot(graph, "etag-3", DateTimeOffset.UtcNow);
    }

    private static (MetadataV2Object Resource, MetadataV2Service Service, MetadataV2Layer Publication) BuildTenantLayer(
        string suffix,
        string tenant,
        string tenantField)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-parcels-{suffix}", Name = "parcels", Tenant = tenant },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = tenantField, Type = MetadataV2FieldType.String, Nullable = true },
            ],
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"svc-parcels-{suffix}", Name = "parcels", Tenant = tenant },
            Protocols = [ServiceProtocols.OgcFeatures, ServiceProtocols.FeatureServer],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"pub-parcels-{suffix}", Name = "parcels", Tenant = tenant },
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id,
            LayerIndex = 0,
        };
        return (resource, service, publication);
    }

    private static McpDataAccessSurface BuildSurface() => new(
        [],
        [new LayerAgentNoteResource(NullLogger<LayerAgentNoteResource>.Instance)],
        NullLogger<McpDataAccessSurface>.Instance);

    private static ServiceProvider BuildAllowedServices(IFieldMaskSource? maskSource)
        => BuildServices(Honua.Core.Features.Security.Domain.AccessDecision.Allowed(), maskSource);

    private static ServiceProvider BuildDeniedServices()
        => BuildServices(Honua.Core.Features.Security.Domain.AccessDecision.Forbidden("forbidden"), maskSource: null);

    private static MetadataV2GraphSnapshot BuildSampleSnapshot()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels", Tenant = "tenant-a" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "parcel_name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "owner_ssn", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "hidden_internal", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true },
            ],
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-parcels", Name = "parcels", Tenant = "tenant-a" },
            Protocols = [ServiceProtocols.OgcFeatures, ServiceProtocols.FeatureServer, ServiceProtocols.Wfs20],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels", Name = "parcels", Tenant = "tenant-a" },
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id,
            LayerIndex = 0,
            DisabledProtocols = [ServiceProtocols.Wfs20],
        };
        var graph = new MetadataV2Graph { Revision = 2, Resources = [resource], Services = [service], Publications = [publication] };
        return new MetadataV2GraphSnapshot(graph, "etag-2", DateTimeOffset.UtcNow);
    }

    private static ServiceProvider BuildServices(
        Honua.Core.Features.Security.Domain.AccessDecision decision,
        IFieldMaskSource? maskSource)
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(BuildSampleSnapshot());
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(decision);
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(Task.FromResult(decision));

        var services = new ServiceCollection();
        services.AddSingleton(graphProvider);
        services.AddSingleton(evaluator);
        if (maskSource is not null)
        {
            services.AddSingleton(maskSource);
        }

        return services.BuildServiceProvider();
    }

    private static CompositeServiceProvider CreateTenantScopedProvider(IServiceProvider services, string tenantId)
    {
        var tenantContext = new RequestTenantContext();
        tenantContext.Set(tenantId, TenantContextSource.Claim);
        var scopeServices = new ServiceCollection();
        scopeServices.AddSingleton<ITenantContext>(tenantContext);
        return new CompositeServiceProvider(scopeServices.BuildServiceProvider(), services);
    }

    private static DefaultHttpContext BuildAnonymousContext(IServiceProvider services, string tenantId)
        => new() { RequestServices = CreateTenantScopedProvider(services, tenantId) };

    private static DefaultHttpContext BuildAuthenticatedContext(IServiceProvider services, string tenantId)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim(ClaimTypes.Name, "user-1"),
                new Claim(CanonicalSecurityActor.EffectiveTenantClaim, tenantId),
            ],
            authenticationType: "TestAuth");
        identity.FindFirst(CanonicalSecurityActor.EffectiveTenantClaim)!
            .Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;

        return new DefaultHttpContext
        {
            RequestServices = CreateTenantScopedProvider(services, tenantId),
            User = new ClaimsPrincipal(identity),
        };
    }

    private static McpJsonRpcRequest ReadResource(string id, string uri)
    {
        using var doc = JsonDocument.Parse($$"""{"jsonrpc":"2.0","id":"{{id}}","method":"resources/read","params":{"uri":"{{uri}}" } }""");
        return doc.RootElement.Deserialize(McpJsonContext.Default.McpJsonRpcRequest)!;
    }

    private sealed class CompositeServiceProvider(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => primary.GetService(serviceType) ?? fallback.GetService(serviceType);
    }
}
