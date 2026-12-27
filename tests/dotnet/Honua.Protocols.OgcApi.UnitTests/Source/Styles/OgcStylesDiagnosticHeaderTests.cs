// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Protocols.Ogc.Api.Styles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Styles;

[Protocol(TestProtocols.OgcApiStyles)]
public sealed class OgcStylesDiagnosticHeaderTests
{
    private const string StyleId = "style-layer-41";

    private static readonly string[] RuleNames = ["class-restricted", "class-unportable", "roads"];

    private const string CanonicalStyle = """
        {"version":8,"layers":[
          {"id":"class-restricted","type":"line","filter":["==",["get","notes"],"x"],"paint":{"line-width":["get","width"]}},
          {"id":"class-unportable","type":"line","filter":["in","x",["get","notes"]]},
          {"id":"road","type":"line","filter":["has","notes"]},
          {"id":"roads","type":"line","paint":{"line-width":["get","width"]}}]}
        """;

    private const string Sld = """
        <StyledLayerDescriptor xmlns="http://www.opengis.net/sld" xmlns:ogc="http://www.opengis.net/ogc" version="1.0.0"><NamedLayer><UserStyle><FeatureTypeStyle>
        <Rule><Name>class-restricted</Name><ogc:Filter><ogc:PropertyIsEqualTo><ogc:PropertyName>notes</ogc:PropertyName><ogc:Literal>x</ogc:Literal></ogc:PropertyIsEqualTo></ogc:Filter><LineSymbolizer /></Rule>
        <Rule><Name>class-unportable</Name><LineSymbolizer /></Rule>
        <Rule><Name>roads</Name><LineSymbolizer /></Rule>
        </FeatureTypeStyle></UserStyle></NamedLayer></StyledLayerDescriptor>
        """;

    [UnitTheory]
    [InlineData("notes", "roads")]
    [InlineData("unrelated", "class-restricted,class-unportable,roads")]
    [Operation(Operations.GetMetadata)]
    public async Task GetStylesheet_SldDiagnostics_NameTheSameRulesAsTheBody(string maskedField, string expectedRules)
    {
        await using var app = BuildApp(maskedField);
        var context = new DefaultHttpContext { RequestServices = app.Services, Response = { Body = new MemoryStream() } };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/ogc/styles/{StyleId}";
        context.Request.RouteValues["styleId"] = StyleId;
        context.Request.Headers.Accept = "application/vnd.ogc.sld+xml;version=1.0";
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(static candidate => candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "GetStylesheet");

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var diagnostics = context.Response.Headers["X-Style-Diagnostics"].ToString();
        foreach (var served in new[] { body, diagnostics })
        {
            RuleNames.Where(name => served.Contains(name, StringComparison.Ordinal)).Should().Equal(expectedRules.Split(','));
        }
    }

    [UnitTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task UpdateStyle_UnsupportedSymbolizersWithControlCharsAndOverflow_WritesSanitizedBoundedHeader()
    {
        await using var app = BuildUpdateStyleApp();
        var context = BuildUpdateStyleContext(app.Services);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(static candidate => candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "UpdateStyle");

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        var header = context.Response.Headers["X-Style-Unsupported-Symbolizers"].ToString();
        header.Should().NotBeNullOrEmpty();
        header.Length.Should().BeLessThan(5 * 1024);
        header.All(static ch => ch is >= (char)0x20 and <= (char)0x7E).Should().BeTrue();
        header.Should().Contain("bad %C3%A9%25symbolizer-0");
        header.Should().EndWith("more diagnostics omitted");
    }

    private static WebApplication BuildUpdateStyleApp()
    {
        var unsupported = Enumerable.Range(0, 350)
            .Select(index => $"renderer-{index}: bad\r\n\u00e9%symbolizer-{index}")
            .ToArray();
        var projection = Substitute.For<IOgcStyleProjection>();
        projection.UpdateStyleAsync(
                StyleId, Arg.Any<string>(), Arg.Any<OgcStyleWriteOptions>(), Arg.Any<CancellationToken>())
            .Returns(new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null, unsupported));

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(projection);
        builder.Services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource("roads", "Roads", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("roads-binding", "roads", "roads", storageLayerId: 41)
            .BuildProvider());
        var app = builder.Build();
        app.MapOgcStylesEndpoints();
        return app;
    }

    private static DefaultHttpContext BuildUpdateStyleContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };
        context.Request.Method = HttpMethods.Put;
        context.Request.Path = $"/ogc/styles/{StyleId}";
        context.Request.RouteValues["styleId"] = StyleId;
        context.Request.ContentType = "application/json";
        var payload = Encoding.UTF8.GetBytes("""{"version":8,"layers":[]}""");
        context.Request.Body = new MemoryStream(payload);
        context.Request.ContentLength = payload.Length;
        return context;
    }

    private static WebApplication BuildApp(string maskedField)
    {
        var projection = Substitute.For<IOgcStyleProjection>();
        projection.GetPublishedStylesheetAsync(StyleId, OgcStyleEncoding.Sld10, Arg.Any<CancellationToken>())
            .Returns(new OgcStylesheet(Sld, "application/vnd.ogc.sld+xml;version=1.0", OgcStyleEncoding.Sld10)
            {
                CanonicalMapLibreJson = CanonicalStyle,
                Diagnostics =
                [
                    "Warning (line-width [class-restricted]): omitted.",
                    "Warning (filter [class-unportable]): filter omitted.",
                    "Warning (line-width [roads]): omitted.",
                ],
            });
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns([maskedField]);

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(projection);
        builder.Services.AddSingleton(masks);
        builder.Services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        builder.Services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource("roads", "Roads", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("roads-binding", "roads", "roads", storageLayerId: 41)
            .BuildProvider());
        var app = builder.Build();
        app.MapOgcStylesEndpoints();
        return app;
    }
}
