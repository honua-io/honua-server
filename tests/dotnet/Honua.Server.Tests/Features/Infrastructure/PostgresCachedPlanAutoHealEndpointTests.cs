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
    private const string ResourceId = "res-plan-heal";
    private const string BindingId = "bind-plan-heal";
    private const string ServiceId = "svc-plan-heal";
    private const string PublicationId = "pub-plan-heal";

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
        await WarmupCachedQueryAsync(queryUri);

        var healedEvents = 0L;
        using var listener = StartHealCounterListener(() => Interlocked.Increment(ref healedEvents));

        await AlterBackingTableColumnTypeAsync(schema);

        using var postAlterResponse = await _fixture.Client.GetAsync(queryUri);
        var postAlterBody = await postAlterResponse.Content.ReadAsStringAsync();

        postAlterResponse.StatusCode.Should().Be(HttpStatusCode.OK, postAlterBody);
        postAlterBody.Should().NotContain("\"error\"");
        postAlterBody.Should().Contain("Parcel A");
        Volatile.Read(ref healedEvents).Should().BeGreaterThanOrEqualTo(1);

        using var followUpResponse = await _fixture.Client.GetAsync(queryUri);
        followUpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task WarmupCachedQueryAsync(string queryUri)
    {
        for (var i = 0; i < 4; i++)
        {
            using var response = await _fixture.Client.GetAsync(queryUri);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("\"error\"");
            body.Should().Contain("Parcel A");
        }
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
        var updatedGraph = current with
        {
            Revision = current.Revision + 1,
            Resources = [.. current.Resources, CreateResource()],
            StorageBindings = [.. current.StorageBindings, CreateBinding(schema)],
            Services = [.. current.Services, CreateService()],
            Publications = [.. current.Publications, CreatePublication()]
        };

        provider.SetGraph(updatedGraph, etag: null, schema: null);
        provider.SetGraph(updatedGraph, etag: null, schema: schema);
    }

    private static MetadataV2Object CreateResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = ResourceId, Name = TableName },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = [BindingId],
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

    private static MetadataV2StorageBinding CreateBinding(string schema) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = BindingId, Name = BindingId },
        ResourceId = ResourceId,
        StorageType = MetadataV2StorageType.RelationalTable,
        Locator = $"{schema}.{TableName}",
        StorageLayerId = 9001,
        Options = new Dictionary<string, JsonElement>
        {
            [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(true)
        }
    };

    private static MetadataV2Service CreateService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = ServiceId, Name = ServiceName },
        PublicName = ServiceName,
        ServiceType = MetadataV2ServiceType.Custom,
        Protocols = [ServiceProtocols.FeatureServer],
        PublicationIds = [PublicationId]
    };

    private static MetadataV2Layer CreatePublication() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = PublicationId, Name = TableName },
        ServiceId = ServiceId,
        ResourceId = ResourceId,
        StorageBindingId = BindingId,
        PublicationType = MetadataV2LayerType.OgcCollection,
        LayerIndex = 0,
        IsPrimary = true,
        Capabilities = ["Query"]
    };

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
            if (measurement > 0 && HasHealedOutcome(tags))
            {
                onHealed();
            }
        });
        listener.Start();
        return listener;
    }

    private static bool HasHealedOutcome(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == "outcome" && string.Equals(tag.Value?.ToString(), "healed", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
