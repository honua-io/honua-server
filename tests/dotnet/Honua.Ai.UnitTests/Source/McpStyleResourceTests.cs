// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpStyleResourceTests
{
    private const string OpenStyleId = "Parcels Dataset";
    private const string PercentStyleId = "Zone%20A";
    private const string RestrictedStyleId = "Restricted Parcels";
    private const string StyleJson = """
        {"version":8,"layers":[{"id":"classes","type":"fill",
          "paint":{"fill-color":["match",["get","notes"],"Confidential","#f00","#00f"]}},{"id":"outline","type":"line"},
          {"id":"labels","type":"symbol","layout":{"text-field":"Parcel"}}]}
        """;

    private readonly IGeoprocessingJobService _jobs = Substitute.For<IGeoprocessingJobService>();

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task Read_EveryUriTheStyleToolLists_ReturnsThatStyle()
    {
        await using var services = BuildServices();
        var listing = await DispatchAsync(services, "tools/call", """{"name":"honua_get_style","arguments":{}}""");
        var uris = listing.Result!.Value.GetProperty("structuredContent").GetProperty("styles").EnumerateArray()
            .Select(style => style.GetProperty("uri").GetString()!)
            .ToArray();

        var styleIds = new List<string?>();
        foreach (var uri in uris)
        {
            var response = await ReadAsync(services, uri);
            response.Error.Should().BeNull($"'{uri}' was handed to the agent");
            styleIds.Add(StyleDocument(response).GetProperty("styleId").GetString());
        }

        styleIds.Should().Equal(OpenStyleId, PercentStyleId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task Read_PercentEncodedStyleId_InlinesEachEncodingAsTheToolDoes()
    {
        await using var services = BuildServices();

        var response = await ReadAsync(services, "honua://styles/" + Uri.EscapeDataString(OpenStyleId));

        response.Error.Should().BeNull();
        var encodings = StyleDocument(response).GetProperty("encodings").EnumerateArray().ToArray();
        encodings.Select(encoding => encoding.GetProperty("encoding").GetString())
            .Should().Equal("mapbox-style", "sld-1.0.0");
        encodings[0].GetProperty("inlineBody").GetString()
            .Should().Contain("outline").And.Contain("glyphs").And.NotContain("notes").And.NotContain("Confidential");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task Read_StyleOfALayerTheCallerCannotRead_IsNotFoundLikeAMissingStyle()
    {
        await using var services = BuildServices();

        var restricted = await ReadAsync(services, "honua://styles/" + Uri.EscapeDataString(RestrictedStyleId));
        var missing = await ReadAsync(services, "honua://styles/absent");

        restricted.Result.Should().BeNull();
        restricted.Error!.Data!.Code.Should().Be("not_found");
        missing.Error!.Data!.Code.Should().Be("not_found");
        restricted.Error.Data.Detail!.Replace(Uri.EscapeDataString(RestrictedStyleId), "absent", StringComparison.Ordinal)
            .Should().Be(missing.Error.Data.Detail);
        await services.GetRequiredService<IOgcStyleProjection>().DidNotReceive()
            .GetPublishedStylesheetAsync(RestrictedStyleId, Arg.Any<OgcStyleEncoding>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData("honua://styles/")]
    [InlineData("honua://styles/%20")]
    [InlineData("honua://styles/Parcels%20Dataset?view=1")]
    [InlineData("honua://styles/Parcels%20Dataset#labels")]
    public void StyleIdFrom_AddressThatNamesNoStyle_IsNull(string uri)
        => McpResourceUris.StyleIdFrom(uri).Should().BeNull();

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp resources/read")]
    [InterfaceOperation(TestProtocols.Mcp, "resources/read")]
    public async Task Read_CallerWithoutThePublishedServiceGrant_IsRefusedBeforeTheCatalogIsRead()
    {
        _jobs.EnsureCallerAuthorizedAsync(Arg.Any<ClaimsPrincipal>(), OperatorResourceType.PublishedService,
                OperatorOperation.Read, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new GeoprocessingAuthorizationException(false)));
        await using var services = BuildServices();

        var response = await ReadAsync(services, "honua://styles/" + OpenStyleId);

        response.Error!.Data!.Code.Should().Be("permission_denied");
        await services.GetRequiredService<IOgcStyleProjection>().DidNotReceiveWithAnyArgs().GetStyleMetadataAsync(default!, default);
    }

    private static JsonElement StyleDocument(McpJsonRpcResponse response)
    {
        var text = response.Result!.Value.GetProperty("contents").EnumerateArray()
            .Single(content => content.GetProperty("mimeType").GetString() == "application/json")
            .GetProperty("text").GetString()!;
        return McpTestFactory.ParseJson(text);
    }

    private static Task<McpJsonRpcResponse> ReadAsync(IServiceProvider services, string uri)
        => DispatchAsync(services, "resources/read", "{\"uri\":" + JsonSerializer.Serialize(uri) + "}");

    private static async Task<McpJsonRpcResponse> DispatchAsync(IServiceProvider services, string method, string parameters)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "style-reader")], "test")),
        };
        return (await services.GetRequiredService<McpDataAccessSurface>().DispatchAsync(context, new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = McpTestFactory.ParseJson("1"),
            Method = method,
            Params = McpTestFactory.ParseJson(parameters),
        }, CancellationToken.None))!;
    }

    private ServiceProvider BuildServices()
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("local");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<RbacOptions>();
        services.AddSingleton(_jobs);
        services.AddSingleton(tenant);
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(GraphWithARestrictedLayer());
        services.AddSingleton(StylesOfBothLayers());
        services.AddMcpDataAccessSurface(new ConfigurationBuilder().Build());
        KeepOnlyTheStyleRegistrations(services);
        return services.BuildServiceProvider();
    }

    private static void KeepOnlyTheStyleRegistrations(ServiceCollection services)
    {
        var others = services
            .Where(service => service.ServiceType == typeof(IMcpTool) || service.ServiceType == typeof(IMcpResource))
            .Where(service => service.ImplementationType?.Name is not ("GetStyleTool" or "StyleResource"))
            .ToArray();
        foreach (var service in others)
        {
            services.Remove(service);
        }
    }

    private static IOgcStyleProjection StylesOfBothLayers()
    {
        var projection = Substitute.For<IOgcStyleProjection>();
        projection.ListStylesAsync(Arg.Any<CancellationToken>())
            .Returns([
                new OgcStyleSummary(OpenStyleId, "Parcels"),
                new OgcStyleSummary(PercentStyleId, "Zone"),
                new OgcStyleSummary(RestrictedStyleId, "Restricted"),
            ]);
        foreach (var styleId in new[] { OpenStyleId, PercentStyleId, RestrictedStyleId })
        {
            projection.GetStyleMetadataAsync(styleId, Arg.Any<CancellationToken>())
                .Returns(new OgcStyleMetadata(styleId, "Parcels", null, [], null, "4"));
            projection.GetPublishedStylesheetAsync(styleId, OgcStyleEncoding.GlStyle, Arg.Any<CancellationToken>())
                .Returns(new OgcStylesheet(StyleJson, "application/vnd.mapbox.style+json", OgcStyleEncoding.GlStyle));
            projection.GetPublishedStylesheetAsync(styleId, OgcStyleEncoding.Sld10, Arg.Any<CancellationToken>())
                .Returns(new OgcStylesheet(
                    "<StyledLayerDescriptor xmlns=\"http://www.opengis.net/sld\" version=\"1.0.0\"/>",
                    "application/vnd.ogc.sld+xml;version=1.0",
                    OgcStyleEncoding.Sld10));
        }

        return projection;
    }

    private static TestMetadataV2GraphProvider GraphWithARestrictedLayer() => new TestMetadataV2GraphBuilder()
        .AddResource(OpenStyleId, "Parcels", fields:
        [
            new MetadataV2Field { Name = "notes", Type = MetadataV2FieldType.String, Hidden = true },
        ])
        .AddStorageBinding("bind-parcels", OpenStyleId, "public.parcels", storageLayerId: 42)
        .AddResource(RestrictedStyleId, "Restricted", accessPolicy: new AccessPolicy { AllowedRoles = ["parcel-auditor"] })
        .AddStorageBinding("bind-restricted", RestrictedStyleId, "public.restricted", storageLayerId: 43)
        .AddService("svc-parcels", "Parcels")
        .AddPublication("pub-parcels", "svc-parcels", OpenStyleId, layerIndex: 0, storageBindingId: "bind-parcels")
        .AddPublication("pub-restricted", "svc-parcels", RestrictedStyleId, layerIndex: 1, storageBindingId: "bind-restricted")
        .BuildProvider();
}
