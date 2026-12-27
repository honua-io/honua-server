// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Styles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Styles;

public sealed class OgcStylesCaseAuthorizationTests
{
    [UnitTest]
    public async Task AuthorizeStyleAsync_CaseVariant_UsesTheOrdinalResourcePolicy()
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "style-parcels",
                "Parcels",
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "style-parcels-lower",
                "parcels",
                accessPolicy: new AccessPolicy { AllowedRoles = ["gis-admin"] })
            .AddService("maps", "maps", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-parcels", "maps", "style-parcels", serviceLocalId: "Parcels")
            .AddPublication("pub-parcels-lower", "maps", "style-parcels-lower", serviceLocalId: "parcels")
            .BuildProvider();
        var context = CreateViewerContext();

        var denied = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "style-parcels-lower", provider, CancellationToken.None);
        var allowed = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "style-parcels", provider, CancellationToken.None);
        var unmatched = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "STYLE-PARCELS-LOWER", provider, CancellationToken.None);

        denied.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        allowed.Should().BeNull();
        unmatched.Should().BeNull();
    }

    [UnitTest]
    public void EncodeDiagnosticHeaderValue_ProducesHeaderSafeAscii()
    {
        OgcStylesEndpoints.EncodeDiagnosticHeaderValue("Warning (parcels): ok")
            .Should().Be("Warning (parcels): ok");

        var encoded = OgcStylesEndpoints.EncodeDiagnosticHeaderValue("Warning (par\u00e9cels\r\n100%\ud83d\uddfa): skipped");
        encoded.Should().Be("Warning (par%C3%A9cels 100%25%F0%9F%97%BA): skipped");
        encoded.All(static ch => ch is >= (char)0x20 and <= (char)0x7E).Should().BeTrue();
    }

    [UnitTest]
    public void FormatDiagnosticHeader_FewDiagnostics_ListsThemAll()
        => OgcStylesEndpoints.FormatDiagnosticHeader(["first", "second"]).Should().Be("first | second");

    [UnitTest]
    public void FormatDiagnosticHeader_MoreThanAHeaderCanCarry_StopsAndCountsTheRest()
    {
        var diagnostics = Enumerable.Range(0, 400)
            .Select(index => $"Warning (fill-color [layer-{index}]): Property 'fill-color' is a non-literal expression and was omitted from SLD output.")
            .ToArray();

        var parts = OgcStylesEndpoints.FormatDiagnosticHeader(diagnostics).Split(" | ");

        string.Join(" | ", parts).Length.Should().BeLessThan(5 * 1024);
        parts[0].Should().Be(diagnostics[0]);
        parts[^1].Should().Be($"{diagnostics.Length - (parts.Length - 1)} more diagnostics omitted");
    }

    [UnitTest]
    public async Task AuthorizeStyleAsync_StandaloneCatalogStyleWithSameNamedPrivateLayer_AllowsRead()
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource("res-roads", "roads", accessPolicy: new AccessPolicy { AllowedRoles = ["gis-admin"] })
            .BuildProvider();
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync("roads", Arg.Any<CancellationToken>())
            .Returns(new StyleCatalogRecord { StyleId = "roads", MapLibreStyleJson = """{"version":8,"layers":[]}""" });
        using var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(catalog)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var decision = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "roads", provider, CancellationToken.None);

        decision.Should().BeNull();
    }

    [UnitTest]
    public async Task WithoutWithheldStylesheetAsync_StandaloneCatalogStyleWithSameNamedLayer_UsesOnlyBoundAssociations()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-unrelated",
                "roads",
                fields: [new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Hidden = true }])
            .AddResource(
                "res-bound",
                "highways",
                fields: [new MetadataV2Field { Name = "bound_secret", Type = MetadataV2FieldType.String, Hidden = true }])
            .AddStorageBinding("bind-bound", "res-bound", "highways", storageLayerId: 77)
            .Build();
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync("roads", Arg.Any<CancellationToken>())
            .Returns(new StyleCatalogRecord { StyleId = "roads", MapLibreStyleJson = """{"version":8,"layers":[]}""" });
        catalog.ListAssociationsAsync(Arg.Any<CancellationToken>())
            .Returns([new StyleLayerAssociation(77, "roads", 0)]);
        using var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .AddSingleton(catalog)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var sheet = new OgcStylesheet(
            """{"version":8,"layers":[{"id":"keep","type":"line","filter":["==",["get","secret"],"x"]},{"id":"drop","type":"line","filter":["==",["get","bound_secret"],"y"]}]}""",
            "application/vnd.mapbox.style+json",
            OgcStyleEncoding.GlStyle);

        var filtered = await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(context, "roads", sheet);

        filtered.Content.Should().Contain("\"id\":\"keep\"").And.NotContain("\"id\":\"drop\"");
    }

    [UnitTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}/impact")]
    public async Task GetSharedStyleImpact_TenantAdminOnStandaloneAndUnscopedStyles_MatchesWriteAuthorization()
    {
        var graph = BuildMultiTenantStyleGraph();
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.GetStyleAsync("standalone-style", Arg.Any<CancellationToken>())
            .Returns(new StyleCatalogRecord { StyleId = "standalone-style", MapLibreStyleJson = """{"version":8,"layers":[]}""" });
        var projection = Substitute.For<IOgcStyleProjection>();
        projection.GetSharedStyleImpactAsync(Arg.Any<SharedStyleImpactRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new SharedStyleImpact
            {
                StyleId = call.Arg<SharedStyleImpactRequest>().StyleId,
                StoredVersion = 1,
                ReportedVersion = 1,
                EntityTag = "\"v1-abc\"",
                ContentHash = "abc",
                ImpactHash = "def",
                ImpactComplete = true,
                Associations = [],
                Consumers = []
            });

        await using var app = BuildImpactApp(graph, catalog, projection);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(static candidate => candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "GetSharedStyleImpact");

        var standaloneStatus = await InvokeImpactAsync(app.Services, endpoint, "standalone-style");
        var unscopedStatus = await InvokeImpactAsync(app.Services, endpoint, "unscoped-layer");
        var ownTenantStatus = await InvokeImpactAsync(app.Services, endpoint, "tenant-a-layer");

        standaloneStatus.Status.Should().Be(StatusCodes.Status403Forbidden);
        standaloneStatus.Body.Should().NotContain("impactHash");
        unscopedStatus.Status.Should().Be(StatusCodes.Status404NotFound);
        ownTenantStatus.Status.Should().Be(StatusCodes.Status200OK);
        ownTenantStatus.Body.Should().Contain("\"canEdit\":true");
    }

    private static MetadataV2Graph BuildMultiTenantStyleGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("unscoped-layer", "UnscopedLayer", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("tenant-a-layer", "TenantALayer", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .Build();
        return graph with
        {
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == "tenant-a-layer"
                ? resource with { Metadata = resource.Metadata with { Tenant = "tenant-a" } }
                : resource).ToArray()
        };
    }

    private static WebApplication BuildImpactApp(
        MetadataV2Graph graph,
        IStyleCatalog catalog,
        IOgcStyleProjection projection)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-a");
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(projection);
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton(tenant);
        builder.Services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        builder.Services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        builder.Services.AddSingleton(Options.Create(new TenantContextOptions
        {
            Enabled = true,
            TenantClaimTypes = ["tenant_id"]
        }));
        var app = builder.Build();
        app.MapOgcStylesEndpoints();
        return app;
    }

    private static async Task<(int Status, string Body)> InvokeImpactAsync(
        IServiceProvider services,
        RouteEndpoint endpoint,
        string styleId)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "admin"), new Claim("tenant_id", "tenant-a")],
                "test")),
            Response = { Body = new MemoryStream() }
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/ogc/styles/{styleId}/impact";
        context.Request.RouteValues["styleId"] = styleId;

        await endpoint.RequestDelegate!(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    private static DefaultHttpContext CreateViewerContext()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "viewer")],
                "test"))
        };
    }
}
