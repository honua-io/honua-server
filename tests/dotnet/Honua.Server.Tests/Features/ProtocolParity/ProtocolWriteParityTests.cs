// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using FluentAssertions.Execution;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ProtocolParity;

// Every write protocol creates and then moves a feature on each write shape, and every read protocol reads
// it back: a write one protocol stores differently (axis order, CRS, height, layer index) shows up as one
// row per writer and shape. A 2D geometry on the 3D layer is refused the same way on every protocol.
[Protocol(TestProtocols.OgcApiFeatures, TestProtocols.Wfs20, TestProtocols.ODataV4, TestProtocols.FeatureServer, TestProtocols.Grpc,
    TestProtocols.Stac, TestProtocols.Admin, TestProtocols.Mcp)]
[Collection(ProtocolParitySuite.Name)]
public sealed class ProtocolWriteParityTests(ProtocolParityFixture fixture)
{
    private static readonly ParityPosition Elevated = new(543250, 4195450, 7.5);

    private static readonly ParityPosition Flat = Elevated with { Z = null };

    public static readonly IReadOnlyList<IParityWriteSurface> Surfaces =
    [
        new OgcFeaturesWriteSurface(),
        new ODataWriteSurface(),
        new WfsTransactionWriteSurface(),
        new GeoServicesWriteSurface(),
        new GrpcWriteSurface(),
    ];

    public static TheoryData<string, string> Cases
    {
        get
        {
            var cases = new TheoryData<string, string>();
            foreach (var surface in Surfaces)
            {
                foreach (var shape in ParityWriteShapes.All)
                {
                    cases.Add(surface.Name, shape.Key);
                }
            }

            return cases;
        }
    }

    public static TheoryData<string> SurfaceNames => [.. Surfaces.Select(static surface => surface.Name)];

    [IntegrationTheory]
    [MemberData(nameof(Cases))]
    [Operation(Operations.Create, Operations.Update, Operations.Query)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    [Endpoint("GET /stac/collections/{collectionId}/items")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task Write_CreateAndMoveOnEveryProtocol_ReadsBackOnEveryProtocol(string surface, string shape)
    {
        var writer = Surfaces.Single(candidate => candidate.Name == surface);
        var writeShape = ParityWriteShapes.Get(shape);
        var layer = fixture.Editable(writeShape);

        var storedIds = await StoredIdsAsync(layer);
        var created = await writer.CreateAsync(fixture, layer, writeShape.Created);
        AssertAccepted(surface, created);
        var objectId = created.ObjectId!.Value;
        storedIds.Should().NotContain(objectId, "a {0} create stores a new feature", surface);
        (await ReadBackDifferencesAsync(layer, new ParityWrite(objectId, writer.Name, writeShape.Created))).Should().BeEmpty(
            "a feature {0} created on the {1} layer reads back the same on every protocol", surface, shape);

        var moved = await writer.MoveAsync(fixture, layer, new ParityMove(objectId, writeShape.Moved));
        AssertAccepted(surface, moved);
        (await ReadBackDifferencesAsync(layer, new ParityWrite(objectId, writer.Name, writeShape.Moved))).Should().BeEmpty(
            "a feature {0} moved on the {1} layer reads back the same on every protocol", surface, shape);
    }

    [IntegrationTheory]
    [MemberData(nameof(SurfaceNames))]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("POST /odata/Layers({layerId})/Features")]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    [Endpoint("POST /wfs")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Write_GeometryWithoutZOnEveryProtocol_IsRefusedNamingZ(string surface)
    {
        var writer = Surfaces.Single(candidate => candidate.Name == surface);
        var shape = ParityWriteShapes.Elevated;
        var layer = fixture.Editable(shape);
        var created = await writer.CreateAsync(fixture, layer, Elevated);
        AssertAccepted(surface, created);
        var storedIds = await StoredIdsAsync(layer);

        var flatCreate = await writer.CreateAsync(fixture, layer, Flat);
        var flatMove = await writer.MoveAsync(fixture, layer, new ParityMove(created.ObjectId!.Value, Flat));

        AssertRefusedNamingZ(surface, flatCreate);
        AssertRefusedNamingZ(surface, flatMove);
        (await StoredIdsAsync(layer)).Should().Equal(storedIds, "a refused {0} create stores nothing", surface);
        (await ReadBackDifferencesAsync(layer, new ParityWrite(created.ObjectId.Value, writer.Name, Elevated))).Should().BeEmpty(
            "a refused {0} update leaves the stored geometry", surface);
    }

    private static void AssertAccepted(string surface, ParityWriteResult result)
    {
        using (new AssertionScope($"{surface} {result.Request} answered: {result.Body}"))
        {
            result.Accepted.Should().BeTrue();
            result.ObjectId.Should().NotBeNull();
        }
    }

    private static void AssertRefusedNamingZ(string surface, ParityWriteResult result)
    {
        using (new AssertionScope($"{surface} {result.Request} answered: {result.Body}"))
        {
            result.Accepted.Should().BeFalse("a 2D geometry would erase the layer's heights");
            result.Body.Should().Contain("must include z");
        }
    }

    private async Task<IReadOnlyList<long>> StoredIdsAsync(PublishedParityLayer layer)
    {
        var outcome = await ProtocolReadParityTests.Surfaces[0].ReadAsync(fixture, layer, ParityQuery.AllFeatures);
        return [.. outcome.Features!.Select(static feature => feature.Id).Order()];
    }

    private async Task<string> ReadBackDifferencesAsync(PublishedParityLayer layer, ParityWrite write)
    {
        var written = new ParityWrittenFeature(write.ObjectId, write.Name, write.Position.ToGeographic(layer.Layer.StorageSrid));
        var differences = new List<string>();
        foreach (var reader in ProtocolReadParityTests.Surfaces.Where(static reader => ParityKnownReadBackGaps.For(reader.Name) is null))
        {
            var outcome = await reader.ReadAsync(fixture, layer, ParityQuery.AllFeatures);
            differences.AddRange(ParityComparer.WrittenFeatureDifferences(outcome, written)
                .Select(difference => $"{reader.Name} {outcome.Request}: {difference}"));
        }

        return string.Join(Environment.NewLine, differences);
    }
}
