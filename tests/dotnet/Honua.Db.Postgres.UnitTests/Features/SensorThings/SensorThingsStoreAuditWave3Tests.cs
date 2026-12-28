// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.SensorThings;
using NSubstitute;

namespace Honua.Db.Postgres.Tests;

[Trait("Tier", "Fast")]
public sealed class SensorThingsStoreAuditWave3Tests
{
    [Theory]
    [InlineData(0, 2000, 1L)]
    [InlineData(0, 1, 1L)]
    [InlineData(-1, 50, 1L)]
    [InlineData(10, 5, 16L)]
    [InlineData(2000, 100, 2101L)]
    public void ResolveOuterRowLimit_WithConfiguredBudget_ReturnsBoundedLimit(
        int maxTotalEntities,
        int distinctParentCount,
        long expected)
    {
        PostgresObservationStore.ResolveOuterRowLimit(maxTotalEntities, distinctParentCount)
            .Should().Be(expected);
    }

    [Fact]
    public void ResolveOuterRowLimit_WhenUnboundedNull_ReturnsNull()
    {
        PostgresObservationStore.ResolveOuterRowLimit(null, 2000)
            .Should().BeNull();
    }

    [Fact]
    public void ValidateDeepInsertBudget_TwoLevelThingDatastreamsObservationsExplosion_ThrowsValidationException()
    {
        var thing = BuildThingWithDatastreamsAndObservations(datastreamCount: 5, observationsPerDatastream: 600);

        var act = () => PostgresObservationStore.ValidateDeepInsertBudget("Things", [thing]);

        act.Should().Throw<SensorThingsValidationException>()
            .WithMessage("*maximum*entities*");
    }

    [Fact]
    public void ValidateDeepInsertBudget_BulkObservationsWithNestedDatastreams_ThrowsValidationException()
    {
        var bodies = new JsonElement[5];
        for (var i = 0; i < bodies.Length; i++)
        {
            var nestedObservations = new JsonArray();
            for (var j = 0; j < 600; j++)
            {
                nestedObservations.Add(new JsonObject { ["result"] = j });
            }

            var observation = new JsonObject
            {
                ["result"] = i,
                ["Datastream"] = new JsonObject
                {
                    ["name"] = $"ds-{i}",
                    ["description"] = "nested",
                    ["unitOfMeasurement"] = new JsonObject { ["name"] = "m", ["symbol"] = "m", ["definition"] = "urn:m" },
                    ["Thing"] = new JsonObject { ["@iot.id"] = 1 },
                    ["Sensor"] = new JsonObject { ["@iot.id"] = 1 },
                    ["ObservedProperty"] = new JsonObject { ["@iot.id"] = 1 },
                    ["Observations"] = nestedObservations
                },
                ["FeatureOfInterest"] = new JsonObject { ["@iot.id"] = 1 }
            };

            bodies[i] = JsonSerializer.SerializeToElement(observation);
        }

        var act = () => PostgresObservationStore.ValidateDeepInsertBudget("Observations", bodies);

        act.Should().Throw<SensorThingsValidationException>()
            .WithMessage("*maximum*entities*");
    }

    [Fact]
    public void ValidateDeepInsertBudget_CollectionReferenceFanout_CountsTowardsBudgetAndRejects()
    {
        var datastreams = new JsonArray();
        for (var i = 0; i < 5; i++)
        {
            var observationRefs = new JsonArray();
            for (var j = 0; j < 600; j++)
            {
                observationRefs.Add(new JsonObject { ["@iot.id"] = j + 1 });
            }

            datastreams.Add(new JsonObject
            {
                ["name"] = $"ds-{i}",
                ["description"] = "reparent-fanout",
                ["unitOfMeasurement"] = new JsonObject { ["name"] = "m", ["symbol"] = "m", ["definition"] = "urn:m" },
                ["Sensor"] = new JsonObject { ["@iot.id"] = 1 },
                ["ObservedProperty"] = new JsonObject { ["@iot.id"] = 1 },
                ["Observations"] = observationRefs
            });
        }

        var thing = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["name"] = "thing-1",
            ["description"] = "fanout",
            ["Datastreams"] = datastreams
        });

        var act = () => PostgresObservationStore.ValidateDeepInsertBudget("Things", [thing]);

        act.Should().Throw<SensorThingsValidationException>()
            .WithMessage("*maximum*entities*");
    }

    [Fact]
    public void ValidateDeepInsertBudget_Legitimate1000ObservationBulkBatchWithFkReferences_Succeeds()
    {
        var bodies = new JsonElement[1000];
        for (var i = 0; i < bodies.Length; i++)
        {
            bodies[i] = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["result"] = i,
                ["Datastream"] = new JsonObject { ["@iot.id"] = 1 },
                ["FeatureOfInterest"] = new JsonObject { ["@iot.id"] = 1 }
            });
        }

        var consumed = PostgresObservationStore.ValidateDeepInsertBudget("Observations", bodies);

        consumed.Should().Be(1000);
    }

    [Fact]
    public async Task CreateEntityBatchAsync_DeepInsertExceedingBudget_ThrowsBeforeOpeningConnection()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var schemaGuard = Substitute.For<IDatabaseSchemaGuard>();
        var manifest = new PostgresCoreSchemaMigrationManifest(
            "Honua.Server",
            "Honua.Server.Migrations.031_CreateMetadataV2Snapshot.sql",
            "Honua.Server.Migrations.034_CreateMetadataV2ReleasePackages.sql",
            "Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql",
            "Honua.Server.Migrations.059_CreateSensorThings.sql",
            "Honua.Server.Migrations.063_CreateRasterOverviews.sql",
            "Honua.Server.Migrations.064_CreateRasterFootprints.sql",
            "Honua.Server.Migrations.109_AdoptConfiguredGuardedSchema.sql",
            "Honua.Server.Migrations.110_PreserveGovernedLineage.sql",
            sensorThingsSensingMigration: "Honua.Server.Migrations.059_CreateSensorThings.sql");
        var store = new PostgresObservationStore(
            connectionProvider,
            schemaGuard,
            manifest);

        var thing = BuildThingWithDatastreamsAndObservations(datastreamCount: 5, observationsPerDatastream: 600);

        var act = () => store.CreateEntityBatchAsync("Things", [thing], CancellationToken.None);

        await act.Should().ThrowAsync<SensorThingsValidationException>()
            .WithMessage("*maximum*entities*");
        await connectionProvider.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    [Fact]
    public void BuildExpandedPages_OuterLimitTruncatesLastParentMidPage_MarksLastParentUnread()
    {
        long[] parents = [10, 20, 30];
        var query = new SensorThingsExpandedEntityQuery
        {
            ParentSet = "Things",
            Navigation = "Datastreams",
            ParentIds = parents,
            WhereSql = null,
            Parameters = [],
            OrderBySql = "d.id ASC",
            Skip = 0,
            Top = 10,
            Count = false,
            MaxTotalEntities = 6
        };
        var grouped = new Dictionary<long, List<JsonElement>>
        {
            [10] = CreateJsonElements(6),
            [20] = CreateJsonElements(4),
            [30] = []
        };

        var pages = PostgresObservationStore.BuildExpandedPages(
            new PostgresObservationStore.ExpandedPageRequest(query, parents),
            grouped,
            new Dictionary<long, long>());

        pages[10].IsRead.Should().BeTrue();
        pages[20].IsRead.Should().BeFalse("outer LIMIT cut parent 20 mid-page before reaching Top");
        pages[30].IsRead.Should().BeFalse();
    }

    [Fact]
    public void BuildExpandedPages_OuterLimitAtFullLastPageOrCountedExhaustion_MarksLastParentRead()
    {
        long[] parents = [10, 20];
        var query = new SensorThingsExpandedEntityQuery
        {
            ParentSet = "Things",
            Navigation = "Datastreams",
            ParentIds = parents,
            WhereSql = null,
            Parameters = [],
            OrderBySql = "d.id ASC",
            Skip = 2,
            Top = 10,
            Count = true,
            MaxTotalEntities = 7
        };
        var grouped = new Dictionary<long, List<JsonElement>>
        {
            [10] = CreateJsonElements(6),
            [20] = CreateJsonElements(4)
        };
        var counts = new Dictionary<long, long> { [10] = 6, [20] = 6 };

        var pages = PostgresObservationStore.BuildExpandedPages(
            new PostgresObservationStore.ExpandedPageRequest(query, parents),
            grouped,
            counts);

        pages[10].IsRead.Should().BeTrue();
        pages[20].IsRead.Should().BeTrue("skip (2) + returned (4) == total count (6), so parent 20 is exhausted");
    }

    private static List<JsonElement> CreateJsonElements(int count)
    {
        var list = new List<JsonElement>(count);
        for (var i = 0; i < count; i++)
        {
            list.Add(JsonSerializer.SerializeToElement(new { id = i + 1 }));
        }

        return list;
    }

    private static JsonElement BuildThingWithDatastreamsAndObservations(int datastreamCount, int observationsPerDatastream)
    {
        var datastreams = new JsonArray();
        for (var i = 0; i < datastreamCount; i++)
        {
            var observations = new JsonArray();
            for (var j = 0; j < observationsPerDatastream; j++)
            {
                observations.Add(new JsonObject
                {
                    ["result"] = j,
                    ["FeatureOfInterest"] = new JsonObject { ["@iot.id"] = 1 }
                });
            }

            datastreams.Add(new JsonObject
            {
                ["name"] = $"ds-{i}",
                ["description"] = "nested",
                ["unitOfMeasurement"] = new JsonObject { ["name"] = "m", ["symbol"] = "m", ["definition"] = "urn:m" },
                ["Sensor"] = new JsonObject { ["@iot.id"] = 1 },
                ["ObservedProperty"] = new JsonObject { ["@iot.id"] = 1 },
                ["Observations"] = observations
            });
        }

        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["name"] = "thing-1",
            ["description"] = "deep-insert-test",
            ["Datastreams"] = datastreams
        });
    }
}
