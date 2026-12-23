// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class HonuaLayerSinkExecutorTests
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    [UnitTest]
    public async Task HonuaLayerSink_CapabilityAbsent_FailsClosedWithClearMessage()
    {
        // Lean deployment: no catalog database ⇒ IHonuaLayerSink is not registered.
        var executor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink: null);

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("unavailable in this deployment");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_CancellationAfterCommit_PreservesReceiptAndReportsCommittedCompletion(
        bool cancelToken, bool stopLaterWork)
    {
        using var securityScope = BeginAdminSubmitterScope();
        var cancellationTokens = new ExecutionJobCancellationTokens();
        var record = CreateRecord(
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"), ("targetSrid", "4326"), ("batchId", "committed-batch")) with
        {
            Status = ExecutionJobStatus.Provisioning,
            ClaimedBy = "worker-test",
            AttemptCount = 1,
            Audit = new OperationAuditInfo
            {
                SubmitterSecurityContext = new JobSecurityContext("admin", null,
                    [new JobSecurityClaim(ClaimTypes.Role, "admin")])
            }
        };
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(record.OperationId, Arg.Any<CancellationToken>()).Returns(_ => record);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { record = call.Arg<ExecutionJobRecord>(); return true; });
        var sink = Substitute.For<IHonuaLayerSink>();
        sink.LoadAsync(Arg.Any<HonuaLayerSinkRequest>(), Arg.Any<IReadOnlyList<HonuaLayerSinkRow>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // The destination and its receipt have committed; another host stamps cancellation.
                record = record with { CancellationRequestedAt = DateTimeOffset.UtcNow };
                if (cancelToken) cancellationTokens.Cancel(record.OperationId).Should().BeTrue();
                var request = call.Arg<HonuaLayerSinkRequest>();
                return new HonuaLayerSinkOutcome(1, request.Schema, request.Table, request.BatchId);
            });
        var sinkExecutor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance,
            sink, EmptyCatalogScopeFactory());
        var executor = Substitute.For<IJobExecutor>();
        executor.Kind.Returns(ExecutionJobKind.Geoprocessing);
        executor.ExecuteAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<IJobExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await sinkExecutor.ExecuteAsync(call.Arg<ExecutionJobRecord>(),
                    call.Arg<IJobExecutionContext>(), call.Arg<CancellationToken>());
                if (stopLaterWork) call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return result;
            });
        using var service = new JobExecutionService(Substitute.For<IJobQueue>(), store, [executor],
            cancellationTokens, [], null, NullLogger<JobExecutionService>.Instance);
        var method = typeof(JobExecutionService).GetMethod("ProcessJobAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        await ((Task)method.Invoke(service, [record.OperationId, "worker-test", CancellationToken.None])!);

        record.ArtifactReferences.Should().ContainSingle();
        var receipt = DecodeDescriptor(record.ArtifactReferences[0]);
        receipt.GetProperty("batchId").GetString().Should().Be("committed-batch");
        receipt.GetProperty("featuresWritten").GetInt64().Should().Be(1);
        receipt.GetProperty("committed").GetBoolean().Should().BeTrue();
        record.Status.Should().Be(stopLaterWork ? ExecutionJobStatus.Cancelled : ExecutionJobStatus.Succeeded);
        record.CurrentPhase.Should().Contain("committed");
        record.Warnings.Should().Contain(w => w.Contains("committed", StringComparison.Ordinal));
        var package = GeoprocessingResultPackageFactory.Create(record, new BuiltInProcessCatalog());
        package.Artifacts.Should().ContainSingle().Which.Uri.Should().Be(record.ArtifactReferences[0]);
        package.Summary.Description.Should().Contain("committed");
    }

    [UnitTest]
    public async Task HonuaLayerSink_LoadsRowsThroughCapability_AppendMode()
    {
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, uri, _) = await RunAsync(
            executor,
            ("input", BuildInputUri(
                Feature(Point(1, 2), ("name", "a")),
                Feature(Point(3, 4), ("name", "b")))),
            ("layer", "parcels"),
            ("schema", "etl"),
            ("targetSrid", "3857"),
            ("batchId", "batch-9"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        sink.Request.Should().NotBeNull();
        sink.Request!.Schema.Should().Be("etl");
        sink.Request.Table.Should().Be("parcels");
        sink.Request.TargetSrid.Should().Be(3857);
        sink.Request.LoadMode.Should().Be(HonuaLayerLoadMode.Append);
        sink.Request.BatchId.Should().Be("batch-9");
        sink.Rows.Should().HaveCount(2);
        // Every row's attributes JSON carries the reserved batch-id key for rollback.
        sink.Rows!.Should().OnlyContain(r => r.AttributesJson.Contains("__pipeline_batch_id"));
        sink.Rows!.Should().OnlyContain(r => r.SourceSrid == 4326, "inline GeoJSON is WGS 84 and is transformed by the sink");

        var descriptor = DecodeDescriptor(uri!);
        descriptor.GetProperty("loadMode").GetString().Should().Be("Append");
        descriptor.GetProperty("featuresWritten").GetInt64().Should().Be(2);
    }

    [UnitTest]
    public async Task HonuaLayerSink_NullGeometryRows_AreRejectedNotLoaded()
    {
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, uri, _) = await RunAsync(
            executor,
            ("input", BuildInputUri(
                Feature(Point(1, 2)),
                new Feature(null!, new AttributesTable()))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        sink.Rows.Should().HaveCount(1);
        DecodeDescriptor(uri!).GetProperty("featuresRejected").GetInt64().Should().Be(1);
    }

    [UnitTest]
    public async Task HonuaLayerSink_UpsertWithoutKeyFields_FailsValidation()
    {
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink);

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"),
            ("loadMode", "upsert"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("keyFields");
        sink.Request.Should().BeNull();
    }

    [UnitTest]
    public async Task HonuaLayerSink_LayerEndingInLineFeed_FailsValidation()
    {
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink);

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels\n"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("identifier");
        sink.Request.Should().BeNull();
    }

    [UnitTest]
    public async Task HonuaLayerSink_InvalidLoadMode_FailsValidation()
    {
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink);

        var (status, _, _) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"),
            ("loadMode", "merge"));

        status.Should().Be(ExecutionJobStatus.Failed);
        sink.Request.Should().BeNull();
    }

    [UnitTest]
    public async Task HonuaLayerSink_SpilledStreamReferenceInput_IsAcceptedLikeInlineInput()
    {
        // A honua-feature-stream:v1 reference (the spilled shape) must load exactly like
        // the inline data:application/geo+json;base64 URI, so a workflow's
        // transform-to-sink success does not depend on whether the transform's output
        // happens to cross FeatureStreamPublisher's inline threshold. The destination is
        // brand new (no catalog layer matches), so the write-destination gate requires an
        // admin submitter before any load runs.
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executorOptions = Options();
        var executor = new HonuaLayerSinkExecutor(
            executorOptions, NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var spillPath = FeatureStreamArtifact.AllocateSpillPath(
            executorOptions.CurrentValue.OutputRootDirectory, "unit-op", HonuaLayerSinkExecutor.HandledProcessId);
        var streamReference = await FeatureStreamArtifact.WriteStreamAsync(
            spillPath,
            ToAsync(Feature(Point(5, 6), ("name", "spilled"))),
            CancellationToken.None);

        var (status, uri, _) = await RunAsync(
            executor,
            ("input", streamReference),
            ("layer", "parcels"),
            ("targetSrid", "4326"),
            ("batchId", "spill-batch"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        sink.Rows.Should().HaveCount(1);
        sink.Rows![0].AttributesJson.Should().Contain("\"name\":\"spilled\"");
        DecodeDescriptor(uri!).GetProperty("featuresWritten").GetInt64().Should().Be(1);
    }

    private static async IAsyncEnumerable<IFeature> ToAsync(params IFeature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
            await Task.CompletedTask;
        }
    }

    [UnitTest]
    public async Task HonuaLayerSink_UpsertWithKeyFields_PassesKeysToCapability()
    {
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, _, _) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("gid", "x")))),
            ("layer", "parcels"),
            ("targetSrid", "4326"),
            ("loadMode", "upsert"),
            ("keyFields", "gid, region"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        sink.Request!.LoadMode.Should().Be(HonuaLayerLoadMode.Upsert);
        sink.Request.KeyFields.Should().Equal("gid", "region");
    }

    // -------------------------------------------------------------------------
    // Destination authorization. sink.honua-layer accepted arbitrary
    // caller-supplied schema/table text with no target-specific authorization —
    // generic Process.Execute permission says nothing about a specific destination.
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task HonuaLayerSink_NoSubmitterSecurityContext_FailsClosed()
    {
        // No JobSecurityScope.Begin at all: mirrors source.honua-layer's fail-closed
        // contract — a job that cannot be constrained to a submitter
        // must be refused rather than writing under an unconstrained identity.
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("submitter security context");
        sink.Request.Should().BeNull("authorization must run, and deny, before any load is attempted");
    }

    [UnitTest]
    public async Task HonuaLayerSink_NoAuthorizationScopeAvailable_FailsClosed()
    {
        // No IServiceScopeFactory supplied: there is no way to evaluate anything, so this
        // must deny rather than silently skip the check.
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink);

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("no authorization scope is available");
        sink.Request.Should().BeNull();
    }

    [UnitTest]
    public async Task HonuaLayerSink_NewDestination_NonAdminSubmitter_IsDenied()
    {
        // 'parcels' does not resolve to any existing catalog layer in the empty snapshot, so
        // this is a request to CREATE a brand-new table. An ordinary (non-admin) submitter
        // must not be able to conjure a new destination into existence: creation of new
        // destinations is governed separately.
        using var securityScope = BeginSubmitterScope(role: "editor");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Failed);
        message.Should().Contain("administrative role");
        sink.Request.Should().BeNull();
    }

    [UnitTest]
    public async Task HonuaLayerSink_NewDestination_AdminSubmitter_IsAuthorized()
    {
        using var securityScope = BeginAdminSubmitterScope();
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());

        var (status, _, _) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2)))),
            ("layer", "parcels"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        sink.Request.Should().NotBeNull();
    }

    [UnitTest]
    public void FindExistingLayerIds_MatchingSchemaAndTable_ReturnsStorageLayerId()
    {
        var snapshot = CatalogSnapshotWithRelationalLayer(layerId: 42, schema: "etl", table: "parcels");

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "parcels").Should().Equal(42);
    }

    [UnitTest]
    public void FindExistingLayerIds_MultipleLayersBoundToSameTable_ReturnsAllDistinctLayerIds()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddResource("res-c", "parcels-c")
            .AddResource("res-v", "parcels-view")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-b", "res-b", "etl.parcels", storageLayerId: 43)
            .AddStorageBinding("bind-c", "res-c", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-v", "res-v", "etl.parcels", storageLayerId: 44, storageType: MetadataV2StorageType.SqlView)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"sink-tests\"", DateTimeOffset.UnixEpoch);

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "parcels")
            .Should().BeEquivalentTo([42, 43]);
    }

    [UnitTest]
    public void FindExistingLayerIds_DifferentTable_DoesNotMatch()
    {
        var snapshot = CatalogSnapshotWithRelationalLayer(layerId: 42, schema: "etl", table: "parcels");

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "other_table")
            .Should().BeEmpty("a different table name must never resolve to another layer's identity");
    }

    [UnitTest]
    public void FindExistingLayerIds_DifferentSchema_DoesNotMatch()
    {
        var snapshot = CatalogSnapshotWithRelationalLayer(layerId: 42, schema: "etl", table: "parcels");

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "other_schema", "parcels")
            .Should().BeEmpty("a same-named table in a different schema must never resolve to another tenant's layer");
    }

    [UnitTest]
    public void FindExistingLayerIds_CaseMismatch_DoesNotMatch()
    {
        // Postgres identifiers here are always double-quoted (case-sensitive literal); a
        // case-mismatched request must not be treated as the same destination.
        var snapshot = CatalogSnapshotWithRelationalLayer(layerId: 42, schema: "etl", table: "parcels");

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "ETL", "Parcels").Should().BeEmpty();
    }

    [UnitTest]
    public void FindExistingLayerIds_LayerReadThroughAView_DoesNotMatch()
    {
        var snapshot = CatalogSnapshot(new CatalogLayer(42, "etl.parcels", MetadataV2StorageType.SqlView));

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "parcels")
            .Should().BeEmpty("a load into a view-backed name stays admin-only, as for any destination without a table layer");
    }

    [UnitTest]
    public void FindExistingLayerIds_EmptyCatalog_ReturnsEmpty()
    {
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph { Revision = 1 }, "\"empty\"", DateTimeOffset.UnixEpoch);

        CatalogLayerWriteAccess.FindExistingLayerIds(snapshot, "etl", "parcels").Should().BeEmpty();
    }

    [Theory]
    [InlineData("append", new[] { AuthorizationOperation.Insert })]
    [InlineData("replace", new[] { AuthorizationOperation.Insert, AuthorizationOperation.Delete })]
    [InlineData("upsert", new[] { AuthorizationOperation.Insert, AuthorizationOperation.Update })]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_ExistingLayerGrantCoversTheLoadMode_Loads(string loadMode, AuthorizationOperation[] granted)
    {
        var (status, message, request) = await LoadIntoPublishedLayerAsync(loadMode, granted);

        status.Should().Be(ExecutionJobStatus.Succeeded, message);
        request.Should().NotBeNull();
    }

    [Theory]
    [InlineData("replace", new[] { AuthorizationOperation.Insert })]
    [InlineData("upsert", new[] { AuthorizationOperation.Insert })]
    [InlineData("upsert", new[] { AuthorizationOperation.Update })]
    [InlineData("append", new[] { AuthorizationOperation.Update, AuthorizationOperation.Delete })]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_ExistingLayerGrantMissesAnOperationOfTheLoadMode_Refuses(
        string loadMode, AuthorizationOperation[] granted)
    {
        var (status, message, request) = await LoadIntoPublishedLayerAsync(loadMode, granted);

        status.Should().Be(ExecutionJobStatus.Failed, message);
        request.Should().BeNull();
    }

    private static async Task<(ExecutionJobStatus Status, string Message, HonuaLayerSinkRequest? Request)> LoadIntoPublishedLayerAsync(
        string loadMode, AuthorizationOperation[] granted)
    {
        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, PublishedLayerScopeFactory(granted));

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", loadMode),
            ("keyFields", "key"));

        return (status, message, sink.Request);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("upsert")]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_SharedTable_DeniedWhenCallerLacksWriteOnSecondLayer(string loadMode)
    {
        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, SharedTableScopeFactory(grantSecondLayer: false));

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", loadMode),
            ("keyFields", "key"));

        status.Should().Be(ExecutionJobStatus.Failed, message);
        sink.Request.Should().BeNull();
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("upsert")]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_SharedTable_AllowedWhenCallerHasWriteOnAllLayers(string loadMode)
    {
        using var securityScope = BeginSubmitterScope(role: "grantee");
        var sink = new CapturingLayerSink();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, SharedTableScopeFactory(grantSecondLayer: true));

        var (status, _, message) = await RunAsync(
            executor,
            ("input", BuildInputUri(Feature(Point(1, 2), ("key", "a")))),
            ("schema", "etl"),
            ("layer", "parcels"),
            ("loadMode", loadMode),
            ("keyFields", "key"));

        status.Should().Be(ExecutionJobStatus.Succeeded, message);
        sink.Request.Should().NotBeNull();
    }

    private static IServiceScopeFactory SharedTableScopeFactory(bool grantSecondLayer)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddResource("res-a", "parcels-a")
            .AddResource("res-b", "parcels-b")
            .AddStorageBinding("bind-a", "res-a", "etl.parcels", storageLayerId: 42)
            .AddStorageBinding("bind-b", "res-b", "etl.parcels", storageLayerId: 43)
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 0, storageBindingId: "bind-a")
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 0, storageBindingId: "bind-b")
            .Build();
        var permissions = Substitute.For<IPermissionResolver>();
        permissions.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<AuthorizationOperation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var service = call.ArgAt<string>(2);
                var allowed = string.Equals(service, "svc-a", StringComparison.Ordinal)
                    || (grantSecondLayer && string.Equals(service, "svc-b", StringComparison.Ordinal));
                return allowed
                    ? PermissionDecision.Allow(new PermissionGrant { Service = service, Layer = "*", Operation = "write" })
                    : PermissionDecision.NoMatch();
            });
        var services = new ServiceCollection();
        services.AddOptions<RbacOptions>();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(permissions);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static IServiceScopeFactory PublishedLayerScopeFactory(AuthorizationOperation[] granted)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc", "svc", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures])
            .AddResource("res", "parcels")
            .AddStorageBinding("bind", "res", "etl.parcels", storageLayerId: 42)
            .AddPublication("pub", "svc", "res", layerIndex: 0, storageBindingId: "bind")
            .Build();
        var permissions = Substitute.For<IPermissionResolver>();
        permissions.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<AuthorizationOperation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => granted.Contains(call.Arg<AuthorizationOperation>())
                ? PermissionDecision.Allow(new PermissionGrant { Service = "svc", Layer = "*", Operation = "write" })
                : PermissionDecision.NoMatch());
        var services = new ServiceCollection();
        services.AddOptions<RbacOptions>();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(permissions);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_CommittedLoad_RefreshesLayersPublishedFromTheTable()
    {
        var publishing = Substitute.For<ILayerPublishingService>();

        var result = await LoadWithPublishingAsync(publishing);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        result.Warnings.Should().BeNullOrEmpty();
        await publishing.Received(1).RefreshMaterializedFeaturesForSourceTableAsync(
            "Host=refresh", "etl", "parcels", Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task HonuaLayerSink_CommittedLoadWhoseRefreshFails_SucceedsWithAWarning()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("refresh failed"));

        var result = await LoadWithPublishingAsync(publishing);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, "the rows are committed either way");
        result.Warnings.Should().HaveCount(1);
        await publishing.Received(1).RefreshMaterializedFeaturesForSourceTableAsync(
            "Host=refresh", "etl", "parcels", Arg.Any<CancellationToken>());
    }

    private static async Task<JobExecutionResult> LoadWithPublishingAsync(ILayerPublishingService publishing)
    {
        using var securityScope = BeginAdminSubmitterScope();
        var connections = Substitute.For<IDatabaseConnectionProvider>();
        connections.GetConnectionString().Returns("Host=refresh");
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(new EmptyMetadataV2GraphProvider())
            .AddSingleton(publishing)
            .AddSingleton(connections)
            .BuildServiceProvider();
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, new CapturingLayerSink(),
            services.GetRequiredService<IServiceScopeFactory>());

        return await executor.ExecuteAsync(
            CreateRecord(("input", BuildInputUri(Feature(Point(1, 2)))), ("schema", "etl"), ("layer", "parcels")),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);
    }

    private static MetadataV2GraphSnapshot CatalogSnapshotWithRelationalLayer(int layerId, string schema, string table)
        => CatalogSnapshot(new CatalogLayer(layerId, $"{schema}.{table}", MetadataV2StorageType.RelationalTable));

    internal static MetadataV2GraphSnapshot CatalogSnapshot(params CatalogLayer[] layers)
    {
        var resources = layers.Select(static layer => new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{layer.LayerId}", Name = $"layer-{layer.LayerId}" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        }).ToList();
        var bindings = layers.Select(static layer => new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{layer.LayerId}", Name = $"binding-{layer.LayerId}" },
            ResourceId = $"res-{layer.LayerId}",
            StorageType = layer.StorageType,
            Locator = layer.Locator,
            StorageLayerId = layer.LayerId,
        }).ToList();

        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Resources = resources,
            StorageBindings = bindings,
        };
        return new MetadataV2GraphSnapshot(graph, "\"sink-tests\"", DateTimeOffset.UnixEpoch);
    }

    internal sealed record CatalogLayer(int LayerId, string Locator, MetadataV2StorageType StorageType);

    private sealed class CapturingLayerSink : IHonuaLayerSink
    {
        public HonuaLayerSinkRequest? Request { get; private set; }

        public IReadOnlyList<HonuaLayerSinkRow>? Rows { get; private set; }

        public Task<HonuaLayerSinkOutcome> LoadAsync(
            HonuaLayerSinkRequest request,
            IReadOnlyList<HonuaLayerSinkRow> rows,
            CancellationToken cancellationToken)
        {
            Request = request;
            Rows = rows;
            return Task.FromResult(new HonuaLayerSinkOutcome(rows.Count, request.Schema, request.Table, request.BatchId));
        }
    }

    private static IServiceScopeFactory EmptyCatalogScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(new EmptyMetadataV2GraphProvider());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class EmptyMetadataV2GraphProvider : IMetadataV2GraphProvider
    {
        private readonly MetadataV2GraphSnapshot _snapshot =
            new(new MetadataV2Graph { Revision = 1 }, "\"empty\"", DateTimeOffset.UnixEpoch);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(revision == _snapshot.Revision ? _snapshot : null);
    }

    private static IDisposable BeginAdminSubmitterScope() => BeginSubmitterScope("admin");

    private static IDisposable BeginSubmitterScope(string role) => JobSecurityScope.Begin(
        new JobSecurityContext(
            PrincipalId: "test-submitter",
            TenantId: null,
            Claims: [new JobSecurityClaim(ClaimTypes.Role, role)]));

    private static JsonElement DecodeDescriptor(string uri)
    {
        const string prefix = "data:application/json;base64,";
        uri.Should().StartWith(prefix);
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(uri[prefix.Length..]));
        return JsonElement.Parse(json);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7),
            // Path.Combine args are a temp-dir root plus a literal relative folder name; no rooted-segment risk.
            OutputRootDirectory = Path.Join(Path.GetTempPath(), "honua-geoprocessing-outputs")
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);
        return monitor;
    }

    private static Point Point(double x, double y)
        => NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326).CreatePoint(new Coordinate(x, y));

    private static Feature Feature(Geometry geometry, params (string Name, object Value)[] attributes)
    {
        var table = new AttributesTable();
        foreach (var (name, value) in attributes)
        {
            table.Add(name, value);
        }

        return new Feature(geometry, table);
    }

    private static string BuildInputUri(params IFeature[] features)
    {
        var collection = new FeatureCollection();
        foreach (var feature in features)
        {
            collection.Add(feature);
        }

        var json = new GeoJsonWriter().Write(collection);
        return DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri, string Message)> RunAsync(
        HonuaLayerSinkExecutor executor,
        params (string Name, string Value)[] inputs)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");
        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.Arg<string>());

        var record = CreateRecord(inputs);
        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);
        return (result.Status, publishedUri, result.ErrorMessage ?? string.Empty);
    }

    [UnitTest]
    public async Task HonuaLayerSink_ThreeDimensionalGeometry_PreservesZInEncodedWkb()
    {
        using var securityScope = BeginAdminSubmitterScope();
        IReadOnlyList<HonuaLayerSinkRow>? capturedRows = null;
        var sink = Substitute.For<IHonuaLayerSink>();
        sink.LoadAsync(Arg.Any<HonuaLayerSinkRequest>(), Arg.Any<IReadOnlyList<HonuaLayerSinkRow>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedRows = call.Arg<IReadOnlyList<HonuaLayerSinkRow>>();
                var req = call.Arg<HonuaLayerSinkRequest>();
                return new HonuaLayerSinkOutcome(capturedRows.Count, req.Schema, req.Table, req.BatchId);
            });
        var executor = new HonuaLayerSinkExecutor(
            Options(), NullLogger<HonuaLayerSinkExecutor>.Instance, sink, EmptyCatalogScopeFactory());
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);
        var pointZ = factory.CreatePoint(new CoordinateZ(10.5, 20.5, 123.5));
        var point2d = factory.CreatePoint(new Coordinate(1.0, 2.0));

        var inputPayload = FeatureCollectionArtifact.WriteFeatureCollection(
            [Feature(pointZ), Feature(point2d)], "source.test");
        var (status, _, message) = await RunAsync(
            executor,
            ("input", FeatureCollectionArtifact.BuildDataUri(inputPayload)),
            ("layer", "parcels_z"),
            ("targetSrid", "4326"));

        status.Should().Be(ExecutionJobStatus.Succeeded, message);
        capturedRows.Should().HaveCount(2);
        var reader = new WKBReader();
        var writtenZ = reader.Read(capturedRows![0].WellKnownBinary);
        writtenZ.Coordinate.Z.Should().Be(123.5);
        var written2d = reader.Read(capturedRows[1].WellKnownBinary);
        double.IsNaN(written2d.Coordinate.Z).Should().BeTrue();
    }
    private static ExecutionJobRecord CreateRecord(params (string Name, string Value)[] inputs)
    {
        const string processId = HonuaLayerSinkExecutor.HandledProcessId;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
        };

        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters
            }
        };

    }

}
