// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using FluentAssertions.Execution;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ProtocolParity;

[CollectionDefinition(Name)]
public sealed class ProtocolParitySuite : ICollectionFixture<ProtocolParityFixture>
{
    public const string Name = "Protocol parity";
}

// One client error, every protocol surface: each must answer with the error's status, an error media type
// its clients parse and an error document, never an empty 404 or a bare 400.
[Collection(ProtocolParitySuite.Name)]
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.Stac,
    TestProtocols.FeatureServer, TestProtocols.Admin, TestProtocols.Grpc, TestProtocols.Mcp)]
public sealed class ProtocolErrorEnvelopeTests(ProtocolParityFixture fixture)
{
    private static readonly string ErrorLayer = ParityLayers.ElevatedPoints.Key;

    public static IEnumerable<(string Surface, ParityError Error)> Matrix =>
        from surface in ProtocolReadParityTests.Surfaces
        from error in ParityErrors.All
        where surface.Raises(error)
        select (surface.Name, error);

    public static TheoryData<string, ParityError> Cases
    {
        get
        {
            var rows = new TheoryData<string, ParityError>();
            foreach (var (surface, error) in Matrix)
            {
                rows.Add(surface, error);
            }

            return rows;
        }
    }

    [IntegrationTheory]
    [MemberData(nameof(Cases))]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task Error_SameClientErrorOnEveryProtocol_AnswersItsStatusInAnErrorDocument(string surface, ParityError error)
    {
        var answer = await ProtocolReadParityTests.Surfaces.Single(candidate => candidate.Name == surface)
            .ProvokeAsync(fixture, fixture[ErrorLayer], error);

        using (new AssertionScope($"{surface} {answer.Request} answered {answer.Status} {answer.MediaType}: {Excerpt(answer.Body)}"))
        {
            answer.Status.Should().Be((int)error);
            ParityErrors.ErrorMediaTypes.Should().Contain(answer.MediaType);
            answer.IsErrorDocument.Should().BeTrue("the body must be an error document that names the error");
        }
    }

    // Paths outside the protocol roots, wrong methods on the OGC classic services and the temporal API:
    // {service} and {index} name the error layer's service and its service layer index.
    public static TheoryData<string, string, ParityError> RouteCases => new()
    {
        { "GET", "/api/v1/nope", ParityError.UnknownResource },
        { "GET", "/api/v1/admin/nope", ParityError.UnknownResource },
        { "GET", "/api/v1/temporal/nope", ParityError.UnknownResource },
        { "GET", "/api/v1/exports/nope-nope/current.json", ParityError.UnknownResource },
        { "GET", "/api/v1/exports/nope-nope/v1/collection.json", ParityError.UnknownResource },
        { "GET", "/mcp/nope", ParityError.UnknownResource },
        { "GET", "/ogc/nope", ParityError.UnknownResource },
        { "GET", "/rest/nope", ParityError.UnknownResource },
        { "GET", "/ogc/services/{service}/wms/nope", ParityError.UnknownResource },
        { "DELETE", "/ogc/services/{service}/wms?service=WMS&request=GetCapabilities", ParityError.MethodNotAllowed },
        { "PUT", "/ogc/services/{service}/wmts?service=WMTS&request=GetCapabilities", ParityError.MethodNotAllowed },
        { "PUT", "/api/v1/temporal/services/{service}/layers/{index}/as-of", ParityError.MethodNotAllowed },
        { "DELETE", "/api/v1/temporal/services/{service}/layers/{index}/diff?from=1", ParityError.MethodNotAllowed },
        { "GET", "/nope", ParityError.UnknownResource },
        { "GET", "/wms", ParityError.UnknownResource },
        { "PUT", "/wms", ParityError.UnknownResource },
        { "DELETE", "/wmts", ParityError.UnknownResource },
        { "GET", "/wfsx", ParityError.UnknownResource },
    };

    [IntegrationTheory]
    [MemberData(nameof(RouteCases))]
    [Operation(Operations.Query)]
    [Endpoint("GET /api/v1/{*path}")]
    [Endpoint("GET /mcp/{*path}")]
    [Endpoint("GET /ogc/{*path}")]
    [Endpoint("GET /rest/{*path}")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    [Endpoint("GET /api/v1/exports/{exportId}/current.json")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    [Endpoint("GET /{*path}")]
    public async Task Error_UnmatchedPathOrWrongMethod_AnswersItsStatusInAnErrorDocument(string method, string path, ParityError error)
    {
        var layer = fixture[ErrorLayer];
        var request = path
            .Replace("{service}", layer.ServiceName, StringComparison.Ordinal)
            .Replace("{index}", layer.ServiceLayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var answer = await ParityErrors.SendAsync(ClientFor(request), error, new ParityRequest(new HttpMethod(method), request));

        using (new AssertionScope($"{answer.Request} answered {answer.Status} {answer.MediaType}: {Excerpt(answer.Body)}"))
        {
            answer.Status.Should().Be((int)error);
            ParityErrors.ErrorMediaTypes.Should().Contain(answer.MediaType);
            answer.IsErrorDocument.Should().BeTrue("the body must be an error document that names the error");
        }
    }

    // A credential presented on the MCP transport is an agent credential from then on, so the
    // collection's admin client must never reach an MCP path or later admin writes need approval.
    private HttpClient ClientFor(string path)
        => path.StartsWith("/mcp", StringComparison.Ordinal) ? fixture.McpClient : fixture.Client;

    private static string Excerpt(string body) => body.Length <= 400 ? body : body[..400] + "…";
}

