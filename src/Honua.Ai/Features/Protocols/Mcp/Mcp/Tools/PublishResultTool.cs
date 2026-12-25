// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class PublishResultTool : IMcpApprovedReplayTool
{
    public const string ToolName = "honua_publish_result";

    public const string PublishOperationId = PublishServiceTool.PublishOperationId;

    private static class MetadataKeys
    {
        public const string ConnectionId = "connectionId";
        public const string Schema = "schema";
        public const string Table = "table";
        public const string ConnectionEndpointFingerprint =
            Honua.Core.Features.Admin.Domain.ConnectionEndpointFingerprint.MetadataKey;
        public const string GeometryColumn = "geometryColumn";
        public const string GeometryType = "geometryType";
        public const string Srid = "srid";
        public const string PrimaryKey = "primaryKey";
    }

    private const string DeploymentTargetKind = "deployment";
    private const string VisibilityArgument = "visibility";
    private const string PublicVisibility = "public";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<PublishResultTool> _logger;

    public PublishResultTool(IGeoprocessingJobService jobService, ILogger<PublishResultTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport, ReplayedOperation.ServicePublish];

    public string? SourceJobId(JsonElement arguments) => McpApprovedToolCall.StringArgument(arguments, "sourceId");

    public McpProposalDescription DescribeProposal(JsonElement arguments)
    {
        var layer = McpApprovedToolCall.StringArgument(arguments, "layerName") is { } layerName
            ? $"layer {ApprovalSummaryText.Quote(layerName)}"
            : "a layer named after the result";
        var service = ApprovalSummaryText.Quote(McpApprovedToolCall.StringArgument(arguments, "serviceName") ?? "default");
        return new(OperationClass.ServicePublish,
            $"Publish the result of job {ApprovalSummaryText.Quote(SourceJobId(arguments))} as {layer} in service {service}. Reading the layer requires sign-in.");
    }

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ProposesChange;

    public bool ResumesDirectCalls => true;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Publish result",
        Description =
            "Promote a completed analysis job's result artifact into a hosted, queryable/renderable layer. "
            + "Set sourceId to a terminal honua_execute_plan job's id; the returned serviceId + serviceLayerIndex feed honua_query_features and "
            + "honua_render_map. Supported kinds are FeatureLayer and Table; other kinds return a structured error. "
            + "A result held in the job record (such as a built-in buffer) is first loaded into a new "
            + "server-owned table in the producer's CRS: an agent's call files a proposal, and nothing is created until one person "
            + "approves it; read honua://proposals/{proposalId} until Succeeded for serviceName and serviceLayerIndex. "
            + "The layer requires sign-in; a result from a layer not every signed-in user may read is "
            + "refused. Otherwise the result is an operation handle: Completed carries serviceId, serviceLayerIndex, serviceUri "
            + "and metadataRevision; RequiresApproval the approval lane; Queued the job id; Denied the reason.",
        InputSchema = McpToolSchemas.PublishResultArgumentSchema,
        OutputSchema = McpToolOutputSchemas.PublishResultOutputSchema,
        // Write tool: it mutates the catalog by creating a new published layer.
        // Not destructive (creates rather than destroys state). Not idempotent:
        // service.publish does not honor an idempotency key, so a replay publishes
        // a second layer. Mirrors honua_publish_service.
        Annotations = McpToolAnnotationSets.Write("Publish result", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("PublishResult");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpPublishResultArgument);
        var authorizationOutcome = await ServicePublishMcpAuthorization
            .EnsureAuthorizedAndApprovedAsync(httpContext, principal, cancellationToken)
            .ConfigureAwait(false);

        var requester = new ApprovalRequester(PublishOperationId, McpAuthorizationHelper.ResolveActorId(principal))
        {
            AlternativeOperationId = McpApprovedToolCall.OperationId,
            OnCompleted = (operation, _) => Task.FromResult(StoredApprovalResult(operation)
                ?? throw new GeoprocessingPreconditionFailedException("The completed publish result attribution is unavailable.")),
            OnRunning = StoredApprovalResult,
        };
        if (await ApprovalContinuation.TryResumeAsync(httpContext, requester, cancellationToken).ConfigureAwait(false) is { } resumed)
        {
            return resumed;
        }

        RejectPublicVisibility(argument.Visibility);
        var sourceId = argument.SourceId;
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            throw new GeoprocessingValidationException(
                "publish_result requires a 'sourceId' — the completed analysis job whose result artifact is promoted.");
        }

        // The reference implementation materializes the published_service promotion
        // surface. Build App deployments are not yet materialized server-side.
        if (!string.IsNullOrWhiteSpace(argument.TargetKind) &&
            string.Equals(argument.TargetKind, DeploymentTargetKind, StringComparison.OrdinalIgnoreCase))
        {
            throw new GeoprocessingPreconditionFailedException(
                "targetKind 'deployment' (Build App) is not yet materialized by this server; "
                + "use the default 'published_service' promotion.");
        }

        // Resolve the job's result package through the canonical job service — the
        // same seam honua://jobs/{id}/results reads. A missing job surfaces
        // not_found and a non-terminal job surfaces failed_precondition from here.
        var package = await _jobService
            .GetJobResultsAsync(sourceId, principal, cancellationToken)
            .ConfigureAwait(false);

        // Failed/cancelled jobs can retain committed-effect receipts for recovery.
        // Those receipts are not a completed analysis result eligible for promotion.
        if (package.Status != GeoprocessingWorkflowStatus.Completed)
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{sourceId}' did not complete successfully; its result cannot be published.");
        }

        var (artifact, proposal) = await MaterializeOrProposeAsync(
            httpContext, new InlinePublish(argument, sourceId, package), cancellationToken).ConfigureAwait(false);
        if (proposal is not null || artifact is null)
        {
            return proposal!;
        }

        var (connectionId, schema, table) = RequireMaterializedTable(artifact);
        var submission = new PublishSubmission(
            BuildRequest(argument, artifact, sourceId, connectionId, schema, table),
            authorizationOutcome,
            new PublishResultAttribution(sourceId, artifact.ArtifactId));
        return await SubmitPublishAsync(httpContext, submission, cancellationToken).ConfigureAwait(false);
    }

    // An agent's request to publish a result held in the job record is filed as one proposal;
    // the table is created and published only when a person approves it.
    public Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        if (arguments is { } value)
        {
            RejectPublicVisibility(McpApprovedToolCall.StringArgument(value, VisibilityArgument));
        }

        return McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal
            {
                Tool = this,
                Arguments = arguments,
                NextStep = "Read the proposal until it is Succeeded; its resourceIds carry serviceName and serviceLayerIndex "
                    + "for honua_query_features and honua_render_map.",
            },
            cancellationToken);
    }

    // A published result is always sign-in only; accepting "public" would let the caller report access it never got.
    private static void RejectPublicVisibility(string? visibility)
    {
        if (string.Equals(visibility?.Trim(), PublicVisibility, StringComparison.OrdinalIgnoreCase))
        {
            throw new GeoprocessingValidationException(
                "publish_result publishes the layer for signed-in users only; visibility 'public' is not applied. "
                + "Omit 'visibility' (or use 'workspace_shared'), then have an administrator grant public access to the layer.");
        }
    }

    // Null means an agent's request that waits for a person's approval; nothing is created yet.
    private sealed record InlinePublish(McpPublishResultArgument Argument, string JobId, AnalysisResultPackage Package);

    // A result held only in the job record is materialized when a person has approved the call;
    // an agent's call is instead bound to the artifact and catalog connection and filed as a proposal.
    private async Task<(ArtifactRef? Artifact, McpToolsCallResult? Proposal)> MaterializeOrProposeAsync(
        HttpContext httpContext,
        InlinePublish inline,
        CancellationToken cancellationToken)
    {
        var argument = inline.Argument;
        var artifact = SelectArtifact(inline.Package, argument.ArtifactId);
        if (IsMaterialized(artifact) || !PublishResultMaterializer.IsInlineArtifact(artifact))
        {
            return (artifact, null);
        }

        var source = new PublishResultSource
        {
            JobId = inline.JobId,
            ResultPackageId = inline.Package.ResultPackageId,
            Artifact = artifact,
            ConnectionId = argument.ConnectionId,
        };
        var materialized = await MaterializeOnApprovalAsync(httpContext, source, cancellationToken).ConfigureAwait(false);
        if (materialized is not null)
        {
            return (materialized, null);
        }

        argument.ArtifactId = artifact.ArtifactId;
        argument.ConnectionId = await PublishResultMaterializer
            .ResolveConnectionIdAsync(httpContext.RequestServices, argument.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var bound = JsonSerializer.SerializeToElement(argument, McpJsonContext.Default.McpPublishResultArgument);
        var receipt = await ProposeAsync(httpContext, bound, cancellationToken).ConfigureAwait(false);
        return (null, ApprovalContinuation.Offer(httpContext, receipt));
    }

    private sealed record PublishSubmission(OperationRequest Request, string AuthorizationOutcome, PublishResultAttribution Result);

    private static async Task<McpToolsCallResult> SubmitPublishAsync(
        HttpContext httpContext,
        PublishSubmission submission,
        CancellationToken cancellationToken)
    {
        var invoker = httpContext.RequestServices.GetService<IOperationInvoker>();
        if (invoker is null)
        {
            return McpToolHelpers.ErrorResult(
                new InvalidOperationException("The operations toolset is unavailable (no IOperationInvoker is registered in this composition)."));
        }

        var context = PublishServiceTool.PolicyContext(httpContext, submission.AuthorizationOutcome) with
        {
            CoveringApproval = McpApprovedToolCall.ReplayedApproval(httpContext),
        };
        var handle = await invoker.SubmitAsync(submission.Request, context, cancellationToken).ConfigureAwait(false);
        return ApprovalContinuation.TryRequest(httpContext, handle)
            ?? PublishResponse(handle, submission.Result.SourceJobId, submission.Result.ArtifactId);
    }

    private async Task<ArtifactRef?> MaterializeOnApprovalAsync(
        HttpContext httpContext,
        PublishResultSource source,
        CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var job = await _jobService.GetJobAsync(source.JobId, principal, cancellationToken).ConfigureAwait(false);
        await PublishResultMaterializer.EnsureAudienceNotWidenedAsync(httpContext, job, cancellationToken).ConfigureAwait(false);
        if (AgentPrincipal.IsAgent(httpContext) && !McpApprovedToolCall.IsApprovedReplay(httpContext))
        {
            return null;
        }

        var table = await PublishResultMaterializer.MaterializeAsync(httpContext, source, cancellationToken).ConfigureAwait(false);
        var metadata = new Dictionary<string, string>(source.Artifact.Metadata, StringComparer.Ordinal)
        {
            [MetadataKeys.ConnectionId] = table.ConnectionId,
            [MetadataKeys.Schema] = table.Schema,
            [MetadataKeys.Table] = table.Table,
            [MetadataKeys.GeometryColumn] = IngestDatasetTool.ImportedGeometryColumn,
            [MetadataKeys.PrimaryKey] = IngestDatasetTool.ImportedPrimaryKey,
            [MetadataKeys.Srid] = table.Srid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        return source.Artifact with { Metadata = metadata };
    }

    private static bool IsMaterialized(ArtifactRef artifact)
        => TryGetMetadata(artifact, MetadataKeys.ConnectionId, out _)
            && TryGetMetadata(artifact, MetadataKeys.Schema, out _)
            && TryGetMetadata(artifact, MetadataKeys.Table, out _);

    private static ArtifactRef SelectArtifact(AnalysisResultPackage package, string? artifactId)
    {
        if (!string.IsNullOrWhiteSpace(artifactId))
        {
            var selected = package.Artifacts.FirstOrDefault(a =>
                string.Equals(a.ArtifactId, artifactId, StringComparison.Ordinal))
                ?? throw new GeoprocessingNotFoundException(
                    $"Artifact '{artifactId}' was not found in the result package for the job.");

            RequirePublishableKind(selected);
            return selected;
        }

        var publishable = package.Artifacts.Where(IsPublishable).ToList();
        if (publishable.Count == 0)
        {
            throw new GeoprocessingPreconditionFailedException(
                "The job produced no publishable FeatureLayer or Table artifact; nothing to promote.");
        }

        if (publishable.Count > 1)
        {
            throw new GeoprocessingValidationException(
                "The job produced more than one publishable artifact; specify 'artifactId' to select which to promote.");
        }

        return publishable[0];
    }

    private static bool IsPublishable(ArtifactRef artifact) =>
        artifact.Kind is ArtifactKind.FeatureLayer or ArtifactKind.Table;

    private static void RequirePublishableKind(ArtifactRef artifact)
    {
        if (!IsPublishable(artifact))
        {
            throw new GeoprocessingValidationException(
                $"Artifact '{artifact.ArtifactId}' is a {artifact.Kind} artifact and is not publishable; "
                + "publish_result promotes FeatureLayer or Table artifacts.");
        }
    }

    private static (string ConnectionId, string Schema, string Table) RequireMaterializedTable(ArtifactRef artifact)
    {
        RequirePublishableKind(artifact);

        if (!TryGetMetadata(artifact, MetadataKeys.ConnectionId, out var connectionId) ||
            !TryGetMetadata(artifact, MetadataKeys.Schema, out var schema) ||
            !TryGetMetadata(artifact, MetadataKeys.Table, out var table))
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Artifact '{artifact.ArtifactId}' is not a materialized publishable table "
                + $"(missing '{MetadataKeys.ConnectionId}'/'{MetadataKeys.Schema}'/'{MetadataKeys.Table}' coordinates); "
                + "it cannot be promoted to a Layer.");
        }

        return (connectionId, schema, table);
    }

    private static bool TryGetMetadata(ArtifactRef artifact, string key, out string value)
    {
        if (artifact.Metadata.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static OperationRequest BuildRequest(
        McpPublishResultArgument argument,
        ArtifactRef artifact,
        string sourceJobId,
        string connectionId,
        string schema,
        string table)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["schema"] = schema,
            ["table"] = table,
            ["layerName"] = string.IsNullOrWhiteSpace(argument.LayerName) ? artifact.Label : argument.LayerName,
        };

        if (TryGetMetadata(artifact, MetadataKeys.GeometryColumn, out var geometryColumn))
        {
            parameters["geometryColumn"] = geometryColumn;
        }

        if (TryGetMetadata(artifact, MetadataKeys.GeometryType, out var geometryType))
        {
            parameters["geometryType"] = geometryType;
        }

        if (TryGetMetadata(artifact, MetadataKeys.Srid, out var srid))
        {
            parameters["srid"] = srid;
        }

        if (TryGetMetadata(artifact, MetadataKeys.PrimaryKey, out var primaryKey))
        {
            parameters["primaryKey"] = primaryKey;
        }

        // Only a committed sink artifact carries an endpoint fingerprint. It claims the
        // external-schema exception, so name its source job and artifact for the executor
        // to re-read before publishing. Other materialized tables publish without a claim.
        if (TryGetMetadata(artifact, MetadataKeys.ConnectionEndpointFingerprint, out var endpointFingerprint))
        {
            parameters[MetadataKeys.ConnectionEndpointFingerprint] = endpointFingerprint;
            parameters[VerifiedCommittedSinkPublication.SourceJobIdKey] = sourceJobId;
            parameters[VerifiedCommittedSinkPublication.SourceArtifactIdKey] = artifact.ArtifactId;
        }

        return new OperationRequest
        {
            OperationId = PublishOperationId,
            ConnectionId = connectionId,
            ServiceName = argument.ServiceName,
            Fields = [],
            Parameters = parameters,
            VerifiedPublishResultAttribution = new PublishResultAttribution(sourceJobId, artifact.ArtifactId),
        };
    }

    private static McpToolsCallResult? StoredApprovalResult(OperationHandle operation)
    {
        if (operation.Result?.Details is not { } details
            || !details.TryGetValue(PublishResultAttribution.SourceJobDetailKey, out var jobId)
            || !details.TryGetValue(PublishResultAttribution.ArtifactDetailKey, out var artifactId))
        {
            return null;
        }
        return PublishResponse(operation, jobId, artifactId);
    }

    private static McpToolsCallResult PublishResponse(OperationHandle handle, string sourceJobId, string artifactId)
    {
        var result = McpToolHelpers.SuccessResult(
            Project(handle, sourceJobId, artifactId),
            McpJsonContext.Default.McpPublishResultOutput);
        result.IsError = handle.Status is OperationHandleStatus.Failed or OperationHandleStatus.Denied;
        return result;
    }

    private static McpPublishResultOutput Project(OperationHandle handle, string sourceJobId, string artifactId)
    {
        var output = new McpPublishResultOutput
        {
            Status = handle.Status.ToString(),
            RequiresApproval = handle.Status == OperationHandleStatus.RequiresApproval,
            OperationId = handle.OperationId,
            OperationInstanceId = handle.OperationInstanceId,
            HandleId = handle.HandleId,
            ProposalId = handle.ProposalId,
            CorrelationId = handle.CorrelationId,
            AuditId = handle.AuditId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            AuthorizationOutcome = handle.AuthorizationOutcome,
            PolicyOutcome = handle.PolicyDecision?.ToString(),
            SourceJobId = sourceJobId,
            ArtifactId = artifactId,
            JobId = handle.JobId,
            ApprovalLane = handle.ApprovalLane,
            MetadataRevision = handle.MetadataRevision,
            Summary = handle.Result?.Summary,
            Message = handle.Reason,
            Details = handle.Result?.Details ?? new Dictionary<string, string>(StringComparer.Ordinal),
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
        };

        if (handle.Result is { } result)
        {
            if (result.Details.TryGetValue("storageLayerId", out var storageLayerId))
            {
                output.StorageLayerId = storageLayerId;
            }
            if (result.Details.TryGetValue("serviceLayerIndex", out var serviceLayerIndex))
            {
                output.ServiceLayerIndex = serviceLayerIndex;
            }

            if (result.Details.TryGetValue("serviceName", out var serviceName))
            {
                output.ServiceId = serviceName;
                output.ServiceUri = McpResourceUris.PublishedServiceUri(serviceName);
            }
        }

        return output;
    }
}
