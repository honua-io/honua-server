// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed record FeatureDataAccessDependencies(
    IAdoNetDatabaseConnectionProvider ConnectionProvider,
    IGeometryProcessor GeometryProcessor,
    IFeatureCacheManager CacheManager,
    ObjectPool<Dictionary<string, object?>> DictionaryPool,
    PreparedStatementCache? StatementCache,
    ILogger<FeatureDataAccess> Logger,
    IOptions<PerformanceMonitoringOptions>? PerformanceOptions,
    IOptions<LimitsOptions>? LimitsOptions,
    IPerformanceMonitor? PerformanceMonitor,
    string? SchemaName,
    Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.IFeatureChangeOutboxWriter? OutboxRepository = null,
    IFeatureAttachmentCleanup? AttachmentCleanup = null)
{
    public string? FeatureSchemaName { get; init; }

    public ISlowQueryRecorder? SlowQueryRecorder { get; init; }
}

internal sealed partial class FeatureDataAccess : IFeatureDataAccess
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly IGeometryProcessor _geometryProcessor;
    private readonly IFeatureCacheManager _cacheManager;
    private readonly ObjectPool<Dictionary<string, object?>> _dictionaryPool;
    private readonly PreparedStatementCache? _statementCache;
    private readonly CachedPlanHealContext _planHealContext;
    private readonly IPerformanceMonitor? _performanceMonitor;
    private readonly ISlowQueryRecorder? _slowQueryRecorder;
    private readonly ILogger<FeatureDataAccess> _logger;
    private readonly Honua.Db.Postgres.Features.Infrastructure.Events.Outbox.IFeatureChangeOutboxWriter? _outboxRepository;
    private readonly IFeatureAttachmentCleanup? _attachmentCleanup;
    private readonly PendingAttachmentBlobs _pendingAttachmentBlobs;
    private NpgsqlTransaction? _attachmentBlobTransaction;
    private readonly double _slowQueryThresholdMs;
    private readonly int _queryTimeoutSeconds;
    private readonly int _tileTimeoutSeconds;
    private readonly string _tableName;
    private readonly string _grpcEditReceiptTable;

    public FeatureDataAccess(FeatureDataAccessDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);

        _connectionProvider = dependencies.ConnectionProvider ?? throw new ArgumentNullException(nameof(dependencies), "ConnectionProvider is required.");
        _geometryProcessor = dependencies.GeometryProcessor ?? throw new ArgumentNullException(nameof(dependencies), "GeometryProcessor is required.");
        _cacheManager = dependencies.CacheManager ?? throw new ArgumentNullException(nameof(dependencies), "CacheManager is required.");
        _dictionaryPool = dependencies.DictionaryPool ?? throw new ArgumentNullException(nameof(dependencies), "DictionaryPool is required.");
        _statementCache = dependencies.StatementCache;
        _performanceMonitor = dependencies.PerformanceMonitor;
        _slowQueryRecorder = dependencies.SlowQueryRecorder;
        _logger = dependencies.Logger ?? throw new ArgumentNullException(nameof(dependencies), "Logger is required.");
        _planHealContext = new CachedPlanHealContext(_statementCache, _logger);
        _outboxRepository = dependencies.OutboxRepository;
        _attachmentCleanup = dependencies.AttachmentCleanup;
        _pendingAttachmentBlobs = new PendingAttachmentBlobs();
        _slowQueryThresholdMs = (dependencies.PerformanceOptions?.Value.SlowRequestThreshold ?? TimeSpan.FromSeconds(1))
            .TotalMilliseconds;

        var limits = dependencies.LimitsOptions?.Value ?? new LimitsOptions();
        _queryTimeoutSeconds = GetTimeoutSeconds(limits.Query.QueryTimeout, TimeConstants.ThirtySeconds);
        _tileTimeoutSeconds = GetTimeoutSeconds(limits.Tiles.TileTimeout, 10);

        var featureSchema = Infrastructure.PostgresSchemaConfiguration.ResolveFeatureStoreSchema(
            dependencies.FeatureSchemaName ?? dependencies.SchemaName);
        _tableName = Infrastructure.SchemaSearchPath.QualifyTable("features", featureSchema);
        _grpcEditReceiptTable = Infrastructure.SchemaSearchPath.QualifyTable(
            "grpc_apply_edits_receipt",
            dependencies.SchemaName);
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 6120,
            Level = LogLevel.Warning,
            Message = "Slow {QueryType} query for layer {LayerId} (protocol {Protocol}) took {ElapsedMs}ms (rows: {RowCount}).")]
        public static partial void SlowQuery(
            ILogger logger,
            string queryType,
            int layerId,
            long elapsedMs,
            int? rowCount,
            string? protocol);

        [LoggerMessage(
            EventId = 6121,
            Level = LogLevel.Error,
            Message = "ApplyEdits failed for layer {LayerId} with {OperationCount} operations.")]
        public static partial void ApplyEditsFailed(ILogger logger, int layerId, int operationCount, Exception exception);

        [LoggerMessage(
            EventId = 6122,
            Level = LogLevel.Debug,
            Message = "Failed to roll back or release edit savepoint {Savepoint}; preserving original mutation error.")]
        public static partial void SavepointRollbackFailed(ILogger logger, string savepoint, Exception exception);

        [LoggerMessage(
            EventId = 6123,
            Level = LogLevel.Warning,
            Message = "Edit row {Operation} failed for layer {LayerId} object {ObjectId} (SQLSTATE {SqlState}).")]
        public static partial void EditRowOperationFailed(
            ILogger logger,
            string operation,
            int? layerId,
            long? objectId,
            string sqlState,
            Exception exception);

        [LoggerMessage(
            EventId = 6124,
            Level = LogLevel.Debug,
            Message = "Edit row {Operation} rejected for layer {LayerId} object {ObjectId}.")]
        public static partial void EditRowOperationRejected(
            ILogger logger,
            string operation,
            int? layerId,
            long? objectId,
            Exception exception);
    }

    private void LogSlowQuery(string queryType, long elapsedMs, int layerId, int? rowCount)
    {
        if (_slowQueryThresholdMs <= 0 || elapsedMs < _slowQueryThresholdMs)
        {
            return;
        }

        var activity = Activity.Current;
        var protocol = activity?.GetTagItem("honua.protocol")?.ToString();
        Log.SlowQuery(_logger, queryType, layerId, elapsedMs, rowCount, protocol);
        _slowQueryRecorder?.Record(new SlowDatabaseQueryRecord
        {
            RecordedAt = DateTimeOffset.UtcNow,
            EventId = Guid.NewGuid(),
            InstanceId = $"{Environment.MachineName}-{Environment.ProcessId}",
            QueryType = queryType,
            DurationMs = elapsedMs,
            RowCount = rowCount,
            Protocol = protocol,
            Service = activity?.GetTagItem("honua.service.id")?.ToString(),
            LayerIds = [layerId.ToString(CultureInfo.InvariantCulture)],
        });
    }

    private void RecordPerformanceQuery(string queryType, int layerId, long elapsedMs, int recordCount)
    {
        if (_performanceMonitor == null)
        {
            return;
        }

        _performanceMonitor.RecordDatabaseQuery(
            queryType,
            layerId.ToString(CultureInfo.InvariantCulture),
            TimeSpan.FromMilliseconds(elapsedMs),
            recordCount);
    }

    private static int GetTimeoutSeconds(TimeSpan timeout, int fallbackSeconds)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return fallbackSeconds;
        }

        return (int)Math.Ceiling(timeout.TotalSeconds);
    }

    private static void ApplyCommandTimeout(NpgsqlCommand command, int timeoutSeconds)
    {
        if (timeoutSeconds > 0)
        {
            command.CommandTimeout = timeoutSeconds;
        }
    }

    private static NpgsqlCommand CreateSafeCommand(NpgsqlConnection connection, string sql)
    {
        return Infrastructure.PostgresSqlSafety.CreateReadCommand(connection, sql);
    }

    private CachedPlanReadRequest CreateReadRequest(
        NpgsqlConnectionLease lease,
        string sql,
        Action<NpgsqlCommand>? configureParameters)
        => new()
        {
            Connection = lease.Connection,
            Sql = sql,
            ConfigureParameters = configureParameters,
            CommandTimeoutSeconds = _queryTimeoutSeconds,
            Transaction = lease.Transaction,
            Operation = "feature_read"
        };

    private CachedPlanReadRequest CreateSequentialReadRequest(
        NpgsqlConnectionLease lease,
        string sql,
        Action<NpgsqlCommand>? configureParameters)
        => CreateReadRequest(lease, sql, configureParameters) with
        {
            Behavior = CommandBehavior.SequentialAccess | CommandBehavior.SingleResult
        };

    private static CachedPlanReadRequest WithOperation(CachedPlanReadRequest request, string operation)
        => request with
        {
            Operation = operation
        };

    private static Action<NpgsqlCommand> BindLayerWhereParameters(int layerId, IEnumerable<object?> whereParameters)
        => cmd =>
        {
            cmd.Parameters.AddWithValue(layerId);
            foreach (var param in whereParameters)
            {
                cmd.Parameters.AddWithValue(NormalizeParameterValue(param));
            }
        };

    private Task<OwnedNpgsqlDataReader> ExecuteReaderWithPlanHealAsync(
        CachedPlanReadRequest request,
        CancellationToken cancellationToken)
        => PostgresCachedPlanHealer.ExecuteReaderAsync(request, _planHealContext, cancellationToken);

    private Task<object?> ExecuteScalarWithPlanHealAsync(
        CachedPlanReadRequest request,
        CancellationToken cancellationToken)
        => PostgresCachedPlanHealer.ExecuteScalarAsync(request, _planHealContext, cancellationToken);
}
