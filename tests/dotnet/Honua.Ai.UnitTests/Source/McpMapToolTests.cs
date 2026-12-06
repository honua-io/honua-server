// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Studio;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.Core.Features.Authorization.Abstractions;
using CoreCatalogSourceIdentity = Honua.Core.Features.Studio.Domain.StudioCatalogSourceIdentity;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpMapToolTests
{
    private const string ServiceId = "svc-parcels";
    private const string ServiceName = "Parcels";
    private const string ResourceId = "res-parcels";
    private const int LayerIndex = 0;
    private const int StorageLayerId = 42;

    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("svc-parcels", 0, "svc-parcels/0")]
    [InlineData("svc/Harbor:O'ahu!*()", 12, "svc%2FHarbor%3AO'ahu!*()/12")]
    [InlineData("Mānoa 50%", 3, "M%C4%81noa%2050%25/3")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void CatalogIdentity_MatchesExistingStudioUriComponentContract(string serviceId, int serviceLayerIndex, string expected)
    {
        StudioCatalogSourceIdentity.Create(serviceId, serviceLayerIndex).Should().Be(expected);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void CatalogIdentity_PublishedUnicodeServiceName_FitsTheLayerSourceSchema()
    {
        var serviceId = "svc-publish-" + new string('\u4e00', 64);
        var sourceId = StudioCatalogSourceIdentity.Create(serviceId, int.MaxValue);
        var schemaMax = StudioMcpSchemas.AddLayerArgumentSchema
            .GetProperty("properties")
            .GetProperty("layer")
            .GetProperty("properties")
            .GetProperty("sourceId")
            .GetProperty("maxLength")
            .GetInt32();

        schemaMax.Should().Be(CoreCatalogSourceIdentity.MaxLength);
        sourceId.Should().StartWith("svc-publish-");
        sourceId.Should().EndWith("/" + int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sourceId.Length.Should().BeLessOrEqualTo(schemaMax);
        sourceId.Should().Be(CoreCatalogSourceIdentity.Create(serviceId, int.MaxValue));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void CatalogIdentity_LongerUnicodeServices_StayInsideTheSchemaWithoutColliding()
    {
        var first = new string('\u4e00', 80);
        var second = new string('\u4e8c', 80);
        var firstLayer = StudioCatalogSourceIdentity.Create(first, 1);
        var secondLayer = StudioCatalogSourceIdentity.Create(second, 1);
        var otherLayer = StudioCatalogSourceIdentity.Create(first, 2);
        var limit = CoreCatalogSourceIdentity.MaxLength;

        firstLayer.Length.Should().BeLessOrEqualTo(limit);
        secondLayer.Length.Should().BeLessOrEqualTo(limit);
        otherLayer.Length.Should().BeLessOrEqualTo(limit);
        firstLayer.Should().Be(Uri.EscapeDataString(first) + "/1");
        secondLayer.Should().Be(Uri.EscapeDataString(second) + "/1");
        otherLayer.Should().Be(Uri.EscapeDataString(first) + "/2");
        firstLayer.Should().NotBe(secondLayer);
        firstLayer.Should().NotBe(otherLayer);

        var oversized = new string('\u4e00', (CoreCatalogSourceIdentity.MaxLength / 9) + 2);
        CoreCatalogSourceIdentity.TryCreate(oversized, 0, out _).Should().BeFalse();
        var create = () => CoreCatalogSourceIdentity.Create(oversized, 0);
        create.Should().Throw<ArgumentException>();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_DeniedResourcePolicy_DoesNotReadFeatures(bool countOnly, bool servicePolicy)
    {
        var policy = new AccessPolicy { AllowedRoles = ["restricted-data-reader"] };
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(42L);
        using var services = BuildServices(reader: reader, accessPolicy: servicePolicy ? null : policy, servicePolicy: servicePolicy ? policy : null);
        var context = AuthenticatedContext(services);
        var graph = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync();
        var resource = graph.Graph.Resources.Single();
        var service = graph.Graph.Services.Single();
        var restDenial = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, service);
        restDenial.Should().NotBeNull("the identical REST layer access check must deny this principal");

        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("gav-policy", QueryFeaturesTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"returnCountOnly":{{(countOnly ? "true" : "false")}}}"""),
            CancellationToken.None);

        response!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue(
            "MCP must enforce the same resource policy as REST before calling the reader");
        await reader.DidNotReceive().CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.DidNotReceive().QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_DeniedPolicy_OmitsRestrictedLayerAndCount()
    {
        using var services = BuildServices(accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] });
        var response = await BuildSurface().DispatchAsync(AuthenticatedContext(services),
            ToolCall("denied-list", ListLayersTool.ToolName, "{}"), CancellationToken.None);
        response!.Error.Should().BeNull();
        var result = response.Result!.Value.GetProperty("structuredContent");
        result.GetProperty("layers").GetArrayLength().Should().Be(0);
        result.GetProperty("totalCount").GetInt32().Should().Be(0);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_DeniedPolicy_DoesNotExposeMetadataOrReadCount(bool includeRowCount)
    {
        var reader = Substitute.For<IFeatureReader>();
        using var services = BuildServices(reader: reader, accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] });
        var response = await BuildSurface().DispatchAsync(AuthenticatedContext(services),
            ToolCall("denied-describe", DescribeLayerTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"includeRowCount":{{(includeRowCount ? "true" : "false")}}}"""),
            CancellationToken.None);
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("code").GetString().Should().Be("permission_denied");
        await reader.DidNotReceiveWithAnyArgs().CountAsync(default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_AllowedResourceRole_ReturnsCount()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(42L);
        using var services = BuildServices(reader: reader, accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] });
        var context = AuthenticatedContext(services);
        context.User.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "restricted-reader")]));
        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("allowed-count", QueryFeaturesTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"returnCountOnly":true}"""),
            CancellationToken.None);
        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("count").GetInt64().Should().Be(42);
        await reader.Received(1).CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("default", "honua_describe_layer")]
    [InlineData("configure", "honua_render_map")]
    [InlineData("setup", "honua_render_map")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/list")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/list")]
    public async Task ToolsList_SelectedViewIncludesCatalogQueryAndItsMapCapabilities(string view, string capability)
    {
        var surface = BuildSurface();
        var context = AuthenticatedContext(BuildServices());
        context.Request.Headers[McpWorkflowViewNegotiation.ViewHeaderName] = view;

        var response = await surface.DispatchAsync(
            context,
            ListToolsRequest("list-1"),
            CancellationToken.None);

        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var names = response.Result!.Value.GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToArray();

        names.Should().Contain([
            ListLayersTool.ToolName,
            QueryFeaturesTool.ToolName,
            capability
        ]);
        if (view == McpWorkflowViewCatalog.DefaultViewName)
            names.Should().NotContain(RenderMapTool.ToolName);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ListLayers_ReturnsPublishedLayers()
    {
        var surface = BuildSurface();

        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("layers-1", ListLayersTool.ToolName, "{}"),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("layerCount").GetInt32().Should().Be(1);
        var layer = structured.GetProperty("layers")[0];
        layer.GetProperty("serviceId").GetString().Should().Be(ServiceId);
        layer.GetProperty("serviceLayerIndex").GetInt32().Should().Be(LayerIndex);
        layer.GetProperty("studioSourceId").GetString().Should().Be("svc-parcels/0");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.ListLayersOutputSchema);
        layer.GetProperty("geometryType").GetString().Should().Be(nameof(MetadataV2GeometryType.Polygon));
        layer.GetProperty("extent").GetProperty("minX").GetDouble().Should().Be(-10);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_ProtocolPublications_CountAndPageUniqueLayerIdentities()
    {
        var graph = await MultiProtocolLayerGraphAsync();
        var publication = graph.Publications[0];
        graph = graph with
        {
            Services = [.. graph.Services, graph.Services[0] with
            {
                Metadata = graph.Services[0].Metadata with { Id = "svc-other" }
            }],
            Publications = [.. graph.Publications,
                publication with
                {
                    Metadata = publication.Metadata with { Id = "pub-second-layer" },
                    Identifier = publication.Identifier with { Value = "1" }
                },
                publication with
                {
                    Metadata = publication.Metadata with { Id = "pub-other-service" },
                    ServiceId = "svc-other"
                }]
        };
        MetadataV2GraphValidator.Validate(graph).IsValid.Should().BeTrue();
        using var services = BuildServices(graphProvider: new TestMetadataV2GraphProvider(graph));
        var surface = BuildSurface();
        var identities = new List<string>();
        for (var offset = 0; offset < 3; offset++)
        {
            var response = await surface.DispatchAsync(AuthenticatedContext(services),
                ToolCall($"unique-page-{offset}", ListLayersTool.ToolName,
                    $$"""{"filter":"Parcels","limit":1,"offset":{{offset}}}"""), CancellationToken.None);
            var output = response!.Result!.Value.GetProperty("structuredContent");
            output.GetProperty("totalCount").GetInt32().Should().Be(3);
            output.GetProperty("layerCount").GetInt32().Should().Be(1);
            output.GetProperty("hasMore").GetBoolean().Should().Be(offset < 2);
            if (offset < 2)
            {
                output.GetProperty("nextOffset").GetInt32().Should().Be(offset + 1);
            }
            var layer = output.GetProperty("layers")[0];
            identities.Add($"{layer.GetProperty("serviceId").GetString()}/{layer.GetProperty("serviceLayerIndex").GetInt32()}");
        }
        identities.Should().Equal("svc-other/0", $"{ServiceId}/0", $"{ServiceId}/1");

        var filtered = await surface.DispatchAsync(AuthenticatedContext(services),
            ToolCall("unique-filter", ListLayersTool.ToolName, """{"filter":"svc-parcels"}"""), CancellationToken.None);
        filtered!.Result!.Value.GetProperty("structuredContent").GetProperty("totalCount").GetInt32().Should().Be(2);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_ProtocolPublications_AuthorizesEachBeforeDeduplication(bool firstAllowed, bool secondAllowed)
    {
        var graph = await MultiProtocolLayerGraphAsync(new AccessPolicy { AllowedRoles = ["restricted-reader"] });
        var resolver = Substitute.For<IPermissionResolver>();
        var grant = new PermissionGrant { Service = ServiceName, Layer = "Parcels Dataset", Operation = "metadata" };
        resolver.AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
                "Parcels Dataset", AuthorizationOperation.Metadata, true, Arg.Any<CancellationToken>())
            .Returns(firstAllowed ? PermissionDecision.Allow(grant) : PermissionDecision.NoMatch(),
                secondAllowed ? PermissionDecision.Allow(grant) : PermissionDecision.NoMatch());
        using var services = BuildServices(graphProvider: new TestMetadataV2GraphProvider(graph), permissionResolver: resolver);
        var context = AuthenticatedContext(services);
        context.User.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "scoped-reader")]));

        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("unique-authority", ListLayersTool.ToolName, "{}"), CancellationToken.None);

        var output = response!.Result!.Value.GetProperty("structuredContent");
        var expectedCount = firstAllowed || secondAllowed ? 1 : 0;
        output.GetProperty("totalCount").GetInt32().Should().Be(expectedCount);
        output.GetProperty("layers").GetArrayLength().Should().Be(expectedCount);
        await resolver.Received(2).AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
            "Parcels Dataset", AuthorizationOperation.Metadata, true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("title")]
    [InlineData("resource")]
    [InlineData("binding")]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_ConflictingProtocolMetadata_RefusesAnAmbiguousSummary(string conflict)
    {
        var graph = await MultiProtocolLayerGraphAsync();
        var alternate = graph.Publications[1];
        if (conflict == "title")
        {
            alternate = alternate with { TitleOverride = "Different title" };
        }
        else
        {
            var resource = graph.Resources[0];
            var binding = graph.StorageBindings[0] with
            {
                Metadata = graph.StorageBindings[0].Metadata with { Id = "binding-alternate" },
                StorageLayerId = 43
            };
            if (conflict == "resource")
            {
                resource = resource with
                {
                    Metadata = resource.Metadata with { Id = "res-alternate" },
                    StorageBindingIds = [binding.Metadata.Id]
                };
                binding = binding with { ResourceId = resource.Metadata.Id };
                graph = graph with { Resources = [.. graph.Resources, resource] };
            }
            else
            {
                resource = resource with { StorageBindingIds = [.. resource.StorageBindingIds, binding.Metadata.Id] };
                graph = graph with { Resources = [resource] };
            }
            graph = graph with { StorageBindings = [.. graph.StorageBindings, binding] };
            alternate = alternate with { ResourceId = resource.Metadata.Id, StorageBindingId = binding.Metadata.Id };
        }
        graph = graph with { Publications = [graph.Publications[0], alternate] };
        MetadataV2GraphValidator.Validate(graph).IsValid.Should().BeTrue();
        using var services = BuildServices(graphProvider: new TestMetadataV2GraphProvider(graph));

        var response = await BuildSurface().DispatchAsync(AuthenticatedContext(services),
            ToolCall("conflicting-layer", ListLayersTool.ToolName, "{}"), CancellationToken.None);

        response!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        response.Result!.Value.ToString().Should().Contain("ambiguous");
    }

    private static async Task<MetadataV2Graph> MultiProtocolLayerGraphAsync(AccessPolicy? accessPolicy = null)
    {
        var graph = (await BuildGraphProvider(accessPolicy).GetCurrentAsync()).Graph;
        var feature = graph.Publications[0] with { PublicationType = MetadataV2LayerType.EsriFeatureLayer };
        return graph with
        {
            Publications = [feature, feature with
            {
                Metadata = feature.Metadata with { Id = "pub-parcels-stac" },
                PublicationType = MetadataV2LayerType.StacCollection
            }]
        };
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ListLayers_HonorsLimitAndOffsetPaging()
    {
        var surface = BuildSurface();
        var services = BuildServices();

        // Page 1 (limit=1): the single seeded layer is returned; totalCount echoes
        // the full match count and hasMore stays false because it is the last page.
        var firstPage = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("layers-limit-1", ListLayersTool.ToolName, """{"limit":1}"""),
            CancellationToken.None);

        var firstStructured = firstPage!.Result!.Value.GetProperty("structuredContent");
        firstStructured.GetProperty("layerCount").GetInt32().Should().Be(1);
        firstStructured.GetProperty("totalCount").GetInt32().Should().Be(1);
        firstStructured.GetProperty("offset").GetInt32().Should().Be(0);
        firstStructured.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        firstStructured.TryGetProperty("nextOffset", out _).Should().BeFalse(
            "the final page must not advertise nextOffset");

        // An offset past the end returns an empty page without error.
        var pastEnd = await surface.DispatchAsync(
            AuthenticatedContext(services),
            ToolCall("layers-offset-1", ListLayersTool.ToolName, """{"offset":5}"""),
            CancellationToken.None);

        var pastStructured = pastEnd!.Result!.Value.GetProperty("structuredContent");
        pastStructured.GetProperty("layerCount").GetInt32().Should().Be(0);
        pastStructured.GetProperty("totalCount").GetInt32().Should().Be(1);
        pastStructured.GetProperty("hasMore").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DescribeLayer_AmbiguousLayerIdParameter_IsRejected()
    {
        var reader = Substitute.For<IFeatureReader>();
        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader)),
            ToolCall("describe-old-parameter", DescribeLayerTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","layerId":{{LayerIndex}}}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("serviceLayerIndex");
        await reader.DidNotReceiveWithAnyArgs().CountAsync(default, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DescribeLayer_StorageBindingDiffers_UsesServiceLayerIndex()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(42L);

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader)),
            ToolCall("describe-1", DescribeLayerTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("serviceId").GetString().Should().Be(ServiceId);
        structured.GetProperty("serviceLayerIndex").GetInt32().Should().Be(LayerIndex);
        structured.TryGetProperty("layerId", out _).Should().BeFalse();
        structured.GetProperty("studioSourceId").GetString().Should().Be("svc-parcels/0");
        StructuredContentShouldMatchOutputSchema(result, new DescribeLayerTool(_jobService,
            NullLogger<DescribeLayerTool>.Instance).Describe().OutputSchema!.Value);
        structured.GetProperty("geometryType").GetString().Should().Be(nameof(MetadataV2GeometryType.Polygon));
        structured.GetProperty("srid").GetInt32().Should().Be(4326);
        structured.GetProperty("rowCount").GetInt64().Should().Be(42);
        structured.GetProperty("fieldCount").GetInt32().Should().Be(3);
        var fields = structured.GetProperty("fields").EnumerateArray().ToArray();
        fields.Should().HaveCount(3);
        var objectId = fields[0];
        objectId.GetProperty("name").GetString().Should().Be("objectid");
        objectId.GetProperty("type").GetString().Should().Be(nameof(MetadataV2FieldType.Integer));
        objectId.GetProperty("nullable").GetBoolean().Should().BeFalse();
        objectId.GetProperty("alias").GetString().Should().Be("OBJECTID");

        await reader.Received(1).CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DescribeLayer_IncludeRowCountFalse_SkipsCountProbe()
    {
        var reader = Substitute.For<IFeatureReader>();

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader)),
            ToolCall("describe-2", DescribeLayerTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"includeRowCount":false}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.TryGetProperty("rowCount", out _).Should().BeFalse(
            "includeRowCount=false must omit rowCount");
        structured.GetProperty("fieldCount").GetInt32().Should().Be(3);

        await reader.DidNotReceive().CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DescribeLayer_UnknownService_ReturnsSchemaValidToolError()
    {
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("describe-missing-1", DescribeLayerTool.ToolName, """
                {"serviceId":"does-not-exist","serviceLayerIndex":0}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("structuredContent").GetProperty("error").GetProperty("kind").GetString()
            .Should().Be("UnknownDataset");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_ReturnsGeoJson()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                HasMoreResults = false,
                Items =
                [
                    new Feature
                    {
                        Id = 7,
                        Geometry = [0x01],
                        Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "Lot 7")
                    }
                ]
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWkbToGeoJson(Arg.Any<byte[]?>())
            .Returns("""{"type":"Point","coordinates":[1,2]}""");

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("query-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"limit":10}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("returnedCount").GetInt32().Should().Be(1);
        structured.GetProperty("count").GetInt64().Should().Be(1);
        var mcpFeature = structured.GetProperty("features")[0];
        mcpFeature.GetProperty("id").GetInt64().Should().Be(7);
        mcpFeature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("Lot 7");
        mcpFeature.GetProperty("geometry").GetProperty("type").GetString().Should().Be("Point");
        structured.TryGetProperty("geojson", out _).Should().BeFalse();
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);

        await reader.Received(1).QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_OutOfRangeBboxUnderGeographicSrid_WarnsAndFlagsZeroResults()
    {
        // A Web-Mercator-scale bbox under the geographic default bboxSrid=4326 silently
        // matches nothing; the tool must warn about the likely CRS mismatch and flag the
        // zero-result summary rather than returning an unexplained empty page.
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 0,
                HasMoreResults = false,
                Items = []
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWktToWkb(Arg.Any<string>(), Arg.Any<int?>()).Returns(new byte[] { 0x01 });

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("query-crs-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"bbox":[-20037508,-20037508,20037508,20037508]}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("returnedCount").GetInt32().Should().Be(0);
        var warnings = structured.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToArray();
        warnings.Should().NotBeEmpty();
        warnings.Should().Contain(w => w!.Contains("wrong CRS", StringComparison.Ordinal),
            "the out-of-range bbox under a geographic bboxSrid must be flagged as a likely CRS mismatch");

        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public void Describe_QueryFeatures_AdvertisesPagingAndCountParameters()
    {
        var descriptor = new QueryFeaturesTool(_jobService, NullLogger<QueryFeaturesTool>.Instance).Describe();

        descriptor.InputSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        var inputProps = descriptor.InputSchema.GetProperty("properties");
        inputProps.TryGetProperty("resultOffset", out var resultOffset).Should().BeTrue();
        resultOffset.GetProperty("type").GetString().Should().Be("integer");
        resultOffset.GetProperty("minimum").GetInt32().Should().Be(0);
        inputProps.TryGetProperty("cursor", out var cursor).Should().BeTrue();
        cursor.GetProperty("type").GetString().Should().Be("string");
        inputProps.TryGetProperty("returnGeometry", out var returnGeometry).Should().BeTrue();
        returnGeometry.GetProperty("type").GetString().Should().Be("boolean");
        inputProps.TryGetProperty("returnCountOnly", out var returnCountOnly).Should().BeTrue();
        returnCountOnly.GetProperty("type").GetString().Should().Be("boolean");

        descriptor.OutputSchema.Should().NotBeNull();
        var outputProps = descriptor.OutputSchema!.Value.GetProperty("properties");
        outputProps.TryGetProperty("nextOffset", out _).Should().BeTrue();
        outputProps.TryGetProperty("nextCursor", out _).Should().BeTrue();
        outputProps.TryGetProperty("features", out _).Should().BeTrue();
        outputProps.TryGetProperty("count", out _).Should().BeTrue();
        outputProps.TryGetProperty("resultOffset", out _).Should().BeTrue();

        descriptor.Description.Should().Contain("nextCursor",
            "the tool description must teach the mechanical paging loop");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_WithResultOffset_PagesDisjointResultsUsingNextOffset()
    {
        // A 250-row layer paged at limit=100 must be traversed in exactly three
        // calls: offset 0 -> 100 -> 200, each page disjoint, driven only by the
        // returned nextOffset until exceededTransferLimit flips false.
        const int total = 250;
        const int pageSize = 100;

        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var query = callInfo.ArgAt<FeatureQuery>(1);
                var offset = query.ResultOffset ?? 0;
                var limit = query.Limit ?? pageSize;
                var take = Math.Min(limit, Math.Max(0, total - offset));
                var items = Enumerable.Range(offset, take)
                    .Select(id => new Feature
                    {
                        Id = id,
                        Geometry = [0x01],
                        Attributes = ImmutableDictionary<string, object?>.Empty.Add("idx", id)
                    })
                    .ToImmutableArray();
                return new QueryResult<Feature>
                {
                    TotalCount = total,
                    HasMoreResults = offset + take < total,
                    Items = items
                };
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWkbToGeoJson(Arg.Any<byte[]?>())
            .Returns("""{"type":"Point","coordinates":[1,2]}""");

        var surface = BuildSurface();
        var services = BuildServices(reader: reader, geometryService: geometryService);

        var seenIds = new List<long>();
        int? offsetArg = null;
        var calls = 0;

        while (true)
        {
            calls++;
            var offsetJson = offsetArg is { } o ? $",\"resultOffset\":{o}" : string.Empty;
            var response = await surface.DispatchAsync(
                AuthenticatedContext(services),
                ToolCall($"page-{calls}", QueryFeaturesTool.ToolName, $$"""
                    {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"limit":{{pageSize}}{{offsetJson}}}
                    """),
                CancellationToken.None);

            response!.Error.Should().BeNull();
            var structured = response.Result!.Value.GetProperty("structuredContent");

            foreach (var feature in structured.GetProperty("features").EnumerateArray())
            {
                seenIds.Add(feature.GetProperty("id").GetInt64());
            }

            if (structured.GetProperty("exceededTransferLimit").GetBoolean())
            {
                structured.TryGetProperty("nextOffset", out var nextOffset).Should().BeTrue(
                    "a non-final page must advertise nextOffset so the agent can page mechanically");
                structured.TryGetProperty("nextCursor", out var nextCursor).Should().BeTrue(
                    "a non-final page must advertise nextCursor for SDK clients");
                nextCursor.GetString().Should().Be(nextOffset.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
                offsetArg = nextOffset.GetInt32();
            }
            else
            {
                structured.TryGetProperty("nextOffset", out _).Should().BeFalse(
                    "the final page must not advertise nextOffset");
                structured.TryGetProperty("nextCursor", out _).Should().BeFalse(
                    "the final page must not advertise nextCursor");
                break;
            }

            calls.Should().BeLessThan(10, "paging must terminate");
        }

        calls.Should().Be(3, "a 250-row layer at limit=100 pages in exactly three calls");
        seenIds.Should().HaveCount(total);
        seenIds.Should().OnlyHaveUniqueItems("pages must be disjoint");
        seenIds.Should().BeEquivalentTo(Enumerable.Range(0, total).Select(i => (long)i));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_WithCursor_PagesDisjointResultsUsingNextCursor()
    {
        const int total = 3;
        const int pageSize = 2;

        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var query = callInfo.ArgAt<FeatureQuery>(1);
                var offset = query.ResultOffset ?? 0;
                var take = Math.Min(query.Limit ?? pageSize, Math.Max(0, total - offset));
                return new QueryResult<Feature>
                {
                    TotalCount = total,
                    HasMoreResults = offset + take < total,
                    Items = Enumerable.Range(offset, take)
                        .Select(id => new Feature
                        {
                            Id = id,
                            Geometry = [0x01],
                            Attributes = ImmutableDictionary<string, object?>.Empty.Add("OBJECTID", id)
                        })
                        .ToImmutableArray()
                };
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWkbToGeoJson(Arg.Any<byte[]?>())
            .Returns("""{"type":"Point","coordinates":[1,2]}""");

        var surface = BuildSurface();
        var services = BuildServices(reader: reader, geometryService: geometryService);

        string? cursor = null;
        var seenIds = new List<long>();
        for (var call = 1; call <= 3; call++)
        {
            var cursorJson = cursor is null ? string.Empty : $",\"cursor\":\"{cursor}\"";
            var response = await surface.DispatchAsync(
                AuthenticatedContext(services),
                ToolCall($"cursor-page-{call}", QueryFeaturesTool.ToolName, $$"""
                    {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"limit":{{pageSize}}{{cursorJson}}}
                    """),
                CancellationToken.None);

            response!.Error.Should().BeNull();
            var result = response.Result!.Value;
            var structured = result.GetProperty("structuredContent");
            StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);
            foreach (var feature in structured.GetProperty("features").EnumerateArray())
            {
                seenIds.Add(feature.GetProperty("attributes").GetProperty("OBJECTID").GetInt64());
            }

            if (!structured.GetProperty("exceededTransferLimit").GetBoolean())
            {
                structured.TryGetProperty("nextCursor", out _).Should().BeFalse();
                break;
            }

            cursor = structured.GetProperty("nextCursor").GetString();
        }

        seenIds.Should().Equal(0, 1, 2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_InvalidArguments_ReturnsSchemaValidToolError()
    {
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("query-invalid-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"limit":0}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("error").GetProperty("kind").GetString().Should().Be("ValidationFailed");
        structured.GetProperty("error").GetProperty("violations").GetArrayLength().Should().BeGreaterThan(0);
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_MissingLayerId_ReturnsCertificationErrorShape()
    {
        // This is the exact invalid-argument shape used by the external MCP
        // certification error-shape contract: serviceId is present and serviceLayerIndex
        // is omitted. It must remain a structured tool error, not -32602.
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("query-cert-invalid-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}"}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        var error = structured.GetProperty("error");
        error.GetProperty("kind").GetString().Should().Be("ValidationFailed");
        error.GetProperty("violations").GetArrayLength().Should().BeGreaterThan(0);
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_ReturnCountOnly_ReturnsCountWithoutFeatures()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(250L);

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader)),
            ToolCall("count-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"returnCountOnly":true}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("count").GetInt64().Should().Be(250);
        structured.GetProperty("returnedCount").GetInt32().Should().Be(0);
        structured.GetProperty("features").GetArrayLength().Should().Be(0);
        structured.TryGetProperty("geojson", out _).Should().BeFalse(
            "returnCountOnly must omit the feature collection");
        StructuredContentShouldMatchOutputSchema(response.Result!.Value, McpToolOutputSchemas.QueryFeaturesOutputSchema);

        await reader.Received(1).CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.DidNotReceive().QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_ReturnGeometryFalse_OmitsGeometry()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                HasMoreResults = false,
                Items =
                [
                    new Feature
                    {
                        Id = 7,
                        Geometry = [0x01],
                        Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "Lot 7")
                    }
                ]
            });

        var geometryService = Substitute.For<IGeometryService>();

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("nogeom-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"returnGeometry":false}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("returnedCount").GetInt32().Should().Be(1);
        var feature = structured.GetProperty("features")[0];
        feature.GetProperty("attributes").GetProperty("name").GetString().Should().Be("Lot 7");
        feature.GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null,
            "returnGeometry=false yields attribute-only rows with null geometry");

        geometryService.DidNotReceive().ConvertWkbToGeoJson(Arg.Any<byte[]?>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_QuantizesGeometryToDefaultPrecision()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                HasMoreResults = false,
                Items =
                [
                    new Feature
                    {
                        Id = 7,
                        Geometry = [0x01],
                        Attributes = ImmutableDictionary<string, object?>.Empty
                    }
                ]
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWkbToGeoJson(Arg.Any<byte[]?>())
            .Returns("""{"type":"Point","coordinates":[1.123456789,2.987654321]}""");

        var surface = BuildSurface();

        // Default precision (6 dp) rounds full-precision coordinate noise away.
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("quant-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var coords = response.Result!.Value
            .GetProperty("structuredContent").GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("coordinates");
        coords[0].GetDouble().Should().Be(1.123457);
        coords[1].GetDouble().Should().Be(2.987654);

        // A negative precision opts back into full, unrounded coordinates.
        var fullResponse = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("quant-2", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"geometryPrecision":-1}
                """),
            CancellationToken.None);

        var fullCoords = fullResponse!.Result!.Value
            .GetProperty("structuredContent").GetProperty("features")[0]
            .GetProperty("geometry").GetProperty("coordinates");
        fullCoords[0].GetDouble().Should().Be(1.123456789);
        fullCoords[1].GetDouble().Should().Be(2.987654321);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ByDefault_ReturnsArtifactReferenceNotInlineImage()
    {
        var pngBytes = Encoding.ASCII.GetBytes("PNGDATA");
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(
                Arg.Is<int[]>(ids => ids.Length == 1 && ids[0] == StorageLayerId),
                Arg.Any<MapRenderRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = pngBytes,
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });

        const string href = "/temp/0123456789abcdef0123456789abcdef.png";
        var temporaryFileService = BuildTemporaryFileService(href);
        temporaryFileService.GetTemporaryFileAsync(
                "0123456789abcdef0123456789abcdef.png",
                Arg.Any<ClaimsPrincipal?>(), Arg.Any<CancellationToken>())
            .Returns((pngBytes, "image/png"));

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: temporaryFileService)),
            ToolCall("render-1", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "width":256,
                  "height":256
                }
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("image").GetProperty("uri").GetString().Should().Be(href);
        structured.GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeFalse();
        structured.GetProperty("byteLength").GetInt32().Should().Be(pngBytes.Length);
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);

        var content = result.GetProperty("content").EnumerateArray().ToArray();

        // No base64 image block is inlined by default — the context stays clean.
        content.Should().NotContain(block => block.GetProperty("type").GetString() == "image",
            "the default render must not inline a base64 image into the model context");

        var textBlocks = content.Where(block => block.GetProperty("type").GetString() == "text").ToArray();
        textBlocks.Should().HaveCount(2, "a caption plus the serialized structured result");
        textBlocks[0].GetProperty("text").GetString().Should().Contain(href,
            "the caption must carry the fetchable artifact href");
        JsonNode.DeepEquals(
                JsonNode.Parse(textBlocks[1].GetProperty("text").GetString()!),
                JsonNode.Parse(structured.GetRawText()))
            .Should().BeTrue("the text content must carry the same serialized JSON as structuredContent");

        var linkBlock = content.Single(block => block.GetProperty("type").GetString() == "resource_link");
        linkBlock.GetProperty("uri").GetString().Should().Be(href);
        linkBlock.GetProperty("mimeType").GetString().Should().Be("image/png");

        // The exact emitted link must be readable through the same MCP dispatcher.
        var read = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(temporaryFileService: temporaryFileService)),
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = JsonString("read-render"),
                Method = "resources/read",
                Params = Json($$"""{"uri":"{{href}}"}""")
            }, CancellationToken.None) ?? throw new InvalidOperationException("Resource requests must produce a response.");
        read.Error.Should().BeNull();
        var image = read.Result!.Value.GetProperty("contents")[0];
        image.GetProperty("uri").GetString().Should().Be(href);
        image.GetProperty("mimeType").GetString().Should().Be("image/png");
        Convert.FromBase64String(image.GetProperty("blob").GetString()!).Should().Equal(pngBytes);
        image.TryGetProperty("text", out _).Should().BeFalse();

        await temporaryFileService.Received(1).StoreTemporaryFileAsync(
            Arg.Is<byte[]>(b => b.SequenceEqual(pngBytes)),
            "image/png",
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(900, 1000, false)]
    [InlineData(MapToolSchemas.MaxInlineBytesCeiling, 1048576, false)]
    [InlineData(30000, 1048576, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_Base64OverInlineLimit_ReturnsArtifactReference(int pngByteCount, int maxInlineBytes, bool encodesToEscapedPlusSigns)
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = encodesToEscapedPlusSigns ? PlusSignBase64Bytes(pngByteCount) : new byte[pngByteCount],
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });
        var temporaryFileService = BuildTemporaryFileService("/temp/0123456789abcdef0123456789abcdef.png");

        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: temporaryFileService)),
            ToolCall("render-over-inline", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "maxInlineBytes":{{maxInlineBytes}}
                }
                """),
            CancellationToken.None);

        var result = response!.Result!.Value;
        result.GetProperty("structuredContent").GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeFalse();
        result.GetProperty("content").EnumerateArray()
            .Should().NotContain(block => block.GetProperty("type").GetString() == "image");
    }

    private static byte[] PlusSignBase64Bytes(int length)
    {
        byte[] encodesToFourPlusSigns = [0xFB, 0xEF, 0xBE];
        return Enumerable.Range(0, length).Select(index => encodesToFourPlusSigns[index % 3]).ToArray();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_LargestInlineImage_StaysUnderViewLimit()
    {
        const int McpViewLimitBytes = 131072;
        var rawBytesAtCeiling = MapToolSchemas.MaxInlineBytesCeiling / 4 * 3;
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = new byte[rawBytesAtCeiling],
                ContentType = "image/png",
                Width = 1024,
                Height = 1024
            });

        var response = await BuildSurface().DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: BuildTemporaryFileService())),
            ToolCall("render-at-ceiling", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "maxInlineBytes":1048576
                }
                """),
            CancellationToken.None);

        var result = response!.Result!.Value;
        result.GetProperty("structuredContent").GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeTrue();
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(response, McpJsonContext.Default.McpJsonRpcResponse))
            .Should().BeLessThan(McpViewLimitBytes);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_WithMaxInlineBytes_InlinesBase64Image()
    {
        var pngBytes = Encoding.ASCII.GetBytes("PNGDATA");
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(
                Arg.Is<int[]>(ids => ids.Length == 1 && ids[0] == StorageLayerId),
                Arg.Any<MapRenderRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = pngBytes,
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });

        var temporaryFileService = BuildTemporaryFileService();

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: temporaryFileService)),
            ToolCall("render-inline-1", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "width":256,
                  "height":256,
                  "maxInlineBytes":1048576
                }
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("image").GetProperty("inlined").GetBoolean().Should().BeTrue();
        structured.GetProperty("image").TryGetProperty("base64", out _).Should().BeFalse(
            "inlined base64 lives once in the MCP image block rather than duplicating across structuredContent and text");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);

        var content = result.GetProperty("content").EnumerateArray().ToArray();
        var textBlocks = content.Where(block => block.GetProperty("type").GetString() == "text").ToArray();
        textBlocks.Should().HaveCount(2, "a caption plus the serialized structured result");
        JsonNode.DeepEquals(
                JsonNode.Parse(textBlocks[1].GetProperty("text").GetString()!),
                JsonNode.Parse(structured.GetRawText()))
            .Should().BeTrue("the text content must carry the same serialized JSON as structuredContent");

        var imageBlock = content.Single(block => block.GetProperty("type").GetString() == "image");
        imageBlock.GetProperty("mimeType").GetString().Should().Be("image/png");
        var data = imageBlock.GetProperty("data").GetString();
        data.Should().NotBeNullOrEmpty();
        Convert.FromBase64String(data!).Should().Equal(pngBytes);

        // The small image fit under maxInlineBytes, so no temp artifact was created.
        await temporaryFileService.DidNotReceive().StoreTemporaryFileAsync(
            Arg.Any<byte[]>(),
            Arg.Any<string>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
            Arg.Any<CancellationToken>());

        await renderer.Received(1).RenderDatasetMapAsync(
            Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_QueryFeatures_ByServiceName_ResolvesAndReturnsSchemaValidContent()
    {
        // The tool addresses a layer by service NAME (not just id),
        // mirroring the GeoServices catalog. The structuredContent must still
        // validate against the advertised outputSchema and echo the canonical
        // serviceId so the agent can chain a subsequent call deterministically.
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                HasMoreResults = false,
                Items =
                [
                    new Feature
                    {
                        Id = 7,
                        Geometry = [0x01],
                        Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "Lot 7")
                    }
                ]
            });

        var geometryService = Substitute.For<IGeometryService>();
        geometryService.ConvertWkbToGeoJson(Arg.Any<byte[]?>())
            .Returns("""{"type":"Point","coordinates":[1,2]}""");

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(reader: reader, geometryService: geometryService)),
            ToolCall("query-byname-1", QueryFeaturesTool.ToolName, $$"""
                {"serviceId":"{{ServiceName}}","serviceLayerIndex":{{LayerIndex}},"limit":10}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("serviceId").GetString().Should().Be(ServiceId,
            "resolution by service name must echo the canonical service id");
        structured.GetProperty("returnedCount").GetInt32().Should().Be(1);
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.QueryFeaturesOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_ByServiceName_ResolvesAndReturnsSchemaValidContent()
    {
        // Render addressing by service NAME must resolve and emit
        // structuredContent that validates against the advertised outputSchema.
        var pngBytes = Encoding.ASCII.GetBytes("PNGDATA");
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(
                Arg.Is<int[]>(ids => ids.Length == 1 && ids[0] == StorageLayerId),
                Arg.Any<MapRenderRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = pngBytes,
                ContentType = "image/png",
                Width = 256,
                Height = 256
            });

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer, temporaryFileService: BuildTemporaryFileService("/temp/byname.png"))),
            ToolCall("render-byname-1", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceName}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "width":256,
                  "height":256
                }
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var renderedLayer = result.GetProperty("structuredContent").GetProperty("layers")[0];
        renderedLayer.GetProperty("serviceId").GetString().Should().Be(ServiceId,
            "resolution by service name must echo the canonical service id");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_InvalidArguments_ReturnsSchemaValidToolError()
    {
        // Error-shape contract: an invalid render call must surface a
        // structured tool error (isError=true) whose envelope still validates
        // against the tool's advertised outputSchema (the oneOf error branch),
        // never leaking a protocol error or an unvalidatable payload.
        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices()),
            ToolCall("render-invalid-1", RenderMapTool.ToolName, """
                {"layers":[],"bbox":[-10,-10,10,10]}
                """),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("error");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("error").GetProperty("kind").GetString().Should().Be("ValidationFailed");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_RenderMap_NativeRenderingRuntimeUnavailable_ReturnsFailedPreconditionCapabilityError()
    {
        // When the deployed (serverless/AOT) image cannot load the
        // native SkiaSharp rasterizer, the render seam raises
        // RasterRenderingUnavailableException. The MCP adapter must surface an actionable
        // failed_precondition capability error naming the missing rendering capability —
        // NOT a generic internal / ExecutionFailed envelope — while still validating
        // against the advertised outputSchema.
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(
                Arg.Any<int[]>(),
                Arg.Any<MapRenderRequest>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<RasterResult>>(_ => throw new RasterRenderingUnavailableException(
                new DllNotFoundException(
                    "Unable to load shared library 'libSkiaSharp' or one of its dependencies: "
                    + "libfontconfig.so.1: cannot open shared object file")));

        var surface = BuildSurface();
        var response = await surface.DispatchAsync(
            AuthenticatedContext(BuildServices(renderer: renderer)),
            ToolCall("render-nonative-1", RenderMapTool.ToolName, $$"""
                {
                  "layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],
                  "bbox":[-10,-10,10,10],
                  "width":256,
                  "height":256
                }
                """),
            CancellationToken.None);

        // No protocol-level JSON-RPC error: the failure travels inside the tool result.
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();

        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("status").GetString().Should().Be("error");
        structured.GetProperty("code").GetString().Should().Be("failed_precondition");
        structured.GetProperty("error").GetProperty("kind").GetString().Should().Be("PreconditionFailed");
        structured.GetProperty("message").GetString().Should()
            .Contain("Map rendering is unavailable", "the capability message must name the missing rendering capability")
            .And.NotContain("libfontconfig.so.1", "the raw native-load detail must not leak to clients");
        StructuredContentShouldMatchOutputSchema(result, McpToolOutputSchemas.RenderMapOutputSchema);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_ResourceQueryGrant_UsesSelectedServiceAndLayer()
    {
        var resolver = Substitute.For<IPermissionResolver>();
        resolver.AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
                "Parcels Dataset", AuthorizationOperation.Query, true, Arg.Any<CancellationToken>())
            .Returns(PermissionDecision.Allow(new PermissionGrant
            {
                Service = ServiceName,
                Layer = "Parcels Dataset",
                Operation = "query",
            }));
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(42L);
        using var services = BuildServices(reader: reader,
            accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] }, permissionResolver: resolver);
        var context = AuthenticatedContext(services);
        context.User.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "scoped-reader")]));

        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("granted-count", QueryFeaturesTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"returnCountOnly":true}"""),
            CancellationToken.None);

        response!.Error.Should().BeNull();
        response.Result!.Value.GetProperty("structuredContent").GetProperty("count").GetInt64().Should().Be(42);
        await resolver.Received(1).AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
            "Parcels Dataset", AuthorizationOperation.Query, true, Arg.Any<CancellationToken>());
        await reader.Received(1).CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task DescribeLayer_OperationGrants_RequireMetadataAndQueryOnlyForCount(
        bool metadataAllowed, bool queryAllowed, bool includeRowCount)
    {
        var resolver = BuildOperationPermissionResolver(metadataAllowed, queryAllowed);
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(42L);
        using var services = BuildServices(reader: reader,
            accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] }, permissionResolver: resolver);
        var context = AuthenticatedContext(services);
        context.User.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "scoped-reader")]));

        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("describe-grants", DescribeLayerTool.ToolName,
                $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}},"includeRowCount":{{includeRowCount.ToString().ToLowerInvariant()}}}"""),
            CancellationToken.None);

        var allowed = metadataAllowed && (!includeRowCount || queryAllowed);
        if (response is not { } call)
        {
            throw new InvalidOperationException("MCP response was missing");
        }

        call.Error.Should().BeNull();
        var result = call.Result ?? throw new InvalidOperationException("MCP result was missing");
        result.GetProperty("isError").GetBoolean().Should().Be(!allowed);
        if (allowed && includeRowCount)
        {
            result.GetProperty("structuredContent").GetProperty("rowCount").GetInt64().Should().Be(42);
            await reader.Received(1).CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await reader.DidNotReceive().CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        }

        await resolver.Received(1).AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
            "Parcels Dataset", AuthorizationOperation.Metadata, true, Arg.Any<CancellationToken>());
        await resolver.Received(metadataAllowed && includeRowCount ? 1 : 0).AuthorizeAsync(
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
            "Parcels Dataset", AuthorizationOperation.Query, true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ListLayers_OperationGrants_RequireMetadata(bool metadataAllowed, bool queryAllowed)
    {
        var resolver = BuildOperationPermissionResolver(metadataAllowed, queryAllowed);
        using var services = BuildServices(
            accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-reader"] }, permissionResolver: resolver);
        var context = AuthenticatedContext(services);
        context.User.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "scoped-reader")]));

        var response = await BuildSurface().DispatchAsync(context,
            ToolCall("list-grants", ListLayersTool.ToolName, "{}"), CancellationToken.None);

        response!.Error.Should().BeNull();
        var content = response.Result!.Value.GetProperty("structuredContent");
        content.GetProperty("totalCount").GetInt32().Should().Be(metadataAllowed ? 1 : 0);
        content.GetProperty("layers").GetArrayLength().Should().Be(metadataAllowed ? 1 : 0);
        await resolver.Received(1).AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
            "Parcels Dataset", AuthorizationOperation.Metadata, true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("admin:read,admin:write,read:*", true)]
    [InlineData("admin:read,read:*", true)]
    [InlineData("admin:read,read:Parcels/*", true)]
    [InlineData("admin:read,read:Other/*", false)]
    [InlineData("admin:read", false)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ScopedAdminKey_ReadWildcardGrant_ListsAndRendersLayers(string grants, bool readable)
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [1, 2, 3], ContentType = "image/png", Width = 64, Height = 64 });
        using var services = BuildServices(renderer: renderer);
        Claim[] claims =
        [
            new(ClaimTypes.Name, "honua-local-agent"),
            new(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
            new("auth_type", "admin-api-key"),
            .. grants.Split(',').Select(grant => new Claim("permission", grant)),
        ];
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey")),
        };
        var surface = BuildSurface();

        var list = await surface.DispatchAsync(context,
            ToolCall("scoped-admin-list", ListLayersTool.ToolName, "{}"), CancellationToken.None);

        list!.Error.Should().BeNull();
        var listed = list.Result!.Value.GetProperty("structuredContent");
        listed.GetProperty("layers").GetArrayLength().Should().Be(readable ? 1 : 0);
        listed.GetProperty("totalCount").GetInt32().Should().Be(readable ? 1 : 0);

        var render = await surface.DispatchAsync(context,
            ToolCall("scoped-admin-render", RenderMapTool.ToolName, $$"""
                {"layers":[{"serviceId":"{{ServiceId}}","serviceLayerIndex":{{LayerIndex}}}],"bbox":[-10,-10,10,10],"width":64,"height":64}
                """),
            CancellationToken.None);

        render!.Result!.Value.GetProperty("isError").GetBoolean().Should().Be(!readable);
        await renderer.Received(readable ? 1 : 0).RenderDatasetMapAsync(
            Arg.Any<int[]>(), Arg.Any<MapRenderRequest>(), Arg.Any<CancellationToken>());
    }

    private static IPermissionResolver BuildOperationPermissionResolver(bool metadataAllowed, bool queryAllowed)
    {
        var resolver = Substitute.For<IPermissionResolver>();
        resolver.AuthorizeAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceName,
                "Parcels Dataset", Arg.Any<AuthorizationOperation>(), true, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var operation = call.Arg<AuthorizationOperation>();
                var allowed = operation == AuthorizationOperation.Metadata ? metadataAllowed : queryAllowed;
                return allowed
                    ? PermissionDecision.Allow(new PermissionGrant
                    {
                        Service = ServiceName,
                        Layer = "Parcels Dataset",
                        Operation = operation.ToString().ToLowerInvariant(),
                    })
                    : PermissionDecision.NoMatch();
            });
        return resolver;
    }

    private McpDataAccessSurface BuildSurface() => new(
        [
            new ListLayersTool(_jobService, NullLogger<ListLayersTool>.Instance),
            new DescribeLayerTool(_jobService, NullLogger<DescribeLayerTool>.Instance),
            new QueryFeaturesTool(_jobService, NullLogger<QueryFeaturesTool>.Instance),
            new RenderMapTool(_jobService, NullLogger<RenderMapTool>.Instance)
        ],
        [new TemporaryFileResource(_jobService, Options.Create(new TemporaryFileOptions()), NullLogger<TemporaryFileResource>.Instance)],
        NullLogger<McpDataAccessSurface>.Instance);

    private static TestMetadataV2GraphProvider BuildGraphProvider(AccessPolicy? accessPolicy = null, AccessPolicy? servicePolicy = null)
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 }
        };

        return new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Parcels Dataset",
                accessPolicy: accessPolicy,
                spatial: spatial,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Alias = "OBJECTID" },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Alias = "Name" },
                    new MetadataV2Field { Name = "area_sq_m", Type = MetadataV2FieldType.Double, Nullable = true }
                ])
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddService(ServiceId, ServiceName, accessPolicy: servicePolicy)
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: LayerIndex, storageBindingId: "bind-parcels")
            .BuildProvider();
    }

    private static ServiceProvider BuildServices(
        IFeatureReader? reader = null,
        IGeometryService? geometryService = null,
        IRasterMapRenderer? renderer = null,
        ITemporaryFileService? temporaryFileService = null,
        AccessPolicy? accessPolicy = null,
        AccessPolicy? servicePolicy = null,
        IPermissionResolver? permissionResolver = null,
        IMetadataV2GraphProvider? graphProvider = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider ?? BuildGraphProvider(accessPolicy, servicePolicy));
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddOptions<RbacOptions>();
        if (permissionResolver is not null)
        {
            services.AddSingleton(permissionResolver);
        }
        services.AddSingleton(reader ?? Substitute.For<IFeatureReader>());
        services.AddSingleton(geometryService ?? Substitute.For<IGeometryService>());
        services.AddSingleton(renderer ?? Substitute.For<IRasterMapRenderer>());
        services.AddSingleton(Substitute.For<IFilterExpressionService>());
        services.AddSingleton(temporaryFileService ?? BuildTemporaryFileService());
        return services.BuildServiceProvider();
    }

    private static ITemporaryFileService BuildTemporaryFileService(string href = "/temp/rendered-map.png")
    {
        var service = Substitute.For<ITemporaryFileService>();
        service
            .StoreTemporaryFileAsync(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<System.Security.Claims.ClaimsPrincipal?>(),
                Arg.Any<CancellationToken>())
            .Returns(href);
        return service;
    }

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return context;
    }

    private static McpJsonRpcRequest ListToolsRequest(string id) => new()
    {
        JsonRpc = "2.0",
        Id = JsonString(id),
        Method = "tools/list"
    };

    private static McpJsonRpcRequest ToolCall(string id, string toolName, string argumentsJson) => new()
    {
        JsonRpc = "2.0",
        Id = JsonString(id),
        Method = "tools/call",
        Params = Json($$"""
            {"name":"{{toolName}}","arguments":{{argumentsJson}}}
            """)
    };

    private static JsonElement JsonString(string value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static void StructuredContentShouldMatchOutputSchema(JsonElement result, JsonElement outputSchema)
    {
        var schema = JSchema.Parse(outputSchema.GetRawText());
        var payload = JToken.Parse(result.GetProperty("structuredContent").GetRawText());

        payload.IsValid(schema, out IList<string> errors).Should().BeTrue(
            "structuredContent must match the advertised outputSchema. Errors: {0}",
            string.Join("; ", errors));
    }
}
