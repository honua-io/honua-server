// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Types;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Honua.Tests.ParquetUnitSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ExportEndpointTests
{
    private const string CanonicalFeatureServiceId = "svc-test-feature";

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/exports")]
    [InlineData(null, "objectid")]
    [InlineData("OBJECTID", "objectid")]
    [InlineData("parcel_id", "parcel_id")]
    public async Task Export_CanonicalServiceId_WritesTextObjectIdentity(string? requested, string expected)
    {
        if (expected == "parcel_id")
        {
            ConfigurePrimaryField(expected, MetadataV2FieldType.BigInteger);
            await SetDeclaredObjectIdsAsync("objectid + 100");
        }

        try
        {
            var (descriptor, parquet, archive) = await PublishCanonicalAsync(requested);
            descriptor.Identity.Field.Should().Be(expected);
            var tile = MvtTileDecoder.Decode(ReadOnlyTile(archive));
            var features = tile.Layer("layer").Features;
            var tileIds = features
                .Select(feature => feature.Attributes[descriptor.Identity.PmtilesProperty].Should().BeOfType<string>().Which)
                .ToArray();
            var parquetIds = await ReadParquetIdentitiesAsync(parquet, descriptor.Identity.GeoparquetColumn);

            tileIds.Should().NotBeEmpty().And.OnlyHaveUniqueItems().And.BeSubsetOf(parquetIds);
            parquetIds.Should().HaveCount(checked((int)descriptor.Capture.FeatureCount)).And.OnlyHaveUniqueItems();

            if (expected == "parcel_id")
            {
                features.Select(feature => feature.Attributes["objectid"].Should().BeOfType<ulong>().Which)
                    .Should().BeEquivalentTo(tileIds.Select(id => ulong.Parse(id, System.Globalization.CultureInfo.InvariantCulture) + 100));
            }
        }
        finally
        {
            if (expected == "parcel_id")
            {
                await SetDeclaredObjectIdsAsync("objectid");
            }
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_LegacyJsonIntegerIdentity_JoinsBothArtifactsExactly()
    {
        const string field = "id";
        var legacyId = new MetadataV2Field
        {
            Name = field,
            Type = MetadataV2FieldType.BigInteger
        };
        _fixture.MutateV2Graph(graph => graph with
        {
            Resources = graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-0"
                ? resource with { SchemaFields = [legacyId, .. resource.SchemaFields] }
                : resource).ToArray()
        });
        await _fixture.Postgres.ExecuteAsync($$"""
            UPDATE "{{_fixture.CurrentSchema}}".features
            SET attributes = attributes || jsonb_build_object('id',
                CASE objectid WHEN 1 THEN 42.0 WHEN 2 THEN 9007199254740993.0 ELSE objectid::numeric END)
            WHERE layer_id = 0 AND objectid BETWEEN 1 AND 5;
            """);
        try
        {
            var (descriptor, parquet, archive) = await PublishCanonicalAsync(field);
            descriptor.Identity.Field.Should().Be(field);
            var parquetIds = await ReadParquetIdentitiesAsync(parquet, field);
            parquetIds.Should().BeEquivalentTo(new[] { "42", "9007199254740993", "3", "4", "5" });
            MvtTileDecoder.Decode(ReadOnlyTile(archive)).Layer("layer").Features
                .Select(feature => feature.Attributes[field].Should().BeOfType<string>().Which)
                .Should().BeEquivalentTo(new[] { "42", "9007199254740993", "4", "5" });
        }
        finally
        {
            await _fixture.Postgres.ExecuteAsync($$"""
                UPDATE "{{_fixture.CurrentSchema}}".features SET attributes = attributes - 'id'
                WHERE layer_id = 0 AND objectid BETWEEN 1 AND 5;
                """);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_DeclaredTextObjectId_PreservesTheStableAttribute()
    {
        ConfigurePrimaryField("objectid", MetadataV2FieldType.String);
        await SetDeclaredObjectIdsAsync("'parcel-' || objectid");
        try
        {
            var (descriptor, parquet, archive) = await PublishCanonicalAsync("OBJECTID");
            descriptor.Identity.Field.Should().Be("objectid");
            descriptor.Identity.Stable.Should().BeTrue();

            var parquetIds = await ReadParquetIdentitiesAsync(parquet, "objectid");
            parquetIds.Should().BeEquivalentTo("parcel-1", "parcel-2", "parcel-3", "parcel-4", "parcel-5");
            var query = new FeatureQuery { PreserveDeclaredObjectId = true };
            (await ReadStreamedObjectIdsAsync(query)).Should().BeEquivalentTo(parquetIds);
            (await ReadStreamedObjectIdsAsync(query with { ObjectIds = [long.MaxValue] })).Should().BeEmpty();
            (await ReadStreamedObjectIdsAsync(query, new GeoParquetLimits
            {
                OrderByBboxHilbert = true,
                MaxRowsPerBatch = 2
            })).Should().BeEquivalentTo(parquetIds);
            var tile = MvtTileDecoder.Decode(ReadOnlyTile(archive));
            tile.Layer("layer").Features
                .Select(feature => feature.Attributes["objectid"].Should().BeOfType<string>().Which)
                .Should().BeEquivalentTo(new[] { "parcel-1", "parcel-2", "parcel-4", "parcel-5" });
        }
        finally
        {
            await SetDeclaredObjectIdsAsync("objectid");
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_StorageIndexDiffersFromPublicationIndex_UsesTheResolvedPublication()
    {
        _fixture.MutateV2Graph(graph => graph with
        {
            Publications = graph.Publications.Select(publication => publication.Metadata.Id == "pub-feature-0"
                ? publication with { LayerIndex = 37 }
                : publication).ToArray()
        });

        var (descriptor, _, _) = await PublishCanonicalAsync("objectid");

        descriptor.SourceLayer.Layer.Should().Be("res-layer-0");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task CreateExport_AmbiguousStorageAlias_RefusesTheSource()
    {
        _fixture.MutateV2Graph(graph =>
        {
            var publication = graph.Publications.Single(item => item.Metadata.Id == "pub-feature-0");
            return graph with
            {
                Publications =
                [
                    .. graph.Publications.Select(item => item == publication ? publication with { LayerIndex = 37 } : item),
                    publication with
                    {
                        Metadata = publication.Metadata with { Id = "pub-feature-alias", Name = "alias" },
                        Identifier = new MetadataV2LayerIdentifier { Value = "38", IsNumeric = true },
                        LayerIndex = 38,
                        ServiceLocalId = "38",
                        IsPrimary = false
                    }
                ]
            };
        });

        using var response = await _client.PostAsJsonAsync(ExportsRoute, new
        {
            source = new { kind = "layer", serviceId = CanonicalFeatureServiceId, layerId = WebAppFixture.TestLayerId },
            exportId = _exportId
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    public async Task OpenExportSource_AuthorizedRevisionIsStale_RefusesTheQueuedRequest()
    {
        var services = _fixture.Services;
        var graph = services.GetRequiredService<IMetadataV2GraphProvider>();
        var original = await graph.GetCurrentAsync();
        var request = AuthorizedExportRequest(original.Revision);
        ExportLayerSource.ResolveAuthorizedPublication(original, request).Should().NotBeNull();
        var stale = request with { ExportMetadataRevision = original.Revision - 1 };

        var open = () => ExportLayerSource.OpenAsync(graph, services, stale, CancellationToken.None);

        await open.Should().ThrowAsync<ExportException>().WithMessage("*metadata changed or could not be verified*");
    }

    private async Task<IReadOnlyList<string>> ReadStreamedObjectIdsAsync(FeatureQuery query, GeoParquetLimits? limits = null)
    {
        var services = _fixture.Services;
        var graph = services.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graph.GetCurrentAsync();
        var source = await ExportLayerSource.OpenAsync(graph, services, AuthorizedExportRequest(snapshot.Revision), CancellationToken.None);
        var reader = await source.ResolveReaderAsync(graph, services, CancellationToken.None);
        var streaming = reader.Should().BeAssignableTo<IStreamingFeatureStore>().Which;
        var features = streaming.StreamFeaturesAsync(source.StorageLayerId, query);
        var (stream, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(
            features, source.Resource, new GeoParquetStreamEncodingOptions
            {
                ObjectIdFieldName = "objectid",
                WriteObjectIdAsText = true,
                ReturnGeometry = true,
                OutputSrid = SpatialReference.WGS84.Wkid,
                EncodingLimits = limits
            });

        await using (stream)
        using (var bytes = new MemoryStream())
        {
            await stream.CopyToAsync(bytes);
            return await ReadParquetIdentitiesAsync(bytes.ToArray(), "objectid", limits?.OrderByBboxHilbert == true
                ? GeoParquetFeatureWriter.HilbertBboxCenterOrder
                : null);
        }
    }

    private static TileOperationStartRequest AuthorizedExportRequest(long revision) => new()
    {
        Operation = TileCacheExecutionSpecBuilder.ExportOperation,
        ServiceId = CanonicalFeatureServiceId,
        LayerId = WebAppFixture.TestLayerId,
        ExportMetadataRevision = revision,
        ExportPublicationId = "pub-feature-0"
    };

    private void ConfigurePrimaryField(string name, MetadataV2FieldType type)
        => _fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field
        {
            Name = name,
            Type = type,
            SemanticRoles = ["id.primary"]
        });

    private Task SetDeclaredObjectIdsAsync(string expression)
        => _fixture.Postgres.ExecuteAsync($$"""
            UPDATE "{{_fixture.CurrentSchema}}".features
            SET attributes = attributes || jsonb_build_object('objectid', {{expression}})
            WHERE layer_id = 0 AND objectid BETWEEN 1 AND 5;
            """);

    private async Task<(ExportVersion Descriptor, byte[] Parquet, byte[] Archive)> PublishCanonicalAsync(string? requested)
    {
        var (status, json) = await RunAsync(new
        {
            source = new { kind = "layer", serviceId = CanonicalFeatureServiceId, layerId = WebAppFixture.TestLayerId },
            exportId = _exportId,
            identityField = requested,
            minZoom = 0,
            maxZoom = 0
        });
        using var completed = json!;
        status.Should().Be(OperationStatus.Completed, Property(completed.RootElement, "errorMessage").ToString());
        var published = Property(completed.RootElement, "publishedExportVersion").Deserialize<PublishedExportVersion>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var descriptor = await ReadCollectionAsync(published.CollectionKey);
        descriptor.SourceLayer.Service.Should().Be(CanonicalFeatureServiceId);
        return (descriptor,
            await ReadBytesAsync(ArtifactKey(published, descriptor.Artifacts.Geoparquet.Href)),
            await ReadBytesAsync(ArtifactKey(published, descriptor.Artifacts.Pmtiles.Href)));
    }

    private static async Task<IReadOnlyList<string>> ReadParquetIdentitiesAsync(byte[] parquet, string field, string? rowOrder = null)
    {
        using var reader = ArrowParquetTestReader.Open(parquet);
        reader.Schema.FieldsList.Single(column => column.Name == field).DataType.Should().BeOfType<StringType>();
        if (rowOrder is not null)
        {
            reader.Schema.Metadata[GeoParquetFeatureWriter.RowOrderMetadataKey].Should().Be(rowOrder);
        }

        using var batches = reader.GetRecordBatchReader();
        var ids = new List<string>();
        while (await batches.ReadNextRecordBatchAsync() is { } batch)
        {
            using (batch)
            {
                var values = (StringArray)batch.Column(field);
                ids.AddRange(Enumerable.Range(0, values.Length).Select(index => values.GetString(index)!));
            }
        }

        return ids;
    }

    private static byte[] ReadOnlyTile(byte[] archive)
    {
        var header = PMTilesHeader.ReadFrom(archive);
        var root = archive.AsSpan(checked((int)header.RootDirectoryOffset), checked((int)header.RootDirectoryLength));
        var entry = PMTilesDirectory.DeserializeEntries(PMTilesDirectory.Decompress(root.ToArray(), header.InternalCompression)).Single();
        var payload = archive.AsSpan(checked((int)(header.TileDataOffset + entry.Offset)), checked((int)entry.Length));
        return PMTilesDirectory.Decompress(payload.ToArray(), header.TileCompression);
    }
}
