// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public sealed class RegisteredRasterStyleTests
{
    private const int LayerId = 27483;
    private const string CircleStyle =
        """[{"id":"trees","type":"circle","paint":{"circle-radius":7,"circle-color":"#0f0"}}]""";

    private readonly ILayerStyleCatalog _catalog = Substitute.For<ILayerStyleCatalog, IRegisteredLayerStyleLookup, IRegisteredStylePolicyLookup>();
    private readonly ISecureConnectionRegistry _registry = Substitute.For<ISecureConnectionRegistry>();

    [UnitTest]
    public async Task PrepareRasterStyleAsync_RegisteredStyle_UsesTheBatchAndDefersProviderResolution()
    {
        var lookup = (IRegisteredLayerStyleLookup)_catalog;
        var style = new LayerStyleDefinition { LayerId = LayerId, MapLibreStyleJson = CircleStyle };
        lookup.TryGetRegisteredLayerStyleAsync(new LayerRegistration(_registry, "db"), LayerId, CancellationToken.None)
            .Returns(new RegisteredLayerStyle(style, null));

        var (plan, query) = await RasterMapRenderingPipeline.PrepareRasterStyleAsync(
            Sources(), CreateLayer(), CancellationToken.None);

        plan.SimpleCircleStyle!.Radius.Should().Be(7);
        query!.Style.Should().BeSameAs(style);
        await _catalog.DidNotReceiveWithAnyArgs().GetLayerStyleAsync(default, default);
        _registry.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task PrepareRasterStyleAsync_DeclinedBatch_ResolvesCatalogAndLeavesBindingToTheCaller()
    {
        var style = new LayerStyleDefinition { LayerId = LayerId, MapLibreStyleJson = CircleStyle };
        _catalog.GetLayerStyleAsync(LayerId, CancellationToken.None).Returns(style);

        var (plan, query) = await RasterMapRenderingPipeline.PrepareRasterStyleAsync(
            Sources(), CreateLayer(), CancellationToken.None);

        plan.SimpleCircleStyle!.Radius.Should().Be(7);
        query.Should().BeNull();
        await _catalog.Received(1).GetLayerStyleAsync(LayerId, CancellationToken.None);
    }

    [UnitTest]
    public async Task PrepareRasterStyleAsync_SavedDrawingInfo_TakesPriorityWithoutCatalogOrRegistryReads()
    {
        var converter = Substitute.For<IGeoServicesStyleConverter>();
        converter.Convert(default, default, string.Empty, default)
            .ReturnsForAnyArgs(new GeoServicesStyleConversionResult(CircleStyle, []));
        var layer = CreateLayer();
        using var document = JsonDocument.Parse("""{"renderer":{"type":"simple"}}""");
        var resource = layer.Resource with
        {
            Extensions = new Dictionary<string, JsonElement> { ["geoservices:drawingInfo"] = document.RootElement }
        };

        var (plan, query) = await RasterMapRenderingPipeline.PrepareRasterStyleAsync(
            Sources(converter), layer with { Resource = resource }, CancellationToken.None);

        plan.SimpleCircleStyle!.Radius.Should().Be(7);
        query.Should().BeNull();
        _catalog.ReceivedCalls().Should().BeEmpty();
        _registry.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task TryPrepareCallerStyleAsync_RolelessCaller_UsesEveryPublishingService()
    {
        var layer = CreateLayer();
        var store = Substitute.For<IFieldMaskPolicyStore, IRegisteredLayerPolicyLookup>();
        var masks = CreateMasks(layer, new DefaultHttpContext(), store);
        var lookup = (IRegisteredStylePolicyLookup)_catalog;
        var style = new LayerStyleDefinition { LayerId = LayerId, MapLibreStyleJson = CircleStyle };
        lookup.TryGetStyleWithPoliciesAsync(_registry, Arg.Is<RegisteredStylePolicyQuery>(q =>
                q.LayerId == LayerId && q.Masks == store && q.Scope.ConnectionId == "db" &&
                q.Scope.Layer == "trees" && q.Scope.Services.Contains("maps") && q.Scope.Services.Contains("second")),
            CancellationToken.None).Returns(call =>
            {
                call.Arg<RegisteredStylePolicyQuery>().ApplyPolicies([]);
                return new RegisteredLayerStyle(style, null);
            });

        var prepared = await RasterMapRenderingPipeline.TryPrepareCallerStyleAsync(
            Sources() with { Masks = masks }, layer, CancellationToken.None);

        prepared!.Resource.Should().BeSameAs(layer.Resource);
        prepared.Style.Plan.SimpleCircleStyle!.Radius.Should().Be(7);
        prepared.Style.Query!.Style.Should().BeSameAs(style);
        _registry.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task TryPrepareCallerStyleAsync_StyleWithoutPolicyCheck_Declines()
    {
        var layer = CreateLayer();
        var masks = CreateMasks(layer, new DefaultHttpContext(), Substitute.For<IFieldMaskPolicyStore>());
        var lookup = (IRegisteredStylePolicyLookup)_catalog;
        lookup.TryGetStyleWithPoliciesAsync(_registry, Arg.Any<RegisteredStylePolicyQuery>(), CancellationToken.None)
            .Returns(new RegisteredLayerStyle(null, null));

        var prepared = await RasterMapRenderingPipeline.TryPrepareCallerStyleAsync(
            Sources() with { Masks = masks }, layer, CancellationToken.None);

        prepared.Should().BeNull();
        await lookup.Received(1).TryGetStyleWithPoliciesAsync(_registry, Arg.Any<RegisteredStylePolicyQuery>(), CancellationToken.None);
    }

    [UnitTest]
    public async Task TryPrepareCallerStyleAsync_NamedRoleOrNoRequest_DoesNotReadStyle()
    {
        var layer = CreateLayer();
        var store = Substitute.For<IFieldMaskPolicyStore, IRegisteredLayerPolicyLookup>();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "reader")], "test"))
        };
        foreach (var request in new HttpContext?[] { context, null })
        {
            var sources = Sources() with { Masks = CreateMasks(layer, request, store) };
            var prepared = await RasterMapRenderingPipeline.TryPrepareCallerStyleAsync(
                sources, layer, CancellationToken.None);
            prepared.Should().BeNull();
        }

        _catalog.ReceivedCalls().Should().BeEmpty();
        _registry.ReceivedCalls().Should().BeEmpty();
    }

    private static FieldMaskSource CreateMasks(
        MetadataV2ServiceLayerTriple layer, HttpContext? context, IFieldMaskPolicyStore store)
    {
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(CancellationToken.None).Returns(layer.Snapshot!);
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        return new FieldMaskSource(accessor, store, graph, Options.Create(new RbacOptions()), NullLogger<FieldMaskSource>.Instance);
    }

    private RasterStyleSources Sources(IGeoServicesStyleConverter? converter = null)
        => new(_catalog, converter, new FeatureProviderQueryRouter(_registry, Substitute.For<IFeatureDataProviderRegistry>()));

    private static MetadataV2ServiceLayerTriple CreateLayer()
    {
        static MetadataV2ObjectMetadata Named(string name) => new() { Name = name, Id = name };
        var service = new MetadataV2Service { Metadata = Named("maps") };
        var resource = new MetadataV2Object { Metadata = Named("trees") };
        var connection = new MetadataV2Connection { Metadata = Named("db"), Provider = "postgis" };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = Named("source"),
            ResourceId = "trees",
            ConnectionId = "db",
            StorageLayerId = LayerId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.trees"
        };
        var publication = new MetadataV2Layer
        {
            Metadata = Named("layer"),
            ServiceId = "maps",
            ResourceId = "trees",
            StorageBindingId = "source",
            Identifier = new MetadataV2LayerIdentifier { Value = "trees" }
        };
        var graph = new MetadataV2Graph
        {
            Environment = "test",
            Revision = 1,
            Services = [service, new MetadataV2Service { Metadata = Named("second") }],
            Resources = [resource],
            Connections = [connection],
            Publications = [publication, publication with { Metadata = Named("other"), ServiceId = "second" }],
            StorageBindings = [binding]
        };
        return new MetadataV2ServiceLayerTriple(service, publication, resource)
        {
            Snapshot = new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UtcNow),
            StorageLayerId = LayerId
        };
    }
}
