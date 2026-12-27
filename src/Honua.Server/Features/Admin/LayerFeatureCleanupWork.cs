// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.Services;

namespace Honua.Server.Features.Admin;

internal sealed class LayerFeatureCleanupJobExecutor(
    IServiceScopeFactory scopeFactory,
    ILogger<LayerFeatureCleanupJobExecutor> logger) : IJobExecutor
{
    public ExecutionJobKind Kind => ExecutionJobKind.LayerFeatureCleanup;

    public Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);
        var payload = LayerFeatureCleanupJobPayload.ParseOrNull(job.Spec.Parameters);
        if (payload is null)
        {
            return Task.FromResult(JobExecutionResult.Failed("Invalid layer feature cleanup job payload.") with
            {
                IsRetryable = false
            });
        }

        var runtime = new LayerFeatureCleanupRuntime(scopeFactory, logger);
        return LayerFeatureCleanupWork.ExecuteAsync(runtime, new(payload, context), cancellationToken);
    }
}

internal readonly record struct LayerFeatureCleanupRuntime(IServiceScopeFactory ScopeFactory, ILogger Logger);

internal readonly record struct LayerFeatureCleanupExecution(
    LayerFeatureCleanupJobPayload Payload,
    IJobExecutionContext? Context);

internal static partial class LayerFeatureCleanupWork
{
    internal static async Task<bool> RunInProcessAsync(
        LayerFeatureCleanupRuntime runtime,
        LayerFeatureCleanupJobPayload payload,
        CancellationToken stoppingToken)
    {
        try
        {
            var result = await ExecuteAsync(runtime, new(payload, null), stoppingToken).ConfigureAwait(false);
            return result.Status == ExecutionJobStatus.Succeeded;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown interrupts in-process fallback cleanly.
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.CleanupFailed(runtime.Logger, payload.LayerIds.Length, ex);
            return false;
        }
    }

    internal static async Task<JobExecutionResult> ExecuteAsync(
        LayerFeatureCleanupRuntime runtime,
        LayerFeatureCleanupExecution execution,
        CancellationToken cancellationToken)
    {
        var payload = execution.Payload;
        await using var scope = runtime.ScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        ApplyTenantAndSchema(services, payload);
        var connectionString = await ResolveConnectionStringAsync(services, cancellationToken)
            .ConfigureAwait(false);
        var publishing = services.GetRequiredService<ILayerPublishingService>();
        var (totalDeleted, batchNumber) = await DeleteAllBatchesAsync(
            publishing, new CleanupBatchRun(connectionString, execution), cancellationToken).ConfigureAwait(false);
        Log.CleanupCompleted(runtime.Logger, payload.LayerIds.Length, totalDeleted, batchNumber);
        return JobExecutionResult.Succeeded();
    }

    private static void ApplyTenantAndSchema(IServiceProvider services, LayerFeatureCleanupJobPayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.TenantId))
        {
            services.GetService<RequestTenantContext>()?.Set(payload.TenantId, TenantContextSource.Header);
        }

        if (services.GetService<ISchemaContext>() is SchemaContext schema && !string.IsNullOrWhiteSpace(payload.CurrentSchema))
        {
            schema.CurrentSchema = payload.CurrentSchema;
        }
    }

    private static async Task<string> ResolveConnectionStringAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var serverConnection = await ManagedImportConnection
            .ResolveCurrentConnectionStringAsync(services, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(serverConnection))
        {
            return serverConnection;
        }

        if (services.GetService<IAdoNetDatabaseConnectionProvider>() is { } provider
            && provider.GetConnectionString() is { } providerConnection
            && !string.IsNullOrWhiteSpace(providerConnection))
        {
            return providerConnection;
        }

        throw new InvalidOperationException(
            "The server feature-store connection is not configured for background feature cleanup.");
    }

    private readonly record struct CleanupBatchRun(string ConnectionString, LayerFeatureCleanupExecution Execution);

    private static async Task<(long TotalDeleted, int BatchNumber)> DeleteAllBatchesAsync(
        ILayerPublishingService publishing,
        CleanupBatchRun run,
        CancellationToken cancellationToken)
    {
        var payload = run.Execution.Payload;
        long totalDeleted = 0;
        var batchNumber = 0;
        var batchRequest = new FeatureCleanupBatchRequest(payload.LayerIds, payload.BatchSize);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deleted = await publishing.DeleteOrphanedFeatureRowsBatchAsync(
                run.ConnectionString, batchRequest, cancellationToken).ConfigureAwait(false);
            totalDeleted += deleted;
            batchNumber++;
            if (run.Execution.Context is { } context)
            {
                await context.ReportProgressAsync(
                    deleted < payload.BatchSize ? 100d : null,
                    FormattableString.Invariant($"Deleted {totalDeleted} feature rows ({batchNumber} batch(es))"),
                    cancellationToken).ConfigureAwait(false);
            }

            if (deleted < payload.BatchSize)
            {
                return (totalDeleted, batchNumber);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9669, Level = LogLevel.Information, Message = "Completed background feature cleanup for {LayerCount} layer(s): deleted {DeletedRows} rows in {BatchCount} batch(es)")]
        public static partial void CleanupCompleted(ILogger logger, int layerCount, long deletedRows, int batchCount);

        [LoggerMessage(EventId = 9670, Level = LogLevel.Error, Message = "Background feature cleanup failed for {LayerCount} layer(s)")]
        public static partial void CleanupFailed(ILogger logger, int layerCount, Exception exception);
    }
}
