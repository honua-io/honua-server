// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Server.Features.Infrastructure.Coordination;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class AlertMutationStreamHandoffQualificationTests
{
    private static AlertOptions CreateAlertOptions(string workerName) => new()
    {
        Enabled = true,
        Evaluation = new AlertEvaluationOptions
        {
            WorkerName = workerName,
            IdleDelay = TimeSpan.FromMilliseconds(25),
            LeaderLeaseDuration = TimeSpan.FromSeconds(5),
            DwellSweepInterval = TimeSpan.FromHours(1),
            ChangeBatchSize = 50,
            NoLeaderThreshold = TimeSpan.FromSeconds(2),
            HeartbeatStalenessThreshold = TimeSpan.FromSeconds(30),
        },
        Dispatch = new AlertDispatchOptions
        {
            ClaimBatchSize = 20,
            IdleDelay = TimeSpan.FromMilliseconds(25),
            InitialBackoff = TimeSpan.FromMilliseconds(50),
            MaxBackoff = TimeSpan.FromMilliseconds(100),
            CircuitBreakerThreshold = 20,
            CircuitBreakerCooldown = TimeSpan.FromSeconds(5),
            MaxNotificationsPerMinutePerChannel = 0,
        },
    };

    private static TestMetadataV2GraphProvider BuildGraph(string serviceName, int layerId)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource($"resource.{layerId}", serviceName)
            .AddService($"service.{layerId}", serviceName)
            .AddPublication($"publication.{layerId}", $"service.{layerId}", $"resource.{layerId}", layerIndex: layerId)
            .Build();
        return new TestMetadataV2GraphProvider(graph);
    }

    private static async Task<string> ResolveServiceNameAsync(
        IMetadataV2GraphProvider graphProvider, int storageLayerId, CancellationToken ct)
    {
        var snapshot = await graphProvider.GetCurrentAsync(ct);
        foreach (var service in snapshot.Graph.Services)
        {
            foreach (var pub in snapshot.PublicationsForService(service.Metadata.Id).Where(snapshot.IsRoutable))
            {
                if ((snapshot.ResolveStorageLayerId(pub) ?? pub.LayerIndex) == storageLayerId)
                {
                    return service.Metadata.Name;
                }
            }
        }

        throw new InvalidOperationException($"No routable service found for storage layer {storageLayerId}.");
    }

    private static RunningEvaluator CreateEvaluator(EvaluatorConfig config)
    {
        var optionValues = Options.Create(config.Options);
        var metrics = TestTelemetry.CreateAlertPipelineMetrics();
        var edition = AllowAllEditionPolicy();
        var writer = new AlertDispatchWriter(new PostgresAlertOutboxWriter(config.Provider), metrics, NullLogger<AlertDispatchWriter>.Instance);
        var pipeline = new AlertPipeline(
            new PostgresAlertChangeReader(config.Provider),
            new PostgresAlertRuleRepository(config.Provider, NullLogger<PostgresAlertRuleRepository>.Instance),
            new PostgresAlertStateStore(config.Provider, NullLogger<PostgresAlertStateStore>.Instance),
            Substitute.For<IFeatureReader>(), config.GraphProvider, new DefaultAlertEvaluator(),
            edition, writer, NullLogger<AlertPipeline>.Instance, config.PipelineFaultInjector);
        var leases = new PostgresLeaseStore(new PostgresExecutionJobStore(
            new JobStoreDatabase(config.DataSource, SystemSchema),
            Options.Create(new JobStoreOptions()), NullLogger<PostgresExecutionJobStore>.Instance));
        var leader = new LeaseLeaderElectionStrategy(leases, optionValues, NullLogger<LeaseLeaderElectionStrategy>.Instance);
        var services = new ServiceCollection()
            .AddSingleton<IAlertCheckpointStore>(new PostgresAlertCheckpointStore(config.Provider))
            .AddSingleton<IAlertPipeline>(pipeline)
            .BuildServiceProvider();
        var service = new AlertEvaluationBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), leader, optionValues, metrics,
            NullLogger<AlertEvaluationBackgroundService>.Instance, faultInjector: config.PassFaultInjector);
        return new RunningEvaluator(service, services);
    }

    private static RunningDispatcher CreateDispatcher(
        IAdoNetDatabaseConnectionProvider provider, AlertOptions options, IAlertDeliverySink sink)
    {
        var optionValues = Options.Create(options);
        var stateStore = new PostgresAlertChannelDeliveryStateStore(provider);
        var services = new ServiceCollection()
            .AddSingleton<IAlertDispatchStore>(new PostgresAlertDispatchStore(provider, NullLogger<PostgresAlertDispatchStore>.Instance))
            .AddSingleton<IAlertEventStore>(new PostgresAlertEventStore(provider))
            .AddSingleton<IAlertLifecycleStore>(new PostgresAlertLifecycleStore(provider))
            .AddSingleton(AllowAllEditionPolicy())
            .AddSingleton(new AlertChannelCircuitBreaker(stateStore, optionValues, TimeProvider.System))
            .AddSingleton(new AlertNotificationRateLimiter(stateStore, optionValues, TimeProvider.System))
            .BuildServiceProvider();
        var service = new AlertDispatchBackgroundService(
            services.GetRequiredService<IServiceScopeFactory>(), [sink], optionValues,
            TestTelemetry.CreateAlertPipelineMetrics(), NullLogger<AlertDispatchBackgroundService>.Instance);
        return new RunningDispatcher(service, services);
    }

    private static IAlertEditionPolicy AllowAllEditionPolicy()
    {
        var edition = Substitute.For<IAlertEditionPolicy>();
        edition.IsRuleAllowed(Arg.Any<AlertRuleDefinition>()).Returns(true);
        edition.IsChannelAllowed(Arg.Any<AlertChannelType>()).Returns(true);
        edition.IsChannelConfigured(Arg.Any<AlertChannelType>()).Returns(true);
        return edition;
    }

    private static async Task<long> AddFeatureAsync(HttpClient client, SpatialEdit edit, CancellationToken ct)
    {
        var json = $$$"""{"adds":[{"attributes":{"name":"{{{edit.Name}}}","category":"{{{edit.Category}}}"},"geometry":{"x":{{{edit.X}}},"y":{{{edit.Y}}}}}]}""";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(EditPath, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        var result = doc.RootElement.GetProperty("addResults")[0];
        result.GetProperty("success").GetBoolean().Should().BeTrue(body);
        return result.GetProperty("objectId").GetInt64();
    }

    private static async Task<ParsedFeatureFrame> WaitForFeatureFrameAsync(
        StreamReader reader, FrameTarget target, CancellationToken ct)
    {
        while (true)
        {
            var frame = await ReadNextSseFrameAsync(reader, ct);
            if (!string.Equals(frame.EventName, "feature-change", StringComparison.Ordinal))
            {
                frame.EventName.Should().NotBe("reset");
                continue;
            }

            using var doc = JsonDocument.Parse(frame.Data);
            var objectId = doc.RootElement.GetProperty("objectId").GetInt64();
            objectId.Should().NotBe(target.ForbiddenObjectId, "non-matching mutation must not be delivered on the filtered SSE stream");
            if (objectId == target.ExpectedObjectId)
            {
                return new ParsedFeatureFrame(frame.Id, doc.RootElement.GetProperty("cursor").GetInt64(),
                    objectId, doc.RootElement.GetProperty("operation").GetString() ?? string.Empty);
            }
        }
    }

    private static async Task<RawSseFrame> ReadNextSseFrameAsync(StreamReader reader, CancellationToken ct)
    {
        string? eventName = null;
        string? id = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0 && (eventName is not null || data.Length > 0))
            {
                return new RawSseFrame(eventName ?? "message", id, data.ToString());
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line[7..];
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Append(data.Length > 0 ? "\n" : string.Empty).Append(line[6..]);
            }
        }

        throw new EndOfStreamException("SSE stream ended before the expected frame arrived.");
    }

    private static Task WaitForCheckpointAsync(PostgresAlertCheckpointStore store, string workerName, long generation)
        => WaitUntilAsync(async () => (await store.GetAsync(workerName)).LastGeneration >= generation);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private sealed class RecoverableWebhookSink(bool online) : IAlertDeliverySink
    {
        private volatile bool _online = online;
        private int _failedAttempts;
        public AlertChannelType ChannelType => AlertChannelType.Webhook;
        public int FailedAttempts => Volatile.Read(ref _failedAttempts);
        public ConcurrentQueue<long> DeliveredEventIds { get; } = new();
        public void SetOnline(bool online) => _online = online;

        public Task<AlertDeliveryResult> DeliverAsync(AlertDispatchItem item, AlertEventEnvelope alertEvent, CancellationToken ct = default)
        {
            if (!_online)
            {
                Interlocked.Increment(ref _failedAttempts);
                return Task.FromResult(new AlertDeliveryResult { Succeeded = false, Retryable = true, Error = "Channel offline." });
            }

            DeliveredEventIds.Enqueue(item.EventId);
            return Task.FromResult(new AlertDeliveryResult { Succeeded = true, Retryable = false });
        }
    }

    private sealed class InjectedQualificationFaultException(string message) : Exception(message);
    private sealed record FaultCaseSpec(int LayerId, long RuleId, long ObjectId, string WorkerName);
    private sealed record RuleTarget(string ServiceId, int LayerId);
    private sealed record GeofenceTarget(string ServiceId, int LayerId, long ZoneId);
    private sealed record FeaturePoint(long ObjectId, long Value);
    private sealed record StateKey(long RuleId, int LayerId, long ObjectId);
    private sealed record SpatialEdit(string Name, string Category, double X, double Y);
    private sealed record FrameTarget(long ExpectedObjectId, long ForbiddenObjectId);
    private sealed record RawSseFrame(string EventName, string? Id, string Data);
    private sealed record ParsedFeatureFrame(string? Id, long Cursor, long ObjectId, string Operation);
    private sealed record AlertEventRow(long EventId, long Generation, long ObjectId);
    private sealed record DispatchRow(long DispatchId, long EventId, AlertDispatchStatus Status, int Attempts, string? LastError, DateTimeOffset? DeliveredAt);
    private sealed record PublishedMutations(long NonMatchObjectId, long NonMatchGeneration, long MatchObjectId, long MatchGeneration);
    private sealed record RecoveryContext(NpgsqlDataSource DataSource, PostgresAlertDispatchStore DispatchStore, RecoverableWebhookSink Sink);

    private sealed record EvaluatorConfig(NpgsqlDataSource DataSource, IAdoNetDatabaseConnectionProvider Provider, IMetadataV2GraphProvider GraphProvider, AlertOptions Options)
    {
        public Action<AlertEvaluationPassBoundary>? PassFaultInjector { get; init; }
        public Action<AlertPipelinePassBoundary>? PipelineFaultInjector { get; init; }
    }

    private enum FaultExpectation { OutboxAbsent, OutboxPersisted }
    private sealed record FaultInjection(AlertEvaluationPassBoundary? PassBoundary, AlertPipelinePassBoundary? PipelineBoundary, FaultExpectation Expectation);

    private sealed record CrashRun(IAdoNetDatabaseConnectionProvider Provider, IMetadataV2GraphProvider Graph, AlertOptions Options)
    {
        public required FaultCaseSpec Spec { get; init; }
        public required long Watermark { get; init; }
        public required FaultInjection Injection { get; init; }
    }

    private sealed record RestartRun(IAdoNetDatabaseConnectionProvider Provider, IMetadataV2GraphProvider Graph, AlertOptions Options)
    {
        public required FaultCaseSpec Spec { get; init; }
        public required PostgresAlertCheckpointStore Checkpoints { get; init; }
        public required long Generation { get; init; }
    }

    private sealed record StreamSession(WebAppFixture Host, NpgsqlDataSource DataSource, HttpClient Client)
    {
        public required TestConnectionProvider Provider { get; init; }
        public required PostgresAlertCheckpointStore Checkpoints { get; init; }
        public required PostgresAlertDispatchStore DispatchStore { get; init; }
        public required IMetadataV2GraphProvider GraphProvider { get; init; }
        public required int LayerId { get; init; }
        public required long RuleId { get; init; }
        public required string WorkerName { get; init; }
        public required string Marker { get; init; }
        public required HttpResponseMessage SseResponse { get; init; }
        public required StreamReader SseReader { get; init; }
    }

    private sealed record RunningEvaluator(AlertEvaluationBackgroundService Service, ServiceProvider Provider) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            await Provider.DisposeAsync();
        }
    }

    private sealed record RunningDispatcher(AlertDispatchBackgroundService Service, ServiceProvider Provider) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            await Provider.DisposeAsync();
        }
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;
        public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct = default) => await dataSource.OpenConnectionAsync(ct);
        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(IsolationLevel level = IsolationLevel.RepeatableRead, CancellationToken ct = default)
        {
            var conn = await dataSource.OpenConnectionAsync(ct);
            return (conn, await conn.BeginTransactionAsync(level, ct));
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return operation(); }
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken ct = default) { ct.ThrowIfCancellationRequested(); return operation(); }
    }
}
