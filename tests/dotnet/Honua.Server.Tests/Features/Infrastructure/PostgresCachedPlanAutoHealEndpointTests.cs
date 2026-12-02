// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure;

[Collection("Database.CoreEndpoints")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class PostgresCachedPlanAutoHealEndpointTests : IAsyncLifetime
{
    private const string ServiceName = "plan_heal_svc";
    private const string TableName = "plan_heal_parcels";

    private WebAppFixture _fixture = null!;

    public async Task InitializeAsync()
    {
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["HONUA_TEST_SCHEMA_HEADERS"] = "false",
                ["Limits:Connections:MaxPoolSize"] = "1",
                ["QueryCache:MinExecutionsForCaching"] = "2"
            });

        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task QueryFeatureServer_AfterAlterTableOnBackingTable_AutoHealsAndReturnsHttp200()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await CreateAndSeedBackingTableAsync(schema);
        await RegisterSourceBackedLayerAsync(schema);

        var queryUri = $"/rest/services/{ServiceName}/FeatureServer/0/query?where=1%3D1&outFields=objectid,score,name&f=json";

        // Execute repeatedly so the single pooled physical connection prepares and caches the query plan.
        for (var i = 0; i < 4; i++)
        {
            using var warmupResponse = await _fixture.Client.GetAsync(queryUri);
            warmupResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var warmupBody = await warmupResponse.Content.ReadAsStringAsync();
            warmupBody.Should().NotContain("\"error\"");
            warmupBody.Should().Contain("Parcel A");
        }

        var healedEvents = 0L;
        using var listener = StartHealCounterListener(() => Interlocked.Increment(ref healedEvents));

        // Alter backing table column type while live prepared statements exist on the pooled connection.
        await AlterBackingTableColumnTypeAsync(schema);

        // Next HTTP read hits PostgreSQL 0A000 cached-plan invalidation and must recover cleanly with HTTP 200.
        using var postAlterResponse = await _fixture.Client.GetAsync(queryUri);
        var postAlterBody = await postAlterResponse.Content.ReadAsStringAsync();

        postAlterResponse.StatusCode.Should().Be(HttpStatusCode.OK, postAlterBody);
        postAlterBody.Should().NotContain("\"error\"");
        postAlterBody.Should().Contain("Parcel A");
        Volatile.Read(ref healedEvents).Should().BeGreaterThanOrEqualTo(1);

        // Follow-up read continues succeeding cleanly with HTTP 200.
        using var followUpResponse = await _fixture.Client.GetAsync(queryUri);
        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task CreateAndSeedBackingTableAsync(string schema)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = new NpgsqlCommand(
            $"""
            CREATE TABLE {schema}.{TableName} (
                objectid integer PRIMARY KEY,
                score integer NOT NULL,
                name text NOT NULL,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO {schema}.{TableName} (objectid, score, name, geom)
            VALUES (1, 100, 'Parcel A', ST_SetSRID(ST_MakePoint(-122.4, 37.8), 4326));
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task AlterBackingTableColumnTypeAsync(string schema)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = new NpgsqlCommand(
            $"ALTER TABLE {schema}.{TableName} ALTER COLUMN score TYPE bigint;",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task RegisterSourceBackedLayerAsync(string schema)
    {
        var provider = (TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>();
        var current = (await provider.GetCurrentAsync()).Graph;

        const string resourceId = "res-plan-heal";
        const string bindingId = "bind-plan-heal";
        const string serviceId = "svc-plan-heal";
        const string publicationId = "pub-plan-heal";

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = TableName },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = [bindingId],
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false, Length = 64 },
                new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, Nullable = false }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom"
            }
        };

        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
            ResourceId = resourceId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"{schema}.{TableName}",
            StorageLayerId = 9001,
            Options = new Dictionary<string, JsonElement>
            {
                [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(true)
            }
        };

        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = serviceId, Name = ServiceName },
            ServiceName = ServiceName,
            Protocols = [ServiceProtocols.FeatureServer],
            Enabled = true
        };

        var publication = new MetadataV2Publication
        {
            Metadata = new MetadataV2ObjectMetadata { Id = publicationId, Name = publicationId },
            ServiceId = serviceId,
            ResourceId = resourceId,
            StorageBindingId = bindingId,
            LayerIndex = 0,
            LayerName = TableName,
            Enabled = true
        };

        var updatedGraph = current with
        {
            Revision = current.Revision + 1,
            Resources = [.. current.Resources, resource],
            StorageBindings = [.. current.StorageBindings, binding],
            Services = [.. current.Services, service],
            Publications = [.. current.Publications, publication]
        };

        provider.SetGraph(updatedGraph, etag: null, schema: null);
        provider.SetGraph(updatedGraph, etag: null, schema: schema);
    }

    private static MeterListener StartHealCounterListener(Action onHealed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PostgresCachedPlanHealer.MeterName &&
                instrument.Name == PostgresCachedPlanHealer.HealCounterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && string.Equals(tag.Value?.ToString(), "healed", StringComparison.Ordinal))
                {
                    if (measurement > 0)
                    {
                        onHealed();
                    }

                    break;
                }
            }
        });
        listener.Start();
        return listener;
    }
}
