// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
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
        });
        using var maskedDocument = JsonDocument.Parse(masked.Items[0].AttributesJson!);
        maskedDocument.RootElement.TryGetProperty("population", out _).Should().BeFalse();
        maskedDocument.RootElement.GetProperty("name").GetString().Should().Be("Honolulu");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_NativePropertiesHonorProjectionAndMasks()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;
        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            PreferNativePointAttributes = true,
            OutFields = ["name", "population"],
            EnforcedMaskedFields = ["population"],
            Limit = 1
        });

        var feature = page.Items.Should().ContainSingle().Subject;
        var attributes = feature.NativeAttributes!;
        attributes.Keys.Should().Equal("name");
        attributes["name"].Should().Be("Honolulu");
        feature.AttributesJson.Should().BeNull();
        page.HasMoreResults.Should().BeTrue();
    }

    [Theory]
    [InlineData("scoped")]
    [InlineData("borrowed")]
    [InlineData("ambient")]
    public async Task QueryGeoServicesRawPointPageAsync_PreparedNativeBboxSurvivesSourceTypeChange(string transactionMode)
    {
        var settings = NativeAutoPrepareSettings();
        settings.NoResetOnClose = true;
        var connections = new FixtureConnectionProvider(settings.ConnectionString);
        var raw = CreateReader(connectionProvider: connections, preferSerialPlan: true, sourceBacked: true);
        var query = new FeatureQuery
        {
            PreferNativePointAttributes = true,
            Limit = 100,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [], Srid = 4326, IsSimpleEnvelope = true, SpatialRelationship = SpatialRelationship.Intersects,
                EnvelopeMinX = -180, EnvelopeMinY = -90, EnvelopeMaxX = 180, EnvelopeMaxY = 90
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
            page.Items[0].NativeAttributes.Should().NotBeNull();
        }
        await AssertNativeAutoPreparedAsync(settings.ConnectionString);
        await _fixture.ExecuteAsync($"ALTER TABLE {_schema}.cities ALTER COLUMN population TYPE bigint USING population::bigint + 2147483648;");

        async Task ReadStablePageAsync()
        {
            var page = await raw.QueryGeoServicesRawPointPageAsync(1, query);
            page.Items.Select(item => item.Id).Should().Equal(1, 2);
            page.Items[0].NativeAttributes.Should().BeNull();
            using var document = JsonDocument.Parse(page.Items[0].AttributesJson!);
            document.RootElement.GetProperty("population").GetInt64().Should().Be(2147833648L);
            await using var lease = await connections.OpenNpgsqlConnectionAsync();
            await using var check = new NpgsqlCommand("SHOW max_parallel_workers_per_gather", lease);
            (await check.ExecuteScalarAsync()).Should().Be("2");
        }

        if (transactionMode == "ambient")
        {
            using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            await ReadStablePageAsync();
            scope.Complete();
        }
        else if (transactionMode == "borrowed")
        {
            await PostgresMutationTransaction.ExecuteAsync(connections, async () =>
            {
                await ReadStablePageAsync();
                return true;
            }, _ => true, CancellationToken.None);
        }
        else
        {
            await ReadStablePageAsync();
        }
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_JsonbAttributes_PreservesNumericJson()
    {
        var raw = CreateReader(attributesColumn: "attributes", includeNamespacedField: true)
            .Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var page = await raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery
        {
            PreferNativePointAttributes = true,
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

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_Distinct_IsRefused()
    {
        var raw = CreateReader().Should().BeAssignableTo<IPagedRawGeoServicesFeatureStore>().Subject;

        var act = () => raw.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Distinct = true, Limit = 1 });

        await act.Should().ThrowAsync<NotSupportedException>();
    }
}
