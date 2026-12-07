// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ExportFeatureCaptureTests
{
    private static readonly MetadataV2Object Parcels = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "parcels" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = true },
            new MetadataV2Field { Name = "tmk", Type = MetadataV2FieldType.String, Nullable = true },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "shape"
        }
    };

    [UnitTest]
    public async Task Read_DuplicateIdentityValues_IsRefused()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, [Feature(1, "111"), Feature(2, "111")]));

        var read = () => ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("*Identity field 'tmk' must hold a unique, non-empty value for every feature.*");
    }

    [UnitTest]
    public async Task Read_LayerOverTheFeatureCap_IsRefusedBeforeAnyRowIsRead()
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();
        reader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(600_000L);

        var read = () => ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await read.Should().ThrowAsync<ExportException>()
            .WithMessage("Export supports at most 500000 features per layer; this layer has 600000.");
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        ((IStreamingFeatureStore)reader).DidNotReceive()
            .StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Read_StreamingReader_ReadsOneCursorUnderTheJobBudgetAndKeepsOnlyAThumbnailSample()
    {
        const int featureCount = 25_000;
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();
        reader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns((long)featureCount);
        var streamed = default(FeatureQuery);
        ((IStreamingFeatureStore)reader).StreamFeaturesAsync(7, Arg.Do<FeatureQuery>(query => streamed = query), Arg.Any<CancellationToken>())
            .Returns(ParcelSquares(featureCount));

        await using var capture = await ExportFeatureCapture.ReadAsync(Source(reader), CancellationToken.None);

        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        streamed.StatementBudget.Should().Be(ExportFeatureCapture.ReadBudget);
        capture.FeatureCount.Should().Be(featureCount);
        capture.ThumbnailFeatures.Count.Should().BeLessThanOrEqualTo(ExportThumbnail.MaxFeatures);
        capture.ThumbnailFeatures[^1].Id.Should().BeGreaterThan(featureCount - 3, "the sample spreads over the whole layer");
        capture.Bounds.Should().Equal(0, 0, featureCount, 1);
        capture.GeoParquet.Position.Should().Be(0);
        capture.GeoParquet.Length.Should().BeGreaterThan(0);
    }

    private static ExportCaptureSource Source(IFeatureReader reader) => new()
    {
        Reader = reader,
        StorageLayerId = 7,
        Resource = Parcels,
        Fields = ExportFields.Resolve(Parcels, "tmk"),
        Limits = new LimitsOptions(),
        FileMetadata = ImmutableDictionary<string, string>.Empty
    };

    private static async IAsyncEnumerable<Feature> ParcelSquares(int count)
    {
        var writer = new WKBWriter();
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        for (var id = 1; id <= count; id++)
        {
            await Task.Yield();
            var square = factory.ToGeometry(new Envelope(id - 1, id, 0, 1));
            yield return Feature(id, $"tmk-{id}") with { Geometry = writer.Write(square) };
        }
    }

    private static Feature Feature(long id, string tmk) => new()
    {
        Id = id,
        Geometry = null,
        Attributes = new Dictionary<string, object?> { ["objectid"] = id, ["tmk"] = tmk }.ToImmutableDictionary()
    };
}
