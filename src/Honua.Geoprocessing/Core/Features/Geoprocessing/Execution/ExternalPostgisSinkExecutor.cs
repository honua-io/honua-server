// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Geoprocessing.Execution;

// Identifiers are checked against a strict pattern before interpolation because DDL cannot parameterize them.
internal sealed partial class ExternalPostgisSinkExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "sink.external-postgis";

    public const string BatchIdPropertyKey = "__pipeline_batch_id";

    private const int DefaultBatchSize = 1000;
    private const string ReceiptsTableName = "__honua_external_postgis_receipts";

    // Options is part of the canonical executor shape (artifact guardrails); the sink
    // result descriptor is tiny so the ceiling is not consulted, but the field keeps the
    // ctor uniform with the rest of the family.
    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly ISecureConnectionResolver? _secureConnectionResolver;
    private readonly ILogger<ExternalPostgisSinkExecutor> _logger;

    [ActivatorUtilitiesConstructor]
    public ExternalPostgisSinkExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        IServiceScopeFactory serviceScopeFactory,
        ILogger<ExternalPostgisSinkExecutor> logger)
    {
        _options = options;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
    }

    internal ExternalPostgisSinkExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ISecureConnectionResolver? secureConnectionResolver = null,
        ILogger<ExternalPostgisSinkExecutor>? logger = null)
    {
        _options = options;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalPostgisSinkExecutor>.Instance;
        _secureConnectionResolver = secureConnectionResolver;
    }

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);
        _ = _options;

        var resolved = GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(resolved, HandledProcessId, StringComparison.Ordinal))
        {
            return JobExecutionResult.Failed(
                $"Process id '{resolved ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(10, "Parsing PostGIS sink inputs", cancellationToken).ConfigureAwait(false);

        var inputs = new StepInputReader(job.Spec.Parameters);
        if (!inputs.TryGetRequired("input", out var inputUri, out var inputError))
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {inputError}");
        }

        // Open the input as a streamed feature sequence so a >50 MiB load lands via
        // batched COPY/insert without materializing the whole collection. Spilled NDJSON
        // streams are unbounded; inline data URIs stay bounded by MaxArtifactBytes.
        // Pass OutputRootDirectory so path-traversal injections in the reference are rejected.
        if (!FeatureStreamArtifact.TryOpenRead(
                inputUri, out var parseError, out var source, _options.CurrentValue.MaxArtifactBytes,
                _options.CurrentValue.OutputRootDirectory, context))
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: 'input' {parseError}");
        }

        string connectionString;
        string schema;
        string table;
        string geometryColumn;
        int targetSrid;
        int batchSize;
        string? idempotencyColumn = null;
        string? idempotencyConstraint = null;
        string? idempotencyKey = null;
        try
        {
            schema = RequireUnreservedSchema(SinkFeatureEncoder.Identifier(inputs.GetOrDefault("schema", "public")));
            table = SinkFeatureEncoder.Identifier(Require(inputs, "table"));
            geometryColumn = SinkFeatureEncoder.Identifier(inputs.GetOrDefault("geometryColumn", "geom"));
            targetSrid = inputs.RequireSrid("targetSrid");
            batchSize = inputs.TryGet("batchSize", out var rawBatch)
                && int.TryParse(rawBatch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0
                ? Math.Clamp(parsed, 1, 50_000)
                : DefaultBatchSize;

            var hasIdempotencyColumn = inputs.TryGet("idempotencyColumn", out var rawIdempotencyColumn);
            var hasIdempotencyConstraint = inputs.TryGet("idempotencyConstraint", out var rawIdempotencyConstraint);
            if (hasIdempotencyColumn != hasIdempotencyConstraint)
            {
                return JobExecutionResult.InvalidInput(
                    $"Invalid {HandledProcessId} inputs: idempotencyColumn and idempotencyConstraint must be supplied together.");
            }

            if (hasIdempotencyColumn)
            {
                idempotencyColumn = SinkFeatureEncoder.Identifier(rawIdempotencyColumn!);
                idempotencyConstraint = SinkFeatureEncoder.Identifier(rawIdempotencyConstraint!);
                idempotencyKey = Require(inputs, "idempotencyKey");
            }
        }
        catch (TransformInputException ex)
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {ex.PublicMessage}");
        }

        using var jobScope = JobSecurityScope.Current is null && job.Audit?.SubmitterSecurityContext is not null
            ? JobSecurityScope.Begin(job.Audit.SubmitterSecurityContext)
            : null;
        var target = await ResolveWritableTargetAsync(inputs, new DatabaseTableName(schema, table), cancellationToken).ConfigureAwait(false);
        if (target.Refusal is not null)
        {
            return target.Refusal;
        }

        connectionString = target.ConnectionString!;
        var endpointFingerprint = ConnectionEndpointFingerprint.TryCompute(connectionString);

        var batchId = inputs.GetOrDefault("batchId", job.OperationId);

        long written = 0;
        long rejected = 0;
        var replayed = false;
        string? dimensionWarning = null;
        try
        {
            await using var connection = target.Connection!;
            // The artifact publication fence cannot roll back rows already committed
            // to an external database. Re-check the durable worker lease before DDL,
            // and again immediately before each transactional batch below, so a
            // resurrected stale attempt cannot create or mutate external output.
            await context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);

            // DDL runs outside the data transaction so schema/table creation is committed
            // even when a subsequent NpgsqlException rolls back the data writes.
            await EnsureTablesAsync(connection, schema, table, geometryColumn, targetSrid, cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(40, "Inserting features", cancellationToken).ConfigureAwait(false);

            await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new List<IFeature>(batchSize);
            try
            {
                var receiptKey = new ReceiptKey(schema, table, batchId);
                await AcquireTransactionLockAsync(tx, $"{schema}.{table}:{batchId}", cancellationToken).ConfigureAwait(false);
                if (await TryReadReceiptAsync(tx, receiptKey, cancellationToken).ConfigureAwait(false) is { } replay)
                {
                    (written, rejected) = replay;
                    replayed = true;
                    await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    var writeContext = new StreamWriteContext
                    {
                        Connection = connection,
                        Transaction = tx,
                        Source = source,
                        Context = context,
                        Schema = schema,
                        Table = table,
                        GeometryColumn = geometryColumn,
                        TargetSrid = targetSrid,
                        ForceDimensionFunction = await ReadForceDimensionFunctionAsync(
                            tx, new DatabaseColumnName(new DatabaseTableName(schema, table), geometryColumn), cancellationToken).ConfigureAwait(false),
                        BatchSize = batchSize,
                        BatchId = batchId,
                        IdempotencyColumn = idempotencyColumn,
                        IdempotencyConstraint = idempotencyConstraint,
                        IdempotencyKey = idempotencyKey,
                        Buffer = buffer,
                        ReceiptKey = receiptKey,
                    };
                    (written, rejected) = await WriteStreamBatchesAsync(writeContext, cancellationToken).ConfigureAwait(false);
                    dimensionWarning = GeometryColumnDimension.DroppedDimensionsWarning(
                        writeContext.ForceDimensionFunction, (writeContext.InputHasZ, writeContext.InputHasM));
                }
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (NpgsqlException ex)
        {
            Log.SinkWriteFailed(_logger, job.OperationId, HandledProcessId, ex);
            // Publish partial progress so operators can use batchId for soft-delete rollback
            // even when the full load did not complete.
            if (written > 0 || rejected > 0)
            {
                try
                {
                    await context.PublishArtifactAsync(
                        SinkResultArtifact.Build(
                            HandledProcessId,
                            ReceiptMembers(schema, table, batchId, written, rejected, endpointFingerprint, committed: false)),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception publishEx) when (publishEx is not OutOfMemoryException)
                {
                    // Log a structured warning so the batchId is not lost even when the
                    // partial-artifact publish fails during failure handling (BH2-018).
                    Log.SinkPartialPublishFailed(_logger, batchId, publishEx);
                }
            }

            return JobExecutionResult.Failed($"{HandledProcessId} write failed: {ex.GetType().Name}.");
        }

        // The transaction has committed. Cancellation may stop later work, but must
        // not suppress this destination receipt or misreport the committed load.
        var receipt = ReceiptMembers(schema, table, batchId, written, rejected, endpointFingerprint, committed: true);
        await context.RecordCommittedEffectAsync(
            SinkResultArtifact.Build(HandledProcessId, replayed ? SinkBatchReplay.MarkReceipt(receipt) : receipt),
            CancellationToken.None).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", CancellationToken.None).ConfigureAwait(false);

        List<string> warnings = replayed ? [SinkBatchReplay.Warning(batchId)] : [];
        if (dimensionWarning is not null)
        {
            warnings.Add(dimensionWarning);
        }

        return JobExecutionResult.Succeeded(warnings) with
        {
            CompletedWithCommittedEffects = true,
        };
    }

    private static (string Name, object Value)[] ReceiptMembers(
        string schema,
        string table,
        string batchId,
        long written,
        long rejected,
        string? endpointFingerprint,
        bool committed)
    {
        var members = new List<(string Name, object Value)>
        {
            ("schema", schema),
            ("table", table),
            ("batchId", batchId),
            (committed ? "committed" : "partial", true),
            ("featuresWritten", written),
            ("featuresRejected", rejected),
        };
        if (endpointFingerprint is not null)
        {
            members.Add(("endpointFingerprint", endpointFingerprint));
        }

        return members.ToArray();
    }

    private sealed record WritableTarget(
        NpgsqlConnection? Connection, string? ConnectionString, JobExecutionResult? Refusal);

    // The ownership check runs on the connection that later writes, so it judges the exact
    // database the rows would reach.
    private async Task<WritableTarget> ResolveWritableTargetAsync(
        StepInputReader inputs, DatabaseTableName table, CancellationToken cancellationToken)
    {
        var resolvedConnection = await ResolveConnectionStringAsync(inputs, cancellationToken).ConfigureAwait(false);
        if (resolvedConnection.Error is not null)
        {
            return new WritableTarget(null, null,
                JobExecutionResult.Failed($"Invalid {HandledProcessId} inputs: {resolvedConnection.Error}"));
        }

        NpgsqlConnection? connection = null;
        try
        {
#pragma warning disable CA2000 // Ownership moves to the returned target; the finally block disposes it otherwise.
            connection = new NpgsqlConnection(resolvedConnection.ConnectionString);
#pragma warning restore CA2000
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (await IsServerOwnedAsync(connection, table, cancellationToken).ConfigureAwait(false))
            {
                return new WritableTarget(null, null, JobExecutionResult.InvalidInput(
                    $"Invalid {HandledProcessId} inputs: '{table.Schema}.{table.Table}' is a server-owned table and cannot be a pipeline output."));
            }

            var writable = new WritableTarget(connection, resolvedConnection.ConnectionString, null);
            connection = null;
            return writable;
        }
        catch (NpgsqlException ex)
        {
            return new WritableTarget(null, null, JobExecutionResult.Failed($"{HandledProcessId} write failed: {ex.GetType().Name}."));
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> IsServerOwnedAsync(
        NpgsqlConnection connection, DatabaseTableName table, CancellationToken cancellationToken)
    {
        if (_serviceScopeFactory is null)
        {
            return false;
        }

        using var scope = _serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IServerOwnedTableCheck>() is { } serverOwnedTables
            && await serverOwnedTables.IsServerOwnedAsync(connection, table, cancellationToken).ConfigureAwait(false);
    }

    private static string RequireUnreservedSchema(string schema)
        => ImportTargetSchemaPolicy.IsReserved(schema, metadataSchemas: null)
            ? throw new TransformInputException($"schema '{schema}' is reserved for the server and cannot be a pipeline output.")
            : schema;

    private async Task<(string? ConnectionString, string? Error)> ResolveConnectionStringAsync(
        StepInputReader inputs,
        CancellationToken cancellationToken)
    {
        if (inputs.TryGet("connectionString", out _))
        {
            return (null, "connectionString is not accepted; use connectionName or connectionId.");
        }

        var hasName = inputs.TryGet("connectionName", out var connectionName);
        var hasId = inputs.TryGet("connectionId", out var connectionIdText);
        if (hasName == hasId)
        {
            return (null, "exactly one of connectionName or connectionId is required.");
        }

        if (_secureConnectionResolver is { } directResolver)
        {
            return await ResolveConnectionStringAsync(
                directResolver,
                hasId,
                connectionName,
                connectionIdText,
                cancellationToken).ConfigureAwait(false);
        }

        if (_serviceScopeFactory is null)
        {
            return (null, "secure connection resolver is not configured.");
        }

        using var scope = _serviceScopeFactory.CreateScope();
        var scopedResolver = scope.ServiceProvider.GetService<ISecureConnectionResolver>();
        if (scopedResolver is null)
        {
            return (null, "secure connection resolver is not configured.");
        }

        var registry = scope.ServiceProvider.GetService<ISecureConnectionRegistry>();
        return await ResolveConnectionStringAsync(
            scopedResolver,
            hasId,
            connectionName,
            connectionIdText,
            cancellationToken,
            registry).ConfigureAwait(false);
    }

    private async Task<(string? ConnectionString, string? Error)> ResolveConnectionStringAsync(
        ISecureConnectionResolver resolver,
        bool hasId,
        string? connectionName,
        string? connectionIdText,
        CancellationToken cancellationToken,
        ISecureConnectionRegistry? registry = null)
    {
        try
        {
            string connectionString;
            if (hasId)
            {
                if (!Guid.TryParse(connectionIdText, out var connectionId))
                {
                    return (null, "connectionId must be a valid GUID.");
                }

                if (registry is not null)
                {
                    var registered = await registry.GetConnectionAsync(connectionId, cancellationToken).ConfigureAwait(false);
                    RemoteSourceExecutor.EnsureConnectionTenantScope(registered);
                }

                connectionString = await resolver.ResolveConnectionStringAsync(
                    connectionId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (registry is not null)
                {
                    var registered = await registry.GetConnectionByNameAsync(connectionName!, cancellationToken).ConfigureAwait(false);
                    RemoteSourceExecutor.EnsureConnectionTenantScope(registered);
                }

                connectionString = await resolver.ResolveConnectionStringAsync(
                    connectionName!,
                    cancellationToken).ConfigureAwait(false);
            }

            return string.IsNullOrWhiteSpace(connectionString)
                ? (null, "secure connection could not be resolved.")
                : (connectionString, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Log the real exception: swallowing it would leave an operator staring at a
            // generic "could not be resolved" job failure with no way to diagnose why
            // (bad credentials, unreachable secret store, etc.).
            var connectionRef = hasId ? $"connectionId={connectionIdText}" : $"connectionName={connectionName}";
            Log.ConnectionResolutionFailed(_logger, connectionRef, ex);
            return (null, "secure connection could not be resolved.");
        }
    }

    private static async Task EnsureTablesAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        string geometryColumn,
        int targetSrid,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            CREATE SCHEMA IF NOT EXISTS "{schema}";
            CREATE TABLE IF NOT EXISTS "{schema}"."{table}" (
                id          BIGSERIAL PRIMARY KEY,
                "{geometryColumn}" geometry,
                attributes  JSONB NOT NULL,
                CHECK (ST_SRID("{geometryColumn}") = {targetSrid.ToString(CultureInfo.InvariantCulture)})
            );
            CREATE TABLE IF NOT EXISTS "{schema}"."{ReceiptsTableName}" (
                table_name         text NOT NULL,
                batch_id           text NOT NULL,
                features_written   bigint NOT NULL,
                features_rejected  bigint NOT NULL,
                committed_at       timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (table_name, batch_id)
            );
            """;

        // CREATE ... IF NOT EXISTS still fails when two sessions create the same object at once,
        // so jobs that write to one schema take turns.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireTransactionLockAsync(transaction, $"{schema}.{ReceiptsTableName}:create", cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private sealed class StreamWriteContext
    {
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required IAsyncEnumerable<IFeature> Source { get; init; }
        public required IJobExecutionContext Context { get; init; }
        public required string Schema { get; init; }
        public required string Table { get; init; }
        public required string GeometryColumn { get; init; }
        public required int TargetSrid { get; init; }
        public string? ForceDimensionFunction { get; init; }
        public required int BatchSize { get; init; }
        public required string BatchId { get; init; }
        public string? IdempotencyColumn { get; init; }
        public string? IdempotencyConstraint { get; init; }
        public string? IdempotencyKey { get; init; }
        public required List<IFeature> Buffer { get; init; }
        public required ReceiptKey ReceiptKey { get; init; }
        public bool InputHasZ { get; set; }
        public bool InputHasM { get; set; }
    }

    private static async Task<(long Written, long Rejected)> WriteStreamBatchesAsync(
        StreamWriteContext write,
        CancellationToken cancellationToken)
    {
        long written = 0;
        long rejected = 0;
        long acceptedOffset = 0;
        await foreach (var feature in write.Source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Geometry is null)
            {
                rejected++;
                continue;
            }

            SinkFeatureEncoder.RequireSourceSrid(feature.Geometry);
            write.Buffer.Add(feature);
            if (write.Buffer.Count >= write.BatchSize)
            {
                written += await FlushBatchAsync(write, acceptedOffset, cancellationToken).ConfigureAwait(false);
                acceptedOffset += write.Buffer.Count;
                write.Buffer.Clear();
            }
        }

        if (write.Buffer.Count > 0)
        {
            written += await FlushBatchAsync(write, acceptedOffset, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await write.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
        await InsertReceiptAsync(
            write.Transaction, new CommitReceipt(write.ReceiptKey, written, rejected), cancellationToken)
            .ConfigureAwait(false);
        await write.Transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return (written, rejected);
    }

    private static async Task<long> FlushBatchAsync(
        StreamWriteContext write,
        long acceptedOffset,
        CancellationToken cancellationToken)
    {
        await write.Context.ThrowIfExecutionLeaseLostAsync(cancellationToken).ConfigureAwait(false);
        return await InsertBatchAsync(write, acceptedOffset, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct ReceiptKey(string Schema, string Table, string BatchId);

    private readonly record struct DatabaseColumnName(DatabaseTableName Table, string Column);

    private readonly record struct CommitReceipt(ReceiptKey Key, long Written, long Rejected);

    private static async Task AcquireTransactionLockAsync(
        NpgsqlTransaction transaction,
        string lockKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@lockKey, 0))",
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("lockKey", lockKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReadForceDimensionFunctionAsync(
        NpgsqlTransaction transaction,
        DatabaseColumnName geometry,
        CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT {GeometryColumnDimension.ForceFunctionSql}
            FROM pg_attribute a
            JOIN pg_type t ON t.oid = a.atttypid
            WHERE a.attrelid = to_regclass(format('%I.%I', @schema, @table)) AND a.attname = @column
            """;

        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", geometry.Table.Schema);
        command.Parameters.AddWithValue("table", geometry.Table.Table);
        command.Parameters.AddWithValue("column", geometry.Column);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task<(long Written, long Rejected)?> TryReadReceiptAsync(
        NpgsqlTransaction transaction,
        ReceiptKey key,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT features_written, features_rejected
            FROM "{key.Schema}"."{ReceiptsTableName}"
            WHERE table_name = @table AND batch_id = @batchId
            """;

        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("table", key.Table);
        command.Parameters.AddWithValue("batchId", key.BatchId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetInt64(0), reader.GetInt64(1))
            : null;
    }

    private static async Task InsertReceiptAsync(
        NpgsqlTransaction transaction,
        CommitReceipt receipt,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO "{receipt.Key.Schema}"."{ReceiptsTableName}" (table_name, batch_id, features_written, features_rejected)
            VALUES (@table, @batchId, @written, @rejected)
            ON CONFLICT (table_name, batch_id) DO NOTHING
            """;

        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("table", receipt.Key.Table);
        command.Parameters.AddWithValue("batchId", receipt.Key.BatchId);
        command.Parameters.AddWithValue("written", receipt.Written);
        command.Parameters.AddWithValue("rejected", receipt.Rejected);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> InsertBatchAsync(
        StreamWriteContext write,
        long acceptedOffset,
        CancellationToken cancellationToken)
    {
        var features = write.Buffer;
        var wkbs = new byte[features.Count][];
        var srids = new int[features.Count];
        var attributes = new string[features.Count];
        var idempotencyKeys = write.IdempotencyColumn is null ? null : new string[features.Count];

        // Reuse a single buffer + Utf8JsonWriter across the whole batch instead of
        // allocating a fresh MemoryStream/Utf8JsonWriter per feature: Reset()/Clear()
        // let each iteration reuse the same backing buffer (growing it only if a
        // feature's attributes exceed the current capacity).
        var bufferWriter = new ArrayBufferWriter<byte>(256);
        using var jsonWriter = new Utf8JsonWriter(bufferWriter);
        for (var i = 0; i < features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            wkbs[i] = SinkFeatureEncoder.WriteWkb(features[i].Geometry!);
            if (GeometryColumnDimension.ReadOrdinateMask(wkbs[i]) is { } mask)
            {
                write.InputHasZ |= mask.HasZ;
                write.InputHasM |= mask.HasM;
            }
            srids[i] = features[i].Geometry!.SRID;
            attributes[i] = BuildAttributesJson(jsonWriter, bufferWriter, features[i], write.BatchId);
            if (idempotencyKeys is not null)
            {
                idempotencyKeys[i] = $"{write.IdempotencyKey}:{(acceptedOffset + i).ToString(CultureInfo.InvariantCulture)}";
            }
        }

        var idempotencyInsertColumn = write.IdempotencyColumn is null ? string.Empty : $", \"{write.IdempotencyColumn}\"";
        var idempotencySelectColumn = write.IdempotencyColumn is null ? string.Empty : ", payload.idempotencyKey";
        var idempotencyConflict = write.IdempotencyConstraint is null
            ? string.Empty
            : $"ON CONFLICT ON CONSTRAINT \"{write.IdempotencyConstraint}\" DO NOTHING";
        var geometry = GeometryColumnDimension.Conform(
            $"ST_Transform(ST_SetSRID(ST_GeomFromWKB(payload.wkb), payload.srid), {write.TargetSrid.ToString(CultureInfo.InvariantCulture)})",
            write.ForceDimensionFunction);
        var sql = $"""
            INSERT INTO "{write.Schema}"."{write.Table}" ("{write.GeometryColumn}", attributes{idempotencyInsertColumn})
            SELECT {geometry},
                   payload.attributes{idempotencySelectColumn}
            FROM unnest(@wkbs, @srids, @attributes{(idempotencyKeys is null ? string.Empty : ", @idempotencyKeys")})
                AS payload(wkb, srid, attributes{(idempotencyKeys is null ? string.Empty : ", idempotencyKey")})
            {idempotencyConflict}
            """;

        await using var command = new NpgsqlCommand(sql, write.Connection, write.Transaction);
        command.Parameters.Add("wkbs", NpgsqlDbType.Array | NpgsqlDbType.Bytea).Value = wkbs;
        command.Parameters.Add("srids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = srids;
        command.Parameters.Add("attributes", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = attributes;
        if (idempotencyKeys is not null)
        {
            command.Parameters.Add("idempotencyKeys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = idempotencyKeys;
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildAttributesJson(
        Utf8JsonWriter writer,
        ArrayBufferWriter<byte> bufferWriter,
        IFeature feature,
        string batchId)
    {
        bufferWriter.Clear();
        writer.Reset();

        writer.WriteStartObject();

        if (feature.Attributes is { } table)
        {
            var names = table.GetNames();
            var values = table.GetValues();
            for (var i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], BatchIdPropertyKey, StringComparison.Ordinal))
                {
                    continue;
                }

                SinkFeatureEncoder.WriteAttributeWithNullNonFinite(writer, names[i], values[i]);
            }
        }

        // Write the system batch marker last and skip any user-supplied key with the same
        // name so untrusted attributes can never forge or erase batch isolation in JSONB.
        writer.WriteString(BatchIdPropertyKey, batchId);
        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(bufferWriter.WrittenSpan);
    }

    private static string Require(StepInputReader inputs, string key)
    {
        if (inputs.TryGet(key, out var value))
        {
            return value!;
        }

        throw new TransformInputException($"requires a '{key}' option.");
    }

    private static partial class Log
    {
        [LoggerMessage(9260, LogLevel.Error,
            "Sink executor failed job {OperationId} during {ProcessId} write")]
        public static partial void SinkWriteFailed(
            ILogger logger, string operationId, string processId, Exception exception);

        [LoggerMessage(9261, LogLevel.Warning,
            "Sink executor could not resolve the secure connection ({ConnectionRef})")]
        public static partial void ConnectionResolutionFailed(
            ILogger logger, string connectionRef, Exception exception);

        [LoggerMessage(9262, LogLevel.Warning,
            "Sink executor could not publish the partial-write artifact for batch {BatchId}; " +
            "the operator may need to manually roll back via this batchId")]
        public static partial void SinkPartialPublishFailed(
            ILogger logger, string batchId, Exception exception);
    }
}
