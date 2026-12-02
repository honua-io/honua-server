// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Transactions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Infrastructure.Caching;

internal sealed record CachedPlanReadRequest(
    NpgsqlConnection Connection,
    string Sql,
    Action<NpgsqlCommand>? ConfigureParameters = null,
    int CommandTimeoutSeconds = 0,
    CommandBehavior Behavior = CommandBehavior.Default,
    NpgsqlTransaction? Transaction = null,
    string Operation = "read");

internal sealed record CachedPlanHealContext(
    PreparedStatementCache? StatementCache,
    ILogger Logger,
    Action<NpgsqlConnection>? UnprepareConnection = null);

internal sealed class OwnedNpgsqlDataReader(NpgsqlCommand command, NpgsqlDataReader reader)
    : IAsyncDisposable, IDisposable
{
    public NpgsqlDataReader Reader => reader;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        try
        {
            reader.Dispose();
        }
        finally
        {
            command.Dispose();
        }
    }
}

internal static class PostgresCachedPlanHealer
{
    internal const string MeterName = "Honua";
    internal const string HealCounterName = "honua_db_cached_plan_heals_total";

    private static readonly Meter Meter = new(MeterName);

    // Omitting unit keeps the Prometheus series name identical to HealCounterName.
    private static readonly Counter<long> PlanInvalidationHealsCounter = Meter.CreateCounter<long>(
        HealCounterName,
        unit: null,
        description: "Total PostgreSQL 0A000 cached-plan invalidation auto-heal recoveries.");

    internal static bool IsCachedPlanInvalidation(PostgresException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (!string.Equals(exception.SqlState, PostgresErrorCodes.FeatureNotSupported, StringComparison.Ordinal))
        {
            return false;
        }

        // Top-level cached-plan revalidation fails before executor startup with empty Where
        // and InternalQuery. Never replay nested PL/pgSQL or internal-query errors.
        if (!string.IsNullOrEmpty(exception.Where) || !string.IsNullOrEmpty(exception.InternalQuery))
        {
            return false;
        }

        if (IsPlanCacheRoutine(exception.Routine))
        {
            return string.IsNullOrEmpty(exception.File) ||
                   string.Equals(exception.File, "plancache.c", StringComparison.Ordinal);
        }

        return string.IsNullOrEmpty(exception.Routine) &&
               exception.MessageText.Contains("cached plan", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CanHeal(
        CachedPlanReadRequest request,
        PostgresException exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return !cancellationToken.IsCancellationRequested &&
               request.Transaction is null &&
               Transaction.Current is null &&
               request.Connection.State == ConnectionState.Open &&
               IsCachedPlanInvalidation(exception);
    }

    internal static void HealConnection(
        NpgsqlConnection connection,
        CachedPlanHealContext context,
        string operation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(context);

        context.StatementCache?.ClearConnectionCache(connection);
        context.StatementCache?.RecordPlanInvalidationHeal();

        var unprepare = context.UnprepareConnection ?? DefaultUnprepareConnection;
        unprepare(connection);

        PreparedStatementCacheLog.CachedPlanInvalidationHealed(
            context.Logger,
            GetConnectionId(connection),
            operation);
    }

    internal static void RecordHealOutcome(string operation, string outcome)
    {
        var tags = new TagList
        {
            { "operation", operation },
            { "outcome", outcome }
        };
        PlanInvalidationHealsCounter.Add(1, tags);
    }

    internal static async Task<OwnedNpgsqlDataReader> ExecuteReaderAsync(
        CachedPlanReadRequest request,
        CachedPlanHealContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        NpgsqlCommand? command = await CreateInitialCommandAsync(request, context, cancellationToken).ConfigureAwait(false);
        try
        {
            var reader = await command.ExecuteReaderAsync(request.Behavior, cancellationToken).ConfigureAwait(false);
            var ownedCommand = command;
            command = null;
            return new OwnedNpgsqlDataReader(ownedCommand, reader);
        }
        catch (PostgresException ex) when (CanHeal(request, ex, cancellationToken))
        {
            await command.DisposeAsync().ConfigureAwait(false);
            command = null;
            return await HealAndRetryReaderAsync(request, context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (command is not null)
            {
                await command.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task<object?> ExecuteScalarAsync(
        CachedPlanReadRequest request,
        CachedPlanHealContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        await using (var command = await CreateInitialCommandAsync(request, context, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (CanHeal(request, ex, cancellationToken))
            {
                // Fall through to heal and single bounded retry after disposing the failed command.
            }
        }

        return await HealAndRetryScalarAsync(request, context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OwnedNpgsqlDataReader> HealAndRetryReaderAsync(
        CachedPlanReadRequest request,
        CachedPlanHealContext context,
        CancellationToken cancellationToken)
    {
        HealConnection(request.Connection, context, request.Operation);
        NpgsqlCommand? retryCommand = CreateUnpreparedCommand(request);
        try
        {
            var retryReader = await retryCommand.ExecuteReaderAsync(request.Behavior, cancellationToken).ConfigureAwait(false);
            RecordHealOutcome(request.Operation, "healed");
            var ownedCommand = retryCommand;
            retryCommand = null;
            return new OwnedNpgsqlDataReader(ownedCommand, retryReader);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordHealOutcome(request.Operation, "retry_failed");
            PreparedStatementCacheLog.CachedPlanInvalidationRetryFailed(
                context.Logger,
                GetConnectionId(request.Connection),
                request.Operation,
                ex);
            throw;
        }
        finally
        {
            if (retryCommand is not null)
            {
                await retryCommand.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<object?> HealAndRetryScalarAsync(
        CachedPlanReadRequest request,
        CachedPlanHealContext context,
        CancellationToken cancellationToken)
    {
        HealConnection(request.Connection, context, request.Operation);
        await using var retryCommand = CreateUnpreparedCommand(request);
        try
        {
            var result = await retryCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            RecordHealOutcome(request.Operation, "healed");
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordHealOutcome(request.Operation, "retry_failed");
            PreparedStatementCacheLog.CachedPlanInvalidationRetryFailed(
                context.Logger,
                GetConnectionId(request.Connection),
                request.Operation,
                ex);
            throw;
        }
    }

    private static async Task<NpgsqlCommand> CreateInitialCommandAsync(
        CachedPlanReadRequest request,
        CachedPlanHealContext context,
        CancellationToken cancellationToken)
    {
        if (context.StatementCache is not null)
        {
            var prepared = await context.StatementCache.GetOrCreatePreparedCommandAsync(
                request.Connection,
                request.Sql,
                request.ConfigureParameters,
                cancellationToken).ConfigureAwait(false);

            if (prepared is not null)
            {
                ApplyCommandSettings(prepared, request);
                return prepared;
            }
        }

        return CreateUnpreparedCommand(request);
    }

    private static NpgsqlCommand CreateUnpreparedCommand(CachedPlanReadRequest request)
    {
        var command = PostgresSqlSafety.CreateReadCommand(request.Connection, request.Sql);
        request.ConfigureParameters?.Invoke(command);
        ApplyCommandSettings(command, request);
        return command;
    }

    private static void ApplyCommandSettings(NpgsqlCommand command, CachedPlanReadRequest request)
    {
        if (request.Transaction is not null)
        {
            command.Transaction = request.Transaction;
        }

        if (request.CommandTimeoutSeconds > 0)
        {
            command.CommandTimeout = request.CommandTimeoutSeconds;
        }
    }

    private static bool IsPlanCacheRoutine(string? routine)
        => string.Equals(routine, "RevalidateCachedQuery", StringComparison.Ordinal) ||
           string.Equals(routine, "RevalidateCachedPlan", StringComparison.Ordinal);

    private static void DefaultUnprepareConnection(NpgsqlConnection connection)
        => connection.UnprepareAll();

    private static int GetConnectionId(NpgsqlConnection connection)
    {
        try
        {
            return connection.ProcessID;
        }
        catch (InvalidOperationException)
        {
            return RuntimeHelpers.GetHashCode(connection);
        }
    }
}
