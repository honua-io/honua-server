// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20StoredQueryParameterIsolationTests
{
    private const string FilterWithVersionPlaceholder =
        """
        <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
          <fes:PropertyIsEqualTo>
            <fes:ValueReference>name</fes:ValueReference>
            <fes:Literal>${version}</fes:Literal>
          </fes:PropertyIsEqualTo>
        </fes:Filter>
        """;

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task PostGetFeature_StoredQueryParameterNamedRequest_DoesNotSmuggleDropStoredQuery()
    {
        var translated = new List<FilterExpression>();
        var handler = Wfs20StoredQuerySubstitutionTests.CreateHandler(expression => translated.Add(expression));
        var storedQueries = new InMemoryWfsStoredQueryStore();
        await SeedManagedQueryAsync(storedQueries, "urn:test:keep-me");
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(storedQueries);

        var xml = """
            <wfs:GetFeature xmlns:wfs="http://www.opengis.net/wfs/2.0" service="WFS" version="2.0.0" outputFormat="application/geo+json">
              <wfs:StoredQuery id="urn:test:keep-me">
                <wfs:Parameter name="REQUEST">DropStoredQuery</wfs:Parameter>
                <wfs:Parameter name="VERSION">1.1.0</wfs:Parameter>
              </wfs:StoredQuery>
            </wfs:GetFeature>
            """;
        var (status, body) = await PostXmlAsync(services, handler, xml);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().NotContain("DropStoredQueryResponse");
        var remaining = await storedQueries.GetAsync(new WfsStoredQueryKey("__global__", "urn:test:keep-me"), CancellationToken.None);
        remaining.Should().NotBeNull();
        translated.Should().ContainSingle();
        Wfs20StoredQuerySubstitutionTests.CollectLiterals(translated[0]).Should().Equal("1.1.0");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task PostGetFeature_StoredQueryParameterNamedVersion_SubstitutesWithoutAlteringWfsVersion()
    {
        var translated = new List<FilterExpression>();
        var handler = Wfs20StoredQuerySubstitutionTests.CreateHandler(expression => translated.Add(expression));
        var storedQueries = new InMemoryWfsStoredQueryStore();
        await SeedManagedQueryAsync(storedQueries, "urn:test:by-version");
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(storedQueries);

        var xml = """
            <wfs:GetFeature xmlns:wfs="http://www.opengis.net/wfs/2.0" service="WFS" version="2.0.0" outputFormat="application/geo+json">
              <wfs:StoredQuery id="urn:test:by-version">
                <wfs:Parameter name="version">v42</wfs:Parameter>
              </wfs:StoredQuery>
            </wfs:GetFeature>
            """;
        var (status, body) = await PostXmlAsync(services, handler, xml);

        status.Should().Be(StatusCodes.Status200OK, body);
        translated.Should().ContainSingle();
        Wfs20StoredQuerySubstitutionTests.CollectLiterals(translated[0]).Should().Equal("v42");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task PostGetFeature_BuiltInGetFeatureByIdParameter_StillResolvesFeatureId()
    {
        var handler = Wfs20StoredQuerySubstitutionTests.CreateHandler(_ => { });
        var storedQueries = new InMemoryWfsStoredQueryStore();
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(storedQueries);

        var xml = """
            <wfs:GetFeature xmlns:wfs="http://www.opengis.net/wfs/2.0" service="WFS" version="2.0.0">
              <wfs:StoredQuery id="urn:ogc:def:query:OGC-WFS::GetFeatureById">
                <wfs:Parameter name="id">default.cities.1</wfs:Parameter>
              </wfs:StoredQuery>
            </wfs:GetFeature>
            """;
        var (status, body) = await PostXmlAsync(services, handler, xml);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("cities");
    }

    internal static async Task SeedManagedQueryAsync(InMemoryWfsStoredQueryStore store, string id)
    {
        var definition = new Wfs20Handler.StoredQueryDefinition(
            Id: id,
            Title: "Versioned query",
            Abstract: null,
            ReturnFeatureTypes: "cities",
            Language: "urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression",
            QueryTypeNames: "cities",
            FilterXml: FilterWithVersionPlaceholder,
            Parameters: [new Wfs20Handler.StoredQueryParameter("version", "xsd:string")]);
        await store.TryCreateAsync(
            new WfsStoredQueryEntry(
                new WfsStoredQueryKey("__global__", id),
                Wfs20Handler.SerializeStoredQueryDefinition(definition)),
            CancellationToken.None);
    }

    private static Task<(int Status, string Body)> PostXmlAsync(
        IServiceProvider services,
        Wfs20Handler handler,
        string xml)
        => PostXmlAsync(services, handler, (xml, string.Empty));

    internal static async Task<(int Status, string Body)> PostXmlAsync(
        IServiceProvider services,
        Wfs20Handler handler,
        (string Xml, string QueryString) request)
    {
        var bytes = Encoding.UTF8.GetBytes(request.Xml);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "test")),
            Response = { Body = new MemoryStream() }
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.QueryString = new QueryString(request.QueryString);
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;

        var result = await Wfs20DispatcherEndpoint.HandleWfsRequest(
            context,
            handler,
            NullLogger<Wfs20Endpoints.Wfs20EndpointsLog>.Instance);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }
}
