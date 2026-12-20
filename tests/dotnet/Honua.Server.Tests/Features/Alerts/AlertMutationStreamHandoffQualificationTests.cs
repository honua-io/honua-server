// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Server.Features.Streaming;
using Honua.Server.Tests.Infrastructure;
using Honua.Server.Tests.Realtime;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

// Qualifies the mutation-to-stream-to-alert handoff:
// 1. Deterministic fault between evaluation and checkpoint persistence + restart.
// 2. Deterministic fault right after change read (before outbox commit) + restart.
// 3. Real SSE subscriber correlated by generation to alert/outbox row (+ non-matching mutation)
//    plus delivery channel outage and recovery draining the outbox once.
[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.ContractTesting)]
[Collection("Database.Alerts")]
public sealed partial class AlertMutationStreamHandoffQualificationTests(PrivateDatabaseFixtureAdapter database)
    : IClassFixture<PrivateDatabaseFixtureAdapter>
{
    private const string ServiceId = "alert-handoff-qual";
    private const string SystemSchema = "honua";
    private const string EditPath = "/rest/services/test/FeatureServer/0/applyEdits";
    private const string SsePath = "/api/v1/streaming/features?layers=0&bbox=-1,-1,1,1";

    [IntegrationTest(Timeout = 180000)]
    public async Task AlertEvaluationBackgroundService_FaultBeforeCheckpointPersist_RestartProducesSingleAlert()
    {
        var spec = new FaultCaseSpec { LayerId = 388101, RuleId = 38810101, ObjectId = 38810111, WorkerName = $"evaluator-cp-{Guid.NewGuid():N}" };
        await RunFaultRecoveryCaseAsync(spec, new FaultInjection(AlertEvaluationPassBoundary.BeforeCheckpointPersist, null, FaultExpectation.OutboxPersisted));
    }

    [IntegrationTest(Timeout = 180000)]
    public async Task AlertPipeline_FaultAfterChangeRead_RestartEvaluatesWithoutDropOrDuplicate()
    {
        var spec = new FaultCaseSpec { LayerId = 388102, RuleId = 38810201, ObjectId = 38810211, WorkerName = $"evaluator-read-{Guid.NewGuid():N}" };
        await RunFaultRecoveryCaseAsync(spec, new FaultInjection(null, AlertPipelinePassBoundary.AfterChangeRead, FaultExpectation.OutboxAbsent));
    }

    [IntegrationTest(Timeout = 180000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task MutationToStreamToAlert_MatchingAndNonMatchingWithOutageRecovery_CorrelatesByGenerationAndDrainsOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var session = await StartStreamSessionAsync(timeout.Token);
        await using var host = session.Host;
        await using var dataSource = session.DataSource;
        using var client = session.Client;
        using var sseResponse = session.SseResponse;
        using var sseReader = session.SseReader;

        var options = CreateAlertOptions(session.WorkerName);
        var sink = new RecoverableWebhookSink();
        await using var evaluator = CreateEvaluator(new EvaluatorConfig { DataSource = dataSource, Provider = session.Provider, GraphProvider = session.GraphProvider, Options = options });
        await using var dispatcher = CreateDispatcher(session.Provider, options, sink);
        await evaluator.Service.StartAsync(CancellationToken.None);
        await dispatcher.Service.StartAsync(CancellationToken.None);

        var mutations = await PublishStreamMutationsAsync(session, timeout.Token);
        await AssertStreamCorrelatedAsync(sseReader, mutations, timeout.Token);
        await WaitForCheckpointAsync(session.Checkpoints, session.WorkerName, mutations.MatchGeneration);
        var emitted = await AssertSingleAlertAndOutboxAsync(dataSource, session.RuleId, mutations);
        await AssertOutageThenRecoveryAsync(new RecoveryContext(dataSource, session.DispatchStore, sink), session.RuleId, emitted.EventId);
        (await session.Checkpoints.GetAsync(session.WorkerName)).LastGeneration.Should().BeGreaterThanOrEqualTo(mutations.MatchGeneration);
    }

    private async Task RunFaultRecoveryCaseAsync(FaultCaseSpec spec, FaultInjection injection)
    {
        var provider = new TestDatabaseConnectionProvider(database.DataSource);
        var checkpoints = new PostgresAlertCheckpointStore(provider);
        await CleanupLayerAsync(spec.LayerId, spec.RuleId, spec.WorkerName);
        try
        {
            var watermark = await PrepareFaultScenarioAsync(spec, checkpoints);
            var options = CreateAlertOptions(spec.WorkerName);
            var graph = BuildGraph(ServiceId, spec.LayerId);
            var generation = await RunCrashedEvaluatorAsync(new CrashRun(provider, graph, options)
            {
                Spec = spec,
                Watermark = watermark,
                Injection = injection
            });
            await VerifyRestartedEvaluatorAsync(new RestartRun(provider, graph, options)
            {
                Spec = spec,
                Checkpoints = checkpoints,
                Generation = generation
            });
        }
        finally
        {
            await CleanupLayerAsync(spec.LayerId, spec.RuleId, spec.WorkerName);
        }
    }

    private async Task<long> PrepareFaultScenarioAsync(FaultCaseSpec spec, PostgresAlertCheckpointStore checkpoints)
    {
        await InsertThresholdRuleAsync(database.DataSource, spec.RuleId, new RuleTarget(ServiceId, spec.LayerId));
        var watermark = await MaxFeatureChangeGenerationAsync(database.DataSource);
        await checkpoints.SetAsync(new AlertWorkerCheckpoint
        {
            WorkerName = spec.WorkerName,
            LastGeneration = watermark,
            LastDwellSweepAt = DateTimeOffset.UtcNow,
        });
        return watermark;
    }

    private async Task<long> RunCrashedEvaluatorAsync(CrashRun run)
    {
        var faultHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new EvaluatorConfig
        {
            DataSource = database.DataSource,
            Provider = run.Provider,
            GraphProvider = run.Graph,
            Options = run.Options,
            PassFaultInjector = run.Injection.PassBoundary is { } pb ? b => { if (b == pb) TripBoundary(pb.ToString(), faultHit); } : null,
            PipelineFaultInjector = run.Injection.PipelineBoundary is { } pl ? b => { if (b == pl) TripBoundary(pl.ToString(), faultHit); } : null,
        };
        var generation = await InsertFeatureAndReadGenerationAsync(database.DataSource, run.Spec.LayerId, new FeaturePoint(run.Spec.ObjectId, 75));
        await using (var crashed = CreateEvaluator(config))
        {
            await crashed.Service.StartAsync(CancellationToken.None);
            await faultHit.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var checkpoint = await new PostgresAlertCheckpointStore(run.Provider).GetAsync(run.Spec.WorkerName);
            checkpoint.LastGeneration.Should().Be(run.Watermark);
            var expectOutbox = run.Injection.Expectation == FaultExpectation.OutboxPersisted;
            var expectedEvents = expectOutbox ? new[] { generation } : Array.Empty<long>();
            (await ReadEventGenerationsAsync(database.DataSource, run.Spec.RuleId)).Should().Equal(expectedEvents);
            (await CountDispatchesForRuleAsync(database.DataSource, run.Spec.RuleId)).Should().Be(expectOutbox ? 1 : 0);
        }

        return generation;
    }

    private async Task VerifyRestartedEvaluatorAsync(RestartRun run)
    {
        var config = new EvaluatorConfig { DataSource = database.DataSource, Provider = run.Provider, GraphProvider = run.Graph, Options = run.Options };
        await using var restarted = CreateEvaluator(config);
        await restarted.Service.StartAsync(CancellationToken.None);
        await WaitForCheckpointAsync(run.Checkpoints, run.Spec.WorkerName, run.Generation);
        (await ReadEventGenerationsAsync(database.DataSource, run.Spec.RuleId)).Should().Equal(run.Generation);
        (await CountDispatchesForRuleAsync(database.DataSource, run.Spec.RuleId)).Should().Be(1);
        (await ReadStateGenerationAsync(database.DataSource, new StateKey(run.Spec.RuleId, run.Spec.LayerId, run.Spec.ObjectId))).Should().Be(run.Generation);
    }

    private static async Task<StreamSession> StartStreamSessionAsync(CancellationToken ct)
    {
        const long ruleId = 38810301;
        var workerName = $"evaluator-sse-{Guid.NewGuid():N}";
        var marker = $"handoff-{Guid.NewGuid():N}";
        var (host, client, warmupObjectId) = await StartWarmStreamHostAsync(marker, ct);
        var dataSource = NpgsqlDataSource.Create(host.DatabaseConnectionProvider.GetConnectionString());
        var provider = new TestDatabaseConnectionProvider(dataSource);
        var checkpoints = new PostgresAlertCheckpointStore(provider);
        var graphProvider = host.GetService<IMetadataV2GraphProvider>();
        var layerId = await SeedStreamSessionAsync(new StreamSeedRequest
        {
            DataSource = dataSource,
            Checkpoints = checkpoints,
            GraphProvider = graphProvider,
            WarmupObjectId = warmupObjectId,
            RuleId = ruleId,
            WorkerName = workerName,
        }, ct);
        var (sseResponse, sseReader) = await OpenSseAsync(client, ct);
        return new StreamSession(host, dataSource, client)
        {
            Provider = provider,
            Checkpoints = checkpoints,
            DispatchStore = new PostgresAlertDispatchStore(provider, NullLogger<PostgresAlertDispatchStore>.Instance),
            GraphProvider = graphProvider,
            LayerId = layerId,
            RuleId = ruleId,
            WorkerName = workerName,
            Marker = marker,
            SseResponse = sseResponse,
            SseReader = sseReader,
        };
    }

    private static async Task<(WebAppFixture Host, HttpClient Client, long WarmupObjectId)>
        StartWarmStreamHostAsync(string marker, CancellationToken ct)
    {
        var host = TwoHostFeatureHarness.NewHost();
        await host.InitializeAsync();
        TwoHostFeatureHarness.EnableEditing(host);
        var client = host.CreateAdminClient();
        var warmupObjectId = await AddFeatureAsync(client, new SpatialEdit { Name = $"{marker}-warmup", Category = "routine", X = 20, Y = 20 }, ct);
        await TwoHostFeatureHarness.WaitForRelayAsync(host, ct);
        return (host, client, warmupObjectId);
    }

    private static async Task<int> SeedStreamSessionAsync(StreamSeedRequest seed, CancellationToken ct)
    {
        var layerId = await ReadLatestLayerIdForObjectAsync(seed.DataSource, seed.WarmupObjectId);
        var serviceName = await ResolveServiceNameAsync(seed.GraphProvider, layerId, ct);
        var zoneId = await InsertZoneAsync(seed.DataSource, serviceName);
        await InsertGeofenceEnterRuleAsync(seed.DataSource, seed.RuleId, new GeofenceTarget(serviceName, layerId, zoneId));
        await seed.Checkpoints.SetAsync(new AlertWorkerCheckpoint
        {
            WorkerName = seed.WorkerName,
            LastGeneration = await MaxFeatureChangeGenerationAsync(seed.DataSource),
            LastDwellSweepAt = DateTimeOffset.UtcNow,
        }, ct);
        return layerId;
    }

    private static async Task<PublishedMutations> PublishStreamMutationsAsync(StreamSession session, CancellationToken ct)
    {
        var nonMatchId = await AddFeatureAsync(session.Client, new SpatialEdit { Name = $"{session.Marker}-nonmatch", Category = "routine", X = 20, Y = 20 }, ct);
        var nonMatchGen = await ReadLatestGenerationForObjectAsync(session.DataSource, session.LayerId, nonMatchId);
        var matchId = await AddFeatureAsync(session.Client, new SpatialEdit { Name = $"{session.Marker}-match", Category = "alert", X = 0, Y = 0 }, ct);
        var matchGen = await ReadLatestGenerationForObjectAsync(session.DataSource, session.LayerId, matchId);
        matchGen.Should().BeGreaterThan(nonMatchGen);
        return new PublishedMutations { NonMatchObjectId = nonMatchId, NonMatchGeneration = nonMatchGen, MatchObjectId = matchId, MatchGeneration = matchGen };
    }

    private static async Task AssertStreamCorrelatedAsync(StreamReader reader, PublishedMutations m, CancellationToken ct)
    {
        var frame = await WaitForFeatureFrameAsync(reader, new FrameTarget(m.MatchObjectId, m.NonMatchObjectId), ct);
        frame.Id.Should().Be(FeatureStreamCursor.Format(m.MatchGeneration));
        frame.Cursor.Should().Be(m.MatchGeneration);
        frame.ObjectId.Should().Be(m.MatchObjectId);
        frame.Operation.Should().Be("insert");
    }

    private static async Task<AlertEventRow> AssertSingleAlertAndOutboxAsync(
        NpgsqlDataSource dataSource, long ruleId, PublishedMutations m)
    {
        var events = await ReadEventsForRuleAsync(dataSource, ruleId);
        var emitted = events.Should().ContainSingle().Subject;
        emitted.Generation.Should().Be(m.MatchGeneration);
        emitted.ObjectId.Should().Be(m.MatchObjectId);
        (await ReadEventsForObjectAsync(dataSource, ruleId, m.NonMatchObjectId)).Should().BeEmpty();
        (await CountDispatchesForRuleAsync(dataSource, ruleId)).Should().Be(1);
        return emitted;
    }

    private static async Task AssertOutageThenRecoveryAsync(RecoveryContext ctx, long ruleId, long eventId)
    {
        await WaitUntilAsync(async () =>
        {
            var rows = await ReadDispatchesForRuleAsync(ctx.DataSource, ruleId);
            return rows.Count == 1 && rows[0].Attempts >= 1 && rows[0].LastError == "Channel offline.";
        });
        var offline = (await ReadDispatchesForRuleAsync(ctx.DataSource, ruleId)).Should().ContainSingle().Subject;
        offline.EventId.Should().Be(eventId);
        offline.Status.Should().NotBe(AlertDispatchStatus.Delivered);
        offline.DeliveredAt.Should().BeNull();
        offline.Attempts.Should().BeGreaterThanOrEqualTo(1);
        offline.LastError.Should().Be("Channel offline.");
        ctx.Sink.DeliveredEventIds.Should().BeEmpty();
        var offlineBacklog = await ctx.DispatchStore.GetBacklogAsync();
        offlineBacklog.PendingCount.Should().Be(1);
        offlineBacklog.DeadLetteredCount.Should().Be(0);

        ctx.Sink.GoOnline();
        await WaitUntilAsync(async () =>
        {
            var rows = await ReadDispatchesForRuleAsync(ctx.DataSource, ruleId);
            return rows.Count == 1 && rows[0].Status == AlertDispatchStatus.Delivered;
        });
        ctx.Sink.DeliveredEventIds.Should().Equal(eventId);
        (await ReadDispatchesForRuleAsync(ctx.DataSource, ruleId)).Should().ContainSingle().Subject.DeliveredAt.Should().NotBeNull();
        var recovered = await ctx.DispatchStore.GetBacklogAsync();
        recovered.PendingCount.Should().Be(0);
        recovered.DeadLetteredCount.Should().Be(0);
    }

    private static void TripBoundary(string boundaryName, TaskCompletionSource faultHit)
    {
        faultHit.TrySetResult();
        throw new InjectedQualificationFaultException($"Injected fault at {boundaryName}.");
    }

    private static async Task<(HttpResponseMessage Response, StreamReader Reader)> OpenSseAsync(HttpClient client, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SsePath);
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        (await ReadNextSseFrameAsync(reader, ct)).EventName.Should().Be("status");
        return (response, reader);
    }
}
