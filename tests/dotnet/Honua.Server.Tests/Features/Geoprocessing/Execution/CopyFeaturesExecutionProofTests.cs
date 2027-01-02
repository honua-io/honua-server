// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

[Collection("Database")]
[Trait("Category", "CopyFeaturesExecutionProof")]
public sealed partial class CopyFeaturesExecutionProofTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private readonly IFieldMaskSource _masks = Substitute.For<IFieldMaskSource>();
    private int _sourceId;
    private MetadataV2Object _sourceResource = null!;

    public CopyFeaturesExecutionProofTests()
    {
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(ImmutableArray<string>.Empty);
        _fixture = new WebAppFixture().ConfigureServices(services => services.AddSingleton(_masks));
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var schema = _fixture.CurrentSchema!;
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE TABLE "{schema}".copyproof (
                id bigint PRIMARY KEY, label varchar(32) NOT NULL, score integer NOT NULL,
                note text, geom geometry(PointZ,4326));
            INSERT INTO "{schema}".copyproof VALUES
                (11, 'alpha', 7, 'retained', ST_GeomFromEWKT('SRID=4326;POINT Z (12 34 56)')),
                (13, 'beta', 14, NULL, ST_GeomFromEWKT('SRID=4326;POINT Z (-20 40 80)')),
                (15, 'gamma', 21, 'third', ST_GeomFromEWKT('SRID=4326;POINT Z (30 -10 90)'));
            """, connection);
        await command.ExecuteNonQueryAsync();
        var published = await _fixture.GetService<ILayerPublishingService>().PublishLayerAsync(
            new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString) { SearchPath = schema + ",public" }.ConnectionString,
            new LayerPublishRequest
            {
                Schema = schema,
                Table = "copyproof",
                LayerName = "Copy proof source",
                GeometryColumn = "geom",
                PrimaryKey = "id",
                Srid = 4326,
                Fields = ["id", "label", "score", "note"],
                ServiceName = "copyproof_" + Guid.NewGuid().ToString("N"),
                Enabled = true
            });
        _sourceId = published.StorageLayerId;
        _sourceResource = (await _fixture.GetService<IMetadataV2GraphProvider>().GetCurrentAsync())
            .Index.ResourcesByStorageLayerId[_sourceId];
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Theory]
    [InlineData(null, null, new long[] { 11, 13, 15 }, 4326)]
    [InlineData(null, null, new long[] { 11, 13, 15 }, 3857)]
    [InlineData("score >= 14", null, new long[] { 13, 15 }, 4326)]
    [InlineData("score >= 14", "11,15", new long[] { 15 }, 4326)]
    public async Task CopyFeatures_RealPublishedLayer_PreservesSelectedValuesZSchemaSridAndProvenance(
        string? where, string? objectIds, long[] expectedIds, int advertisedSrid)
    {
        if (advertisedSrid != 4326)
        {
            var store = _fixture.GetService<IMetadataV2GraphStore>();
            var before = await store.GetCurrentAsync();
            _sourceResource = _sourceResource with
            {
                Spatial = _sourceResource.Spatial! with
                {
                    SpatialReference = new MetadataV2SpatialReference { Srid = advertisedSrid },
                    StorageCrs = MetadataV2SpatialReference.Wgs84
                }
            };
            await store.SaveAsync(before.Graph with
            {
                Resources = before.Graph.Resources.Select(r => r.Metadata.Id == _sourceResource.Metadata.Id ? _sourceResource : r).ToArray()
            }, before.Etag);
        }
        var executor = _fixture.GetService<CopyFeaturesExecutor>();
        _fixture.GetService<IEnumerable<IProcessExecutor>>().Should().Contain(executor);
        var operationId = Guid.NewGuid().ToString("N");
        var name = "Independent copy " + operationId;
        var parameters = new Dictionary<string, string>
        {
            ["protocolProcessId"] = "data-management.copy-features",
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "data-management.copy-features"
        };
        foreach (var (key, value) in new[] { ("sourceLayerId", _sourceId.ToString(CultureInfo.InvariantCulture)), ("targetLayerName", name),
            ("where", where), ("objectIds", objectIds) })
        {
            if (value is not null)
            {
                parameters[ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0." + key] = value;
            }
        }
        var job = new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:data-management.copy-features",
                Parameters = parameters
            }
        };
        var artifacts = new List<string>();
        var context = Substitute.For<IJobExecutionContext>();
        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(c => artifacts.Add(c.ArgAt<string>(0)));
        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        result.CompletedWithCommittedEffects.Should().BeTrue();
        artifacts.Should().ContainSingle();
        using var receipt = JsonDocument.Parse(Convert.FromBase64String(artifacts[0][(artifacts[0].IndexOf(',') + 1)..]));
        var root = receipt.RootElement;
        var targetId = root.GetProperty("layerId").GetInt32();
        targetId.Should().NotBe(_sourceId);
        root.GetProperty("sourceLayerId").GetInt32().Should().Be(_sourceId);
        root.GetProperty("featureCount").GetInt64().Should().Be(expectedIds.Length);
        root.GetProperty("srid").GetInt32().Should().Be(advertisedSrid);
        root.GetProperty("operationId").GetString().Should().Be(operationId);
        var snapshot = await _fixture.GetService<IMetadataV2GraphProvider>().GetCurrentAsync();
        var target = snapshot.Index.ResourcesByStorageLayerId[targetId];
        target.SchemaFields.Should().BeEquivalentTo(_sourceResource.SchemaFields);
        target.SchemaFields.Single(f => f.Name == "score").Type.Should().Be(MetadataV2FieldType.Integer);
        target.SchemaFields.Single(f => f.Name == "label").Length.Should().Be(32);
        target.SchemaFields.Single(f => f.Name == "note").Nullable.Should().BeTrue();
        target.Spatial!.SpatialReference!.ResolveSrid().Should().Be(advertisedSrid);
        target.Spatial.StorageCrs!.ResolveSrid().Should().Be(advertisedSrid);
        target.Metadata.Name.Should().Be(name);
        target.Metadata.Annotations["gp.operationId"].Should().Be(operationId);
        target.Metadata.Annotations["gp.sourceLayerId"].Should().Be(_sourceId.ToString(CultureInfo.InvariantCulture));
        target.Metadata.Annotations["gp.processId"].Should().Be("data-management.copy-features");
        snapshot.Index.ResourcesByStorageLayerId[_sourceId].Should().BeEquivalentTo(_sourceResource);
        await AssertRows(targetId, expectedIds, advertisedSrid);
        // The oracle is the literal fixture, never the copy's own output or a snapshot. The source
        // is served in its advertised SRID, which is the SRID the copy writes.
        await AssertRows(_sourceId, [11, 13, 15], advertisedSrid);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CopyFeatures_RepeatedOperationId_ReusesExistingCopiedLayer()
    {
        var executor = _fixture.GetService<CopyFeaturesExecutor>();
        var operationId = Guid.NewGuid().ToString("N");
        var job = CreateCopyJob(operationId, "Replay copy " + operationId);
        var artifacts = new List<string>();
        var context = Substitute.For<IJobExecutionContext>();
        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(c => artifacts.Add(c.ArgAt<string>(0)));

        var first = await executor.ExecuteAsync(job, context, CancellationToken.None);
        var second = await executor.ExecuteAsync(job, context, CancellationToken.None);

        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        second.Status.Should().Be(ExecutionJobStatus.Succeeded, second.ErrorMessage);
        first.CompletedWithCommittedEffects.Should().BeTrue();
        second.CompletedWithCommittedEffects.Should().BeTrue();
        artifacts.Should().HaveCount(2);
        using var firstDoc = JsonDocument.Parse(Convert.FromBase64String(artifacts[0][(artifacts[0].IndexOf(',') + 1)..]));
        using var secondDoc = JsonDocument.Parse(Convert.FromBase64String(artifacts[1][(artifacts[1].IndexOf(',') + 1)..]));
        secondDoc.RootElement.GetProperty("layerId").GetInt32().Should().Be(firstDoc.RootElement.GetProperty("layerId").GetInt32());
        secondDoc.RootElement.GetProperty("featureCount").GetInt64().Should().Be(3);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CopyAsync_WhenMetadataSaveAndCleanupBothFail_PropagatesOriginalException()
    {
        var originalError = new InvalidOperationException("original metadata save conflict");
        var cleanupError = new InvalidOperationException("cleanup metadata failure");
        var failingMetadata = new FailingSaveMetadataStore(
            _fixture.GetService<IMetadataV2GraphStore>(), originalError, cleanupError);
        var logger = Substitute.For<ILogger<PostgresFeatureLayerCopyService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var copyService = new PostgresFeatureLayerCopyService(new FeatureLayerCopyServices
        {
            Router = _fixture.GetService<FeatureProviderQueryRouter>(),
            Connections = _fixture.GetService<IAdoNetDatabaseConnectionProvider>(),
            Metadata = failingMetadata,
            Publisher = _fixture.GetService<ILayerPublishingService>(),
            Logger = logger
        });

        var act = () => copyService.CopyAsync(
            _sourceId, "Failed copy " + Guid.NewGuid().ToString("N"),
            new FeatureQuery(), Guid.NewGuid().ToString("N"), 10_000_000, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(originalError);
        failingMetadata.SaveCalls.Should().BeGreaterThanOrEqualTo(2);
        logger.ReceivedCalls().Should().Contain(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            && ReferenceEquals(call.GetArguments()[3], cleanupError));
    }

    private sealed class FailingSaveMetadataStore(
        IMetadataV2GraphStore inner, Exception originalError, Exception cleanupError) : IMetadataV2GraphStore
    {
        public int SaveCalls { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => inner.GetCurrentAsync(cancellationToken);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => inner.GetByRevisionAsync(revision, cancellationToken);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph, string? expectedEtag, CancellationToken cancellationToken = default)
            => Task.FromException<MetadataV2GraphSnapshot>(++SaveCalls == 1 ? originalError : cleanupError);

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default)
            => inner.ActivateRevisionAsync(revision, expectedCurrentEtag, cancellationToken);
    }

    private ExecutionJobRecord CreateCopyJob(string operationId, string targetLayerName)
        => new()
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:data-management.copy-features",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolProcessId"] = CopyFeaturesExecutor.HandledProcessId,
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = CopyFeaturesExecutor.HandledProcessId,
                    [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.sourceLayerId"] = _sourceId.ToString(CultureInfo.InvariantCulture),
                    [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.targetLayerName"] = targetLayerName
                }
            }
        };

    private async Task AssertRows(int layerId, long[] expectedIds, int servedSrid = 4326)
    {
        var snapshot = await _fixture.GetService<IMetadataV2GraphProvider>().GetCurrentAsync();
        var resource = snapshot.Index.ResourcesByStorageLayerId[layerId];
        resource.ReadSrid().Should().Be(servedSrid, "the coordinates below are checked in the SRID the layer advertises");
        var publication = snapshot.Graph.Publications.First(p => p.ResourceId == resource.Metadata.Id && snapshot.IsRoutable(p));
        var reader = await _fixture.GetService<FeatureProviderQueryRouter>().ResolveReaderAsync(snapshot,
            snapshot.Index.ServicesById[publication.ServiceId], resource, publication, layerId, FeatureProviderReadOperation.Query);
        reader.GetType().Assembly.GetName().Name.Should().Be("Honua.Postgres");
        var rows = (await reader.QueryAsync(layerId, new FeatureQuery { IncludeZ = true, IncludeM = true })).Items;
        rows.Select(f => f.Id).Should().BeEquivalentTo(expectedIds);
        foreach (var row in rows)
        {
            var expected = row.Id switch
            {
                11 => ("alpha", 7, "retained", 12d, 34d, 56d),
                13 => ("beta", 14, (string?)null, -20d, 40d, 80d),
                15 => ("gamma", 21, "third", 30d, -10d, 90d),
                _ => throw new InvalidOperationException("Unexpected row")
            };
            row.Attributes.Keys.Should().BeEquivalentTo("id", "objectid", "label", "score", "note");
            Convert.ToInt64(row.Attributes["id"], CultureInfo.InvariantCulture).Should().Be(row.Id);
            // The canonical reader adds its public objectid alias to the typed id.
            Convert.ToInt64(row.Attributes["objectid"], CultureInfo.InvariantCulture).Should().Be(row.Id);
            row.Attributes["label"].Should().Be(expected.Item1);
            Convert.ToInt32(row.Attributes["score"], CultureInfo.InvariantCulture).Should().Be(expected.Item2);
            row.Attributes["note"].Should().Be(expected.Item3);
            var geometry = new WKBReader().Read(row.Geometry!);
            geometry.GeometryType.Should().Be("Point");
            if (servedSrid == 3857)
            {
                const double radius = 6378137;
                geometry.Coordinate.X.Should().BeApproximately(radius * expected.Item4 * Math.PI / 180, 0.001);
                geometry.Coordinate.Y.Should().BeApproximately(radius * Math.Log(Math.Tan(Math.PI / 4 + expected.Item5 * Math.PI / 360)), 0.001);
            }
            else
            {
                geometry.Coordinate.X.Should().Be(expected.Item4);
                geometry.Coordinate.Y.Should().Be(expected.Item5);
            }
            geometry.Coordinate.Z.Should().Be(expected.Item6);
        }
    }
}
