// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(int.MaxValue - 1)]
    [InlineData(int.MaxValue)]
    public async Task QueryGeoServicesRawPointPageAsync_AllRowsFit_ReturnsOnlyStoredPoints(int? limit)
    {
        var page = await CreateReader().QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = limit });

        page.Items.Select(item => item.Id).Should().Equal(1, 2);
        page.HasMoreResults.Should().BeFalse();
        page.TotalCount.Should().BeNull();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_LargePage_LeavesProbeForNextPage()
    {
        const int limit = 1025;
        await _fixture.ExecuteAsync($"INSERT INTO {_schema}.cities (objectid) SELECT generate_series(3, {limit + 1});");
        var raw = CreateReader();
        var query = new FeatureQuery { Limit = limit };

        var first = await raw.QueryGeoServicesRawPointPageAsync(1, query);
        var last = await raw.QueryGeoServicesRawPointPageAsync(1, query with { Offset = limit });

        first.Items.Select(item => item.Id).Should().Equal(Enumerable.Range(1, limit).Select(id => (long)id));
        first.HasMoreResults.Should().BeTrue();
        last.Items.Should().ContainSingle().Which.Id.Should().Be(limit + 1);
        last.HasMoreResults.Should().BeFalse();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_ZeroLimitWithRows_ReturnsEmptyPageWithHasMoreResults()
    {
        var page = await CreateReader().QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 0, Offset = 0 });

        page.Items.IsDefault.Should().BeFalse();
        page.Items.Should().BeEmpty();
        page.HasMoreResults.Should().BeTrue();
        page.TotalCount.Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData(1, 2)]
    public async Task QueryGeoServicesRawPointPageAsync_NoRowsInRange_ReturnsEmptyPage(int limit, int offset)
    {
        var page = await CreateReader().QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = limit, Offset = offset });

        page.Items.IsDefault.Should().BeFalse();
        page.Items.Should().BeEmpty();
        page.HasMoreResults.Should().BeFalse();
        page.TotalCount.Should().BeNull();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_MissingProbeKey_ReportsSourceSchemaDrift()
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities DROP CONSTRAINT cities_pkey;
            ALTER TABLE {_schema}.cities ALTER COLUMN objectid DROP NOT NULL;
            UPDATE {_schema}.cities SET objectid = NULL WHERE objectid = 2;
            """);

        var read = () => CreateReader().QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 1 });

        await read.Should().ThrowAsync<SourceSchemaDriftException>();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_MultiplexedConnection_ReadsUtf8FromActiveSession()
    {
        var settings = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = true,
            Multiplexing = true
        };
        var raw = CreateReader(connectionString: settings.ConnectionString);
        var query = new FeatureQuery { Limit = 1, PreferUtf8PointAttributes = true };

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, query);

        var feature = page.Items.Should().ContainSingle().Which;
        using var document = JsonDocument.Parse(feature.Utf8Attributes);
        document.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_OtherClientEncoding_KeepsDecodedText()
    {
        var settings = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            ClientEncoding = "LATIN1",
            Encoding = "iso-8859-1"
        };
        var raw = CreateReader(connectionString: settings.ConnectionString);
        var query = new FeatureQuery { Limit = 1, PreferUtf8PointAttributes = true };

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, query);

        var feature = page.Items.Should().ContainSingle().Which;
        feature.Utf8Attributes.IsEmpty.Should().BeTrue();
        using var document = JsonDocument.Parse(feature.AttributesJson!);
        document.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_Utf8Projection_ReturnsMaskedJsonBytesWithoutMaterializingText()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;
        var query = new FeatureQuery
        {
            Limit = 1,
            EnforcedMaskedFields = ImmutableArray.Create("population"),
        };

        var textPage = await raw.QueryGeoServicesRawPointPageAsync(1, query);
        var bytesPage = await raw.QueryGeoServicesRawPointPageAsync(1, query with { PreferUtf8PointAttributes = true });

        var feature = bytesPage.Items.Should().ContainSingle().Which;
        feature.Utf8Attributes.IsEmpty.Should().BeFalse();
        feature.AttributesJson.Should().BeNull();
        bytesPage.HasMoreResults.Should().BeTrue();
        System.Text.Encoding.UTF8.GetString(feature.Utf8Attributes.Span).Should().Be(textPage.Items[0].AttributesJson);
        using var document = JsonDocument.Parse(feature.Utf8Attributes);
        document.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
        document.RootElement.TryGetProperty("population", out _).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_PhysicalColumns_ReturnsPointPageAndHonorsFilters()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            Limit = 1,
            PublicIdAttributeName = "objectid",
        });

        page.HasMoreResults.Should().BeTrue();
        page.Items.Should().ContainSingle();
        var feature = page.Items[0];
        feature.Id.Should().Be(1);
        feature.PublicIdJson.Should().BeNull();
        feature.X.Should().BeApproximately(-157.8583, 1e-6);
        feature.Y.Should().BeApproximately(21.3069, 1e-6);
        using (var document = JsonDocument.Parse(feature.AttributesJson!))
        {
            document.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
            document.RootElement.GetProperty("population").GetInt32().Should().Be(350000);
        }

        var filtered = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            Limit = 10,
            ObjectIds = ImmutableArray.Create(2L),
        });
        filtered.HasMoreResults.Should().BeFalse();
        filtered.Items.Should().ContainSingle();
        filtered.Items[0].Id.Should().Be(2);
        filtered.Items[0].X.Should().BeApproximately(-156.3319, 1e-6);
        filtered.Items[0].Y.Should().BeApproximately(20.7984, 1e-6);

        var masked = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            Limit = 1,
            ObjectIds = ImmutableArray.Create(1L),
            EnforcedMaskedFields = ImmutableArray.Create("population"),
            ExcludeGeometry = true,
        });
        masked.Items[0].X.Should().BeNull();
        masked.Items[0].Y.Should().BeNull();
        using var maskedDocument = JsonDocument.Parse(masked.Items[0].AttributesJson!);
        maskedDocument.RootElement.TryGetProperty("population", out _).Should().BeFalse();
        maskedDocument.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_RecordPropertiesHonorProjectionAndMasks()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;
        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            PreferRecordPointAttributes = true,
            OutFields = ["name", "population"],
            EnforcedMaskedFields = ["population"],
            Limit = 1
        });

        var feature = page.Items.Should().ContainSingle().Subject;
        using var attributes = JsonDocument.Parse(feature.AttributesJson!);
        attributes.RootElement.EnumerateObject().Select(property => property.Name).Should().Equal("name");
        attributes.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
        page.HasMoreResults.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_RecordPreservesCanonicalJsonAndTextOnlyTypes()
    {
        await _fixture.ExecuteAsync($$"""
            CREATE TYPE {{_schema}}.text_only;
            CREATE FUNCTION {{_schema}}.text_onlyin(cstring) RETURNS {{_schema}}.text_only AS 'textin' LANGUAGE internal IMMUTABLE STRICT;
            CREATE FUNCTION {{_schema}}.text_onlyout({{_schema}}.text_only) RETURNS cstring AS 'textout' LANGUAGE internal IMMUTABLE STRICT;
            CREATE TYPE {{_schema}}.text_only (INPUT={{_schema}}.text_onlyin, OUTPUT={{_schema}}.text_onlyout, INTERNALLENGTH=variable, STORAGE=extended);
            ALTER TABLE {{_schema}}.cities ADD padded char(5), ADD precise numeric, ADD nested json, ADD custom {{_schema}}.text_only;
            UPDATE {{_schema}}.cities SET padded='x', precise=12345678901234567890.0012300,
                nested='{"k":1,"k":2,"n":1e3}', custom='text-only' WHERE objectid=1;
            """);
        var raw = CreateReader(additionalFields:
        [
            new() { Name = "Padded label", SourceColumn = "padded", Type = MetadataV2FieldType.String },
            new() { Name = "precise", Type = MetadataV2FieldType.Decimal },
            new() { Name = "nested", Type = MetadataV2FieldType.Json },
            new() { Name = "custom", Type = MetadataV2FieldType.String }
        ]);
        var query = new FeatureQuery { Limit = 100 };
        var baseline = await raw.QueryGeoServicesRawPointPageAsync(1, query);
        var candidate = await raw.QueryGeoServicesRawPointPageAsync(1, query with { PreferRecordPointAttributes = true });
        candidate.Items.Should().Equal(baseline.Items);
        using var document = JsonDocument.Parse(candidate.Items[0].AttributesJson!);
        var properties = document.RootElement;
        properties.GetProperty("Padded label").GetString().Should().Be("x    ");
        properties.GetProperty("precise").GetString().Should().Be("12345678901234567890.0012300");
        properties.GetProperty("nested").GetProperty("k").GetInt32().Should().Be(2);
        properties.GetProperty("nested").GetProperty("n").GetInt32().Should().Be(1000);
        properties.GetProperty("custom").GetString().Should().Be("text-only");
        using var nullDocument = JsonDocument.Parse(candidate.Items[1].AttributesJson!);
        nullDocument.RootElement.GetProperty("custom").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_LongAndCaseVariantAliasesRetainPublishedKeys()
    {
        var longName = new string('é', 35);
        var raw = CreateReader(additionalFields:
        [
            new() { Name = longName, SourceColumn = "name", Type = MetadataV2FieldType.String },
            new() { Name = "NAME", SourceColumn = "population", Type = MetadataV2FieldType.Integer }
        ]);
        var query = new FeatureQuery { Limit = 1 };
        var baseline = await raw.QueryGeoServicesRawPointPageAsync(1, query);
        var candidate = await raw.QueryGeoServicesRawPointPageAsync(1, query with { PreferRecordPointAttributes = true });
        candidate.Items.Should().Equal(baseline.Items);
        using var document = JsonDocument.Parse(candidate.Items[0].AttributesJson!);
        document.RootElement.GetProperty(longName).GetString().Should().Be("Honolulu");
        document.RootElement.GetProperty("NAME").GetInt32().Should().Be(350000);
    }

    [IntegrationTheory]
    [InlineData("scoped")]
    [InlineData("borrowed")]
    [InlineData("ambient")]
    public async Task QueryGeoServicesRawPointPageAsync_PreparedRecordBboxSurvivesSourceTypeChange(string transactionMode)
    {
        var settings = NativeAutoPrepareSettings();
        settings.NoResetOnClose = true;
        var connections = new FixtureConnectionProvider(settings.ConnectionString);
        var raw = CreateReader(connectionProvider: connections, preferSerialPlan: true,
            providerOptions: new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "true" });
        var query = new FeatureQuery
        {
            PreferRecordPointAttributes = true,
            Limit = 100,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [],
                Srid = 4326,
                IsSimpleEnvelope = true,
                SpatialRelationship = SpatialRelationship.Intersects,
                EnvelopeMinX = -180,
                EnvelopeMinY = -90,
                EnvelopeMaxX = 180,
                EnvelopeMaxY = 90
            }
        };
        await using (var lease = await connections.OpenNpgsqlConnectionAsync())
        {
            await using var command = new NpgsqlCommand("SET max_parallel_workers_per_gather = 2", lease);
            await command.ExecuteNonQueryAsync();
        }
        for (var i = 0; i < 6; i++)
        {
            var page = await raw.QueryGeoServicesRawPointPageAsync(1, query);
            page.Items.Select(item => item.Id).Should().Equal(1, 2);
        }
        await AssertNativeAutoPreparedAsync(settings.ConnectionString, projectionMarker: "pg_catalog.to_jsonb(__honua_properties.*)");
        await _fixture.ExecuteAsync($"ALTER TABLE {_schema}.cities ALTER COLUMN population TYPE bigint USING population::bigint + 2147483648;");

        await ReadInTransactionAsync(transactionMode, connections, () => AssertRecordPageAfterTypeChangeAsync(raw, query, connections));
    }

    private static async Task AssertRecordPageAfterTypeChangeAsync(
        PostgresStorageMappedFeatureReader raw, FeatureQuery query, FixtureConnectionProvider connections)
    {
        var page = await raw.QueryGeoServicesRawPointPageAsync(1, query);
        page.Items.Select(item => item.Id).Should().Equal(1, 2);
        using var document = JsonDocument.Parse(page.Items[0].AttributesJson!);
        document.RootElement.GetProperty("population").GetInt64().Should().Be(2147833648L);
        await using var lease = await connections.OpenNpgsqlConnectionAsync();
        await using var check = new NpgsqlCommand("SHOW max_parallel_workers_per_gather", lease);
        (await check.ExecuteScalarAsync()).Should().Be("2");
    }

    private static async Task ReadInTransactionAsync(string transactionMode, FixtureConnectionProvider connections, Func<Task> read)
    {
        if (transactionMode == "ambient")
        {
            using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            await read();
            scope.Complete();
        }
        else if (transactionMode == "borrowed")
        {
            await PostgresMutationTransaction.ExecuteAsync(connections, async () =>
            {
                await read();
                return true;
            }, _ => true, CancellationToken.None);
        }
        else
        {
            await read();
        }
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_JsonbAttributes_PreservesNumericJson()
    {
        var raw = CreateReader(attributesColumn: "attributes", includeNamespacedField: true)
            .Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            PreferRecordPointAttributes = true,
            Limit = 10,
            ObjectIds = ImmutableArray.Create(1L),
        });

        page.HasMoreResults.Should().BeFalse();
        var feature = page.Items.Should().ContainSingle().Subject;
        feature.X.Should().BeApproximately(-157.8583, 1e-6);
        feature.Y.Should().BeApproximately(21.3069, 1e-6);
        using var document = JsonDocument.Parse(feature.AttributesJson!);
        document.RootElement.GetProperty("eo:cloud_cover").GetDouble().Should().Be(12.5);
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(32604)]
    public async Task QueryGeoServicesRawPointPageAsync_NonFiniteAndNonPointRows_ServesThemWithoutCoordinates(int? outputSrid)
    {
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.cities ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO {_schema}.cities (objectid, geom, name) VALUES
                (3, ST_SetSRID(ST_MakePoint('NaN'::float8, 21.3), 4326), 'nan x'),
                (4, ST_SetSRID(ST_MakePoint(-157.8, 'Infinity'::float8), 4326), 'infinite y'),
                (5, ST_SetSRID(ST_MakePoint(-157.8, 21.3, 'NaN'::float8), 4326), 'nan z'),
                (6, ST_SetSRID(ST_MakePoint(-157.8, 21.3, 0, '-Infinity'::float8), 4326), 'infinite m'),
                (7, ST_SetSRID(ST_GeomFromText('LINESTRING(-157.8 21.3,-156.3 20.8)'), 4326), 'line');
            """);
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 100, OutputSrid = outputSrid });

        page.Items.Select(item => item.Id).Should().Equal(1, 2, 3, 4, 5, 6, 7);
        page.Items.Take(2).Should().OnlyContain(item => item.X.HasValue && item.Y.HasValue);
        page.Items.Skip(2).Should().OnlyContain(item => item.X == null && item.Y == null);
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_Distinct_IsRefused()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var act = () => raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Distinct = true, Limit = 1 });

        await act.Should().ThrowAsync<NotSupportedException>();
    }
}
