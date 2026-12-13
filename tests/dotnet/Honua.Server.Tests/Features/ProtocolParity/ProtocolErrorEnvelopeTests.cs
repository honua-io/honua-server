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
// its clients parse and a structured body, never an empty 404 or a bare 400.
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

    public static TheoryData<string, ParityError> ActiveCases => Rows(issue: null);

    public static TheoryData<string, ParityError> EmptyMethodNotAllowedCases => Rows(issue: ParityKnownErrorGaps.EmptyMethodNotAllowed);

    [IntegrationTheory]
    [MemberData(nameof(ActiveCases))]
    [MemberData(nameof(EmptyMethodNotAllowedCases), Skip = "#11079: WFS, MCP and the admin layer export answer a wrong method with an empty 405.")]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task Error_SameClientErrorOnEveryProtocol_AnswersItsStatusInAStructuredErrorDocument(string surface, ParityError error)
    {
        var answer = await ProtocolReadParityTests.Surfaces.Single(candidate => candidate.Name == surface)
            .ProvokeAsync(fixture, fixture[ErrorLayer], error);

        using (new AssertionScope($"{surface} {answer.Request} answered {answer.Status} {answer.MediaType}: {Excerpt(answer.Body)}"))
        {
            answer.Status.Should().Be((int)error);
            ParityErrors.ErrorMediaTypes.Should().Contain(answer.MediaType);
            answer.IsStructured.Should().BeTrue("the error body must be a non-empty error document");
        }
    }

    private static TheoryData<string, ParityError> Rows(int? issue)
    {
        var rows = new TheoryData<string, ParityError>();
        foreach (var (surface, error) in Matrix.Where(row => ParityKnownErrorGaps.IssueFor(row.Surface, row.Error) == issue))
        {
            rows.Add(surface, error);
        }

        return rows;
    }

    private static string Excerpt(string body) => body.Length <= 400 ? body : body[..400] + "…";
}

// A surface that does not yet answer an error with an error document: its rows run as skipped theory rows
// naming the open issue. Delete the entry in the change that fixes the issue to turn them on.
public static class ParityKnownErrorGaps
{
    public const int EmptyMethodNotAllowed = 11079;

    private static readonly HashSet<string> _routingAnswersMethodNotAllowed = new(StringComparer.Ordinal)
    {
        "wfs-geojson", "wfs-csv", "mcp", "export-csv",
    };

    public static int? IssueFor(string surface, ParityError error)
        => error == ParityError.MethodNotAllowed && _routingAnswersMethodNotAllowed.Contains(surface) ? EmptyMethodNotAllowed : null;
}
