// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Diagnostics;
using Honua.Server.Features.Console;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    public async Task<ConsoleJobDiagnosticBundleExportResult?> ExportDiagnosticBundleAsync(
        HttpContext context,
        ConsoleJobDiagnosticBundleExportParams export,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(export);

        var mode = ResolveExportMode(export.Request);
        var job = await GetAuthorizedJobAsync(context.User, export.JobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return null;
        }

        var actor = ConsolePrincipal.ResolveActorId(context.User);
        var inputExport = mode == DiagnosticInputExportMode.IncludeBytes
            ? await AuthorizeInputExportAsync(context, new(job, export.Request.InputIds!, actor), cancellationToken)
                .ConfigureAwait(false)
            : null;

        var projection = await LoadDiagnosticsForBundleAsync(context, export.JobId, cancellationToken)
            .ConfigureAwait(false);
        return projection is null
            ? null
            : BuildExportResult(projection, new BundleBuildState
            {
                Job = job,
                Request = export.Request,
                Actor = actor,
                InputExport = inputExport,
                Mode = mode,
            });
    }

    private Task<ConsoleJobDiagnostics?> LoadDiagnosticsForBundleAsync(
        HttpContext context,
        string jobId,
        CancellationToken cancellationToken)
        => GetDiagnosticsAsync(
            context.User,
            context.Request.PathBase.Value ?? string.Empty,
            jobId,
            MaxDiagnosticEventLimit,
            eventCursor: null,
            cancellationToken);

    private ConsoleJobDiagnosticBundleExportResult BuildExportResult(
        ConsoleJobDiagnostics projection,
        BundleBuildState state)
    {
        var options = new GpDiagnosticBundleExportOptions
        {
            BundleJson = state.Request.BundleJson,
            ContentClassification = state.Request.ContentClassification,
            RedactionAcknowledged = state.Request.RedactionAcknowledged,
            ShareWithSupport = state.Request.ShareWithSupport,
            GrantedBy = state.Actor,
            InputExport = state.InputExport,
            Inputs = ConsoleJobDiagnosticInputExtractor.Extract(state.Job, projection, state.Mode),
        };

        var bundleJson = GpDiagnosticBundleExporter.Export(projection, options).ToJson();
        var parsed = GpDiagnosticBundleDocument.Parse(bundleJson);
        var includedCount = parsed.Evidence?.InputExport?.Included.Count(static item => item.ContentIncluded) ?? 0;
        DiagnosticBundleExported(
            logger,
            state.Job.OperationId,
            state.Mode == DiagnosticInputExportMode.IncludeBytes,
            includedCount,
            state.InputExport?.AuthorizedBy ?? "metadata-only");

        return new ConsoleJobDiagnosticBundleExportResult
        {
            BundleJson = bundleJson,
            CorrelationId = projection.CorrelationId,
            InputDataIncluded = parsed.Evidence?.InputDataIncluded ?? false,
            IncludedInputCount = includedCount,
        };
    }

    private static DiagnosticInputExportMode ResolveExportMode(ConsoleJobDiagnosticBundleRequest request)
    {
        if (request.IncludeInputData is not bool includeInputData)
        {
            throw new ArgumentException("includeInputData must be explicitly set to true or false.");
        }

        if (!includeInputData)
        {
            return request.InputIds is { Length: > 0 }
                ? throw new ArgumentException("inputIds cannot be provided when includeInputData is false.")
                : DiagnosticInputExportMode.MetadataOnly;
        }

        if (request.InputIds is null
            || request.InputIds.Length == 0
            || request.InputIds.Any(static id => string.IsNullOrWhiteSpace(id)))
        {
            throw new ArgumentException("inputIds must contain at least one non-empty input id when includeInputData is true.");
        }

        return DiagnosticInputExportMode.IncludeBytes;
    }

    private async Task<GpDiagnosticInputExportRequest> AuthorizeInputExportAsync(
        HttpContext context,
        InputExportAuthTarget target,
        CancellationToken cancellationToken)
    {
        await EnsureExecuteAllowedAsync(context.User, target.Job.OperationId, cancellationToken)
            .ConfigureAwait(false);

        var approval = approvalGate.EvaluateApproval(
            context,
            OperatorResourceType.Job,
            OperatorOperation.Execute,
            target.Job.OperationId);
        if (approval is not null)
        {
            throw new ConsoleJobApprovalRequiredException(approval);
        }

        var authorizedBy = RequireAttributableActor(target.Job.OperationId, target.Actor);
        return new GpDiagnosticInputExportRequest
        {
            IncludeInputData = true,
            AuthorizedBy = authorizedBy,
            AuthorizedAt = timeProvider.GetUtcNow(),
            InputIds = target.InputIds.Select(static id => id.Trim()).ToArray(),
        };
    }

    private async Task EnsureExecuteAllowedAsync(
        System.Security.Claims.ClaimsPrincipal user,
        string jobId,
        CancellationToken cancellationToken)
    {
        var decision = await approvalGate.CheckAuthorizationAsync(
            user,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Job,
                Operation = OperatorOperation.Execute,
                ResourceId = jobId,
            },
            cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            DiagnosticBundleExportDenied(logger, jobId, "execute_permission_required");
            throw new GpDiagnosticExportUnauthorizedException(
                "Input data export requires execute permission for this job.");
        }
    }

    private string RequireAttributableActor(string jobId, string? actor)
    {
        var redactedActor = GpDiagnosticRedactor.RedactIdentity(actor);
        if (string.IsNullOrWhiteSpace(actor)
            || redactedActor is null
            || !string.Equals(redactedActor, actor.Trim(), StringComparison.Ordinal))
        {
            DiagnosticBundleExportDenied(logger, jobId, "missing_operator_identity");
            throw new GpDiagnosticExportUnauthorizedException(
                "Input data export requires an attributable operator identity.");
        }

        return redactedActor;
    }

    private readonly record struct InputExportAuthTarget(
        ExecutionJobRecord Job,
        string[] InputIds,
        string? Actor);

    private readonly record struct BundleBuildState
    {
        public required ExecutionJobRecord Job { get; init; }
        public required ConsoleJobDiagnosticBundleRequest Request { get; init; }
        public string? Actor { get; init; }
        public GpDiagnosticInputExportRequest? InputExport { get; init; }
        public required DiagnosticInputExportMode Mode { get; init; }
    }

    [LoggerMessage(117008, LogLevel.Information, "Exported GP diagnostic bundle for job {JobId}; includeInputData={IncludeInputData}, includedInputCount={IncludedInputCount}, authorizedBy={AuthorizedBy}")]
    private static partial void DiagnosticBundleExported(
        ILogger logger,
        string jobId,
        bool includeInputData,
        int includedInputCount,
        string authorizedBy);

    [LoggerMessage(117009, LogLevel.Warning, "Denied GP diagnostic bundle input export for job {JobId}; reason={Reason}")]
    private static partial void DiagnosticBundleExportDenied(
        ILogger logger,
        string jobId,
        string reason);
}
