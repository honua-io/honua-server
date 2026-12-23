// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Import.TileCachePackage;
using Honua.Infrastructure.Progress;
using Honua.Migration;
using Honua.Server.Features.Admin.Exports;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    private static IReadOnlyList<string> MergeRetainedArtifacts(
        IReadOnlyList<string> retainedArtifacts,
        IReadOnlyList<string> committedEffects)
        => committedEffects.Count == 0
            ? retainedArtifacts
            : retainedArtifacts.Concat(committedEffects).Distinct(StringComparer.Ordinal).ToArray();

    private async Task<RetryGuardEvaluation> EvaluateRetryEligibilityAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var exportBlocked = await ExportUnpublishGuard
            .TryGetRetryBlockedMessageAsync(serviceProvider, job, cancellationToken)
            .ConfigureAwait(false);
        if (exportBlocked is not null)
        {
            return RetryGuardEvaluation.Deny(exportBlocked);
        }

        var importBlocked = await TryGetImportRetryBlockAsync(job, cancellationToken).ConfigureAwait(false);
        return importBlocked is not null
            ? RetryGuardEvaluation.Deny(importBlocked.Message)
            : EvaluateRetryGuards(job);
    }

    private enum ImportRetryBlockKind
    {
        Conflict,
        Unavailable,
    }

    private sealed record ImportRetryBlock(string Message, ImportRetryBlockKind Kind);

    private async Task EnsureImportRetryAllowedAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        var blocked = await TryGetImportRetryBlockAsync(job, cancellationToken).ConfigureAwait(false);
        if (blocked is null)
        {
            return;
        }

        throw blocked.Kind == ImportRetryBlockKind.Unavailable
            ? new ConsoleJobServiceUnavailableException(blocked.Message)
            : new ConsoleJobConflictException(blocked.Message);
    }

    private Task<ImportRetryBlock?> TryGetImportRetryBlockAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
        => job.Spec.Kind switch
        {
            ExecutionJobKind.GeoservicesImport => TryGetGeoservicesImportRetryBlockAsync(job, cancellationToken),
            ExecutionJobKind.TileCachePackageImport => TryGetTilePackageImportRetryBlockAsync(job, cancellationToken),
            _ => Task.FromResult<ImportRetryBlock?>(null),
        };

    private async Task<ImportRetryBlock?> TryGetGeoservicesImportRetryBlockAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        const string committedMessage = "This import already committed data; start a new import instead.";
        if (job.CommittedEffectReferences.Count > 0)
        {
            return new ImportRetryBlock(committedMessage, ImportRetryBlockKind.Conflict);
        }

        if (serviceProvider.GetService<IUniversalProgressStore>() is { } progressStore)
        {
            try
            {
                var progress = await progressStore
                    .GetProgressAsync<GeoservicesImportProgress>(job.OperationId, cancellationToken)
                    .ConfigureAwait(false);
                if (progress?.DataCommitted == true)
                {
                    return new ImportRetryBlock(committedMessage, ImportRetryBlockKind.Conflict);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ImportRetryCheckFailed(logger, job.OperationId, ex);
                return new ImportRetryBlock(
                    "Could not verify whether this import committed data because progress storage is unavailable.",
                    ImportRetryBlockKind.Unavailable);
            }
        }

        return null;
    }

    private async Task<ImportRetryBlock?> TryGetTilePackageImportRetryBlockAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var request = TryReadTilePackageRequest(job);
        if (request is null || string.IsNullOrWhiteSpace(request.PackageFileId))
        {
            return new ImportRetryBlock(
                "The staged tile-cache package request is missing or unreadable.",
                ImportRetryBlockKind.Conflict);
        }

        if (serviceProvider.GetService<ICloudFileStorage>() is not { } storage)
        {
            return new ImportRetryBlock(
                "File storage is unavailable; cannot verify the staged tile-cache package.",
                ImportRetryBlockKind.Unavailable);
        }

        try
        {
            return await storage.ExistsAsync(request.PackageFileId, cancellationToken).ConfigureAwait(false)
                ? null
                : new ImportRetryBlock(
                    "The staged tile-cache package is no longer available. Upload the package again to retry.",
                    ImportRetryBlockKind.Conflict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ImportRetryCheckFailed(logger, job.OperationId, ex);
            return new ImportRetryBlock(
                "Could not verify the staged tile-cache package because file storage is unavailable.",
                ImportRetryBlockKind.Unavailable);
        }
    }

    [LoggerMessage(117011, LogLevel.Warning, "Import retry eligibility check failed for job {JobId}")]
    private static partial void ImportRetryCheckFailed(ILogger logger, string jobId, Exception exception);

    private static TileCachePackageImportJobRequest? TryReadTilePackageRequest(ExecutionJobRecord job)
    {
        if (!job.Spec.Parameters.TryGetValue(
                ImportExecutionJobQueue<TileCachePackageImportJobRequest, TileOperationProgress>.RequestParameter,
                out var json)
            || string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, TileCachePackageJsonContext.Default.TileCachePackageImportJobRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record DiagnosticRetryRequest(ExecutionJobRecord Job, RetryDispatch Dispatch);

    private async Task<(bool Allowed, string? DisabledReason)> ResolveDiagnosticRetryOutcomeAsync(
        DiagnosticRetryRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Dispatch.IsAllowed)
        {
            return (false, ResolveRetryDisabledReason(canExecute: true, request.Dispatch.DisabledReason));
        }

        var eligibility = await EvaluateRetryEligibilityAsync(request.Job, cancellationToken).ConfigureAwait(false);
        return eligibility.IsAllowed
            ? (true, null)
            : (false, eligibility.RefusalReason ?? "not retryable");
    }

    private RetryGuardEvaluation EvaluateRetryGuards(ExecutionJobRecord job)
    {
        IReadOnlyList<string> retainedArtifacts = Array.Empty<string>();
        foreach (var guard in serviceProvider.GetServices<IExecutionJobRetryGuard>())
        {
            var decision = guard.EvaluateRetry(job);
            if (decision is null)
            {
                continue;
            }

            if (!decision.Allowed)
            {
                return RetryGuardEvaluation.Deny(
                    decision.RefusalReason ?? "The durable resource budget does not permit another attempt.");
            }

            if (decision.ArtifactReferences.Count > 0)
            {
                retainedArtifacts = retainedArtifacts
                    .Concat(decision.ArtifactReferences)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
        }

        return RetryGuardEvaluation.Allow(retainedArtifacts);
    }

    private static ConsoleJobActionDescriptor BuildRetryActionDescriptor(
        RetryDispatch retryDispatch,
        RetryActionContext actionContext)
    {
        var retryGuard = actionContext.Eligibility;
        var allowed = actionContext.CanExecute && retryDispatch.IsAllowed && retryGuard.IsAllowed;
        return new ConsoleJobActionDescriptor
        {
            Name = "retry",
            Method = "POST",
            Href = actionContext.RetryHref,
            Allowed = allowed,
            DisabledReason = allowed
                ? null
                : !actionContext.CanExecute
                    ? "execute permission required"
                    : !retryDispatch.IsAllowed
                        ? ResolveRetryDisabledReason(actionContext.CanExecute, retryDispatch.DisabledReason)
                        : retryGuard.RefusalReason ?? "not retryable",
            RequiresApproval = actionContext.RequiresApproval
        };
    }

    private readonly record struct RetryActionContext
    {
        public required bool CanExecute { get; init; }

        public required string RetryHref { get; init; }

        public required bool RequiresApproval { get; init; }

        public required RetryGuardEvaluation Eligibility { get; init; }
    }

    private readonly record struct RetryGuardEvaluation
    {
        private RetryGuardEvaluation(string? refusalReason, IReadOnlyList<string> retainedArtifacts)
        {
            RefusalReason = refusalReason;
            RetainedArtifacts = retainedArtifacts;
        }

        public bool IsAllowed => RefusalReason is null;

        public string? RefusalReason { get; }

        public IReadOnlyList<string> RetainedArtifacts { get; }

        public static RetryGuardEvaluation Allow(IReadOnlyList<string> retainedArtifacts)
            => new(null, retainedArtifacts);

        public static RetryGuardEvaluation Deny(string refusalReason)
            => new(refusalReason, Array.Empty<string>());
    }
}
