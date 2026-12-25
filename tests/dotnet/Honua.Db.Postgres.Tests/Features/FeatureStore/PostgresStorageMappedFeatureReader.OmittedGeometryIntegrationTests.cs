// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    public async Task QueryPage_NonFiniteAndStoredNullGeometries_LogsAndCountsOnlyServedGuardOmissions()
    {
        await SeedOmittedGeometryRowsAsync();
        var layerId = $"res-omitted-page-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = CreateEnabledOmissionLogger();
        var reader = CreateOmissionReader(logger, layerId);

        // Limit 4 leaves row 5 as an unserved probe row, so only row 4 counts as served without geometry.
        var page = await reader.QueryPageAsync(1, new FeatureQuery { Limit = 4 });
        page.Items.Select(item => item.Id).Should().Equal(1, 2, 3, 4);
        page.HasMoreResults.Should().BeTrue();
        page.Items[0].Geometry.Should().NotBeNull();
        page.Items[2].Geometry.Should().BeNull("stored NULL geometry remains null");
        page.Items[3].Geometry.Should().BeNull("non-finite geometry is served without geometry");
        metrics.Should().Equal(1L);
        AssertOmissionWarningLogged(logger, new GeometryOmissionReport(layerId, OmittedCount: 1, OutputSrid: 4326));

        var clean = await reader.QueryPageAsync(1, new FeatureQuery { ObjectIds = [1L, 3L], Limit = 10 });
        clean.Items.Should().HaveCount(2);
        metrics.Should().Equal(1L);
    }

    [IntegrationTest]
    public async Task TryOpenCountedPageAsync_OmittedGeometryAtPageBoundary_ReportsOnlyServedRows()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry(LineString, 4326)
            USING ST_MakeLine(geom, ST_SetSRID(ST_MakePoint(-157, CASE WHEN objectid = 2 THEN 91 ELSE 22 END), 4326));
            """);
        var layerId = $"res-omitted-counted-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = CreateEnabledOmissionLogger();
        var reader = CreateOmissionReader(logger, layerId, MetadataV2GeometryType.LineString);
        var query = new FeatureQuery
        {
            Limit = 1,
            OutputSrid = 32604,
            SpatialFilter = EnvelopeFilter(new Envelope(-159, -155, 20, 23))
        };

        await using (var page = await reader.TryOpenCountedPageAsync(1, query))
        {
            page!.TotalCount.Should().Be(2);
            var rows = await page.StreamWithProbeAsync().ToArrayAsync();
            rows.Select(row => row.Id).Should().Equal(1, 2);
            rows[0].Geometry.Should().NotBeNull();
            rows[1].Geometry.Should().BeNull("the probe crosses latitude 90 and cannot be projected");
        }
        metrics.Should().BeEmpty();

        await using (var page = await reader.TryOpenCountedPageAsync(1, query with { Limit = 2 }))
        {
            page!.TotalCount.Should().Be(2);
            var rows = await page.StreamWithProbeAsync().ToArrayAsync();
            rows[1].Geometry.Should().BeNull();
        }
        metrics.Should().Equal(1L);
        AssertOmissionWarningLogged(logger, new GeometryOmissionReport(layerId, OmittedCount: 1, OutputSrid: 32604));
    }

    [IntegrationTest]
    public async Task StreamFeatures_NonFiniteAndStoredNullGeometries_LogsAndCountsOnlyGuardOmissions()
    {
        await SeedOmittedGeometryRowsAsync();
        var layerId = $"res-omitted-stream-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = CreateEnabledOmissionLogger();
        var reader = CreateOmissionReader(logger, layerId);

        var streamed = new List<Feature>();
        await foreach (var feature in reader.StreamFeaturesAsync(1, new FeatureQuery()))
        {
            streamed.Add(feature);
        }

        streamed.Select(item => item.Id).Should().Equal(1, 2, 3, 4, 5);
        streamed[2].Geometry.Should().BeNull();
        streamed[3].Geometry.Should().BeNull();
        streamed[4].Geometry.Should().BeNull();
        metrics.Should().Equal(2L);
        AssertOmissionWarningLogged(logger, new GeometryOmissionReport(layerId, OmittedCount: 2, OutputSrid: 4326));
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_NonFinitePointsAndStoredNull_LogsAndCountsOnlyOmittedPoints()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (3, NULL, 'stored null'),
                (4, ST_SetSRID(ST_MakePoint('NaN'::float8, 21.3), 4326), 'nan x'),
                (5, ST_SetSRID(ST_GeomFromText('LINESTRING(-157.8 21.3,-156.3 20.8)'), 4326), 'line'),
                (6, ST_SetSRID(ST_MakePoint(-157.8, 'Infinity'::float8), 4326), 'infinite y');
            """);

        var layerId = $"res-omitted-raw-{Guid.NewGuid():N}";
        var metrics = new List<long>();
        using var listener = StartOmissionMetricListener(layerId, metrics);
        var logger = CreateEnabledOmissionLogger();
        var raw = CreateOmissionReader(logger, layerId).Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        // Limit 5 leaves row 6 as an unserved probe row; only row 4 counts as an omitted point.
        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 5, OutputSrid = 32604 });
        page.Items.Select(item => item.Id).Should().Equal(1, 2, 3, 4, 5);
        page.HasMoreResults.Should().BeTrue();
        page.Items.Take(2).Should().OnlyContain(item => item.X.HasValue && item.Y.HasValue);
        page.Items.Skip(2).Should().OnlyContain(item => item.X == null && item.Y == null);
        metrics.Should().Equal(1L);
        AssertOmissionWarningLogged(logger, new GeometryOmissionReport(layerId, OmittedCount: 1, OutputSrid: 32604));
    }

    [IntegrationTheory]
    [InlineData(3857)]
    [InlineData(3395)]
    public async Task Query_LongitudeBeyondTheAntimeridianIntoAProjectedCrs_ReturnsTheSamePlaceInRange(int outputSrid)
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (11, ST_SetSRID(ST_MakePoint(183, 10), 4326), 'beyond'),
                (12, ST_SetSRID(ST_MakePoint(-177, 10), 4326), 'in range'),
                (13, ST_GeomFromText('LINESTRING(178 10, 182 10)', 4326), 'across'),
                (14, ST_GeomFromText('MULTILINESTRING((178 10, 180 10), (-180 10, -178 10))', 4326), 'cut');
            """);
        var reader = CreateOmissionReader(CreateEnabledOmissionLogger(), $"res-turned-{Guid.NewGuid():N}");
        var query = new FeatureQuery { ObjectIds = [11L, 12L, 13L, 14L], OutputSrid = outputSrid };

        var encoded = (await reader.QueryAsync(1, query)).Items.ToDictionary(item => item.Id, item => new WKBReader().Read(item.Geometry!));
        var raw = await ((IPagedRawGeoServicesFeatureStore)reader).QueryGeoServicesRawPointPageAsync(1, query with { ObjectIds = [11L, 12L], Limit = 2 });

        encoded[11].Coordinate.Distance(encoded[12].Coordinate).Should().BeLessThan(0.01);
        encoded[13].EnvelopeInternal.Width.Should().BeApproximately(encoded[14].EnvelopeInternal.Width, 0.01);
        raw.Items[0].X.Should().BeApproximately(raw.Items[1].X!.Value, 0.01);
    }

    private Task SeedOmittedGeometryRowsAsync()
        => _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (3, NULL, 'stored null'),
                (4, ST_SetSRID(ST_MakePoint('NaN'::float8, 21.3), 4326), 'nan x'),
                (5, ST_SetSRID(ST_MakePoint(-157.8, 'Infinity'::float8), 4326), 'infinite y');
            """);

    private PostgresStorageMappedFeatureReader CreateOmissionReader(
        ILogger logger, string resourceId, MetadataV2GeometryType? sourceGeometryType = null)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = "Cities" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = sourceGeometryType ?? MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
            },
            SchemaFields =
            [
                new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new() { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] },
                new() { Name = "name", Type = MetadataV2FieldType.String },
                new() { Name = "population", Type = MetadataV2FieldType.Integer },
            ],
        };
        var mapping = new FeatureStorageMapping(
            TableName: "cities",
            SchemaName: _schema,
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "geom",
            StorageSrid: 4326,
            ProviderOptions: sourceGeometryType.HasValue
                ? new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" }
                : null);
        return new PostgresStorageMappedFeatureReader(
            new FixtureConnectionProvider(_fixture.ConnectionString),
            DictionaryPool,
            resource,
            mapping,
            connection: null,
            connectionEncryptionService: null,
            readSecurity: new(null, null, null, null),
            logger: logger);
    }

    private static ILogger CreateEnabledOmissionLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static void AssertOmissionWarningLogged(ILogger logger, GeometryOmissionReport expected)
    {
        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(id => id.Id == 7146),
            Arg.Is<object>(state =>
                state.ToString()!.Contains($"{expected.OmittedCount} feature(s)", StringComparison.Ordinal) &&
                state.ToString()!.Contains(expected.LayerId!, StringComparison.Ordinal) &&
                state.ToString()!.Contains(expected.OutputSrid.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)),
            null,
            Arg.Any<Func<object, Exception?, string>>());
    }

    private static MeterListener StartOmissionMetricListener(string expectedLayerId, List<long> recorded)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == FeatureGeometryOmissionMetrics.MeterName &&
                    instrument.Name == FeatureGeometryOmissionMetrics.OmittedCounterName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == FeatureGeometryOmissionMetrics.LayerIdTag &&
                    string.Equals(tag.Value as string, expectedLayerId, StringComparison.Ordinal))
                {
                    lock (recorded)
                    {
                        recorded.Add(measurement);
                    }

                    break;
                }
            }
        });
        listener.Start();
        return listener;
    }
}
