// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class IngestJobArtifactTool(ILogger<IngestJobArtifactTool> logger) : IMcpApprovedReplayTool
{
    public const string ToolName = "honua_ingest_job_artifact";

    internal const string AgentApprovalPolicyRef = "operator.agent.job-artifact-ingest";

    internal const string AgentApprovalGuidance =
        "Agent job artifact ingestion requires one human approval; the call files that proposal.";

    public string Name => ToolName;

    public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.DatasetImport];

    public string? SourceJobId(JsonElement arguments) => McpApprovedToolCall.StringArgument(arguments, "jobId");

    public McpProposalDescription DescribeProposal(JsonElement arguments)
    {
        var table = ApprovalSummaryText.Quote(McpApprovedToolCall.StringArgument(arguments, "table"));
        var artifact = ApprovalSummaryText.Quote(McpApprovedToolCall.StringArgument(arguments, "artifactId"));
        var srid = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("targetSrid", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var targetSrid)
                ? $", stored as EPSG:{targetSrid.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;
        return new(OperationClass.DataImport,
            $"Import into new table {table} from artifact {artifact} of job {ApprovalSummaryText.Quote(SourceJobId(arguments))}{srid}.");
    }

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public async Task AuthorizeAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        if (!await ImportAdminAuthorization.IsAuthorizedAsync(httpContext, principal, cancellationToken).ConfigureAwait(false))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller requires admin write authority to import a dataset.");
        }
    }

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Ingest job artifact",
        Description =
            "Import a completed job artifact by reference (kind server-job-artifact, plus targetId, jobId, resultPackageId, artifactId, referenceSha256). "
            + "The server reads the stored artifact. Bytes, URLs, paths, browser-file, and local-process-artifact are refused. "
            + "honua_ingest_dataset is inline data; honua_publish_result publishes FeatureLayer results directly. "
            + "targetSrid is the stored CRS. Set sourceSrid only when the producer CRS is unknown. Reuse intentId to recover one import. "
            + "An agent's call files a proposal; nothing is imported until one person approves it. Read honua://proposals/{proposalId} until Succeeded.",
        InputSchema = McpToolSchemas.IngestJobArtifactArgumentSchema,
        OutputSchema = McpToolOutputSchemas.IngestJobArtifactOutputSchema,
        Annotations = McpToolAnnotationSets.Write("Ingest job artifact", destructive: false, idempotent: true),
    };

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposeIngestJobArtifact");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        await McpCentralApprovalGate.EnsureToolAuthorizedAsync(httpContext, this, cancellationToken)
            .ConfigureAwait(false);
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpIngestJobArtifactArgument);
        RequireServerJobArtifact(argument);
        await RequireSourceJobReadAsync(httpContext, argument, cancellationToken).ConfigureAwait(false);
        return await McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal
            {
                Tool = this,
                Arguments = arguments,
                NextStep = "Read the proposal until it is Succeeded; its resourceIds name the imported table.",
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("IngestJobArtifact");
        McpLog.ToolInvoked(logger, ToolName, WorkflowFamily);

        await McpCentralApprovalGate.EnsureToolAuthorizedAsync(httpContext, this, cancellationToken)
            .ConfigureAwait(false);
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpIngestJobArtifactArgument);
        RequireServerJobArtifact(argument);

        var imports = httpContext.RequestServices.GetService<IFileImportService>();
        var jobService = httpContext.RequestServices.GetService<IGeoprocessingJobService>();
        var ledger = httpContext.RequestServices.GetService<IServerJobArtifactImportLedger>();
        if (imports is null || jobService is null || ledger is null)
        {
            return McpToolHelpers.SuccessResult(
                new McpIngestJobArtifactOutput
                {
                    Success = false,
                    IntentId = argument.IntentId ?? string.Empty,
                    ErrorMessage = "Job artifact import is unavailable in this composition.",
                },
                McpJsonContext.Default.McpIngestJobArtifactOutput);
        }

        var tenant = httpContext.RequestServices.GetService<ITenantContext>();
        if (tenant is null || !tenant.RequireTenantId(out var tenantId, out _))
        {
            throw new GeoprocessingValidationException("A tenant is required to import a job artifact.");
        }

        var receipt = await ServerJobArtifactImporter.ImportAsync(
            new ServerJobArtifactImportCommand(
                argument.IntentId ?? string.Empty,
                tenantId,
                McpAuthorizationHelper.ResolveActorId(principal),
                argument.Schema ?? string.Empty,
                argument.Table ?? string.Empty,
                new DatasetImportServerJobArtifactReference(
                    argument.TargetId ?? string.Empty,
                    argument.JobId ?? string.Empty,
                    argument.ResultPackageId ?? string.Empty,
                    argument.ArtifactId ?? string.Empty,
                    argument.ReferenceSha256 ?? string.Empty),
                argument.TargetSrid ?? 0,
                argument.SourceSrid),
            principal,
            jobService,
            imports,
            ledger,
            httpContext.RequestServices,
            cancellationToken).ConfigureAwait(false);

        var connection = await TryResolveCatalogConnectionIdAsync(httpContext.RequestServices, cancellationToken).ConfigureAwait(false);
        var warnings = new List<string>();
        if (connection.ConnectionId is null)
        {
            warnings.Add(connection.Ambiguous
                ? "More than one registered secure connection matches the catalog database, so connectionId is null."
                : "No unique registered secure connection matches the catalog database, so connectionId is null.");
        }

        return McpToolHelpers.SuccessResult(
            new McpIngestJobArtifactOutput
            {
                Success = true,
                IntentId = receipt.IntentId,
                DatasetName = argument.Table ?? receipt.Table,
                RowCount = receipt.FeatureCount,
                ConnectionId = connection.ConnectionId,
                Schema = receipt.Schema,
                Table = receipt.Table,
                Srid = receipt.TargetSrid,
                SourceSrid = receipt.SourceSrid,
                CrsState = receipt.CrsState,
                ContentSha256 = receipt.ContentSha256,
                GeometryColumn = IngestDatasetTool.ImportedGeometryColumn,
                PrimaryKey = IngestDatasetTool.ImportedPrimaryKey,
                Warnings = warnings,
            },
            McpJsonContext.Default.McpIngestJobArtifactOutput);
    }

    private static async Task<CatalogConnectionMatch> TryResolveCatalogConnectionIdAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var configuration = services.GetService<IConfiguration>();
        var match = await CatalogConnectionDiscovery.FindUniqueAsync(
            services, configuration?["ConnectionStrings:DefaultConnection"], cancellationToken).ConfigureAwait(false);
        return new CatalogConnectionMatch(match.Connection?.ConnectionId.ToString("D"), match.Ambiguous);
    }

    private readonly record struct CatalogConnectionMatch(string? ConnectionId, bool Ambiguous);

    // The approved replay runs as the approving person, so the agent's own read access to the source job is
    // checked when it proposes.
    private static async Task RequireSourceJobReadAsync(
        HttpContext httpContext,
        McpIngestJobArtifactArgument argument,
        CancellationToken cancellationToken)
    {
        var jobs = httpContext.RequestServices.GetRequiredService<IGeoprocessingJobService>();
        _ = await jobs.GetJobAsync(argument.JobId ?? string.Empty, McpAuthorizationHelper.EnsurePrincipal(httpContext), cancellationToken)
            .ConfigureAwait(false);
    }

    private static void RequireServerJobArtifact(McpIngestJobArtifactArgument argument)
    {
        try
        {
            DatasetImportSourceRules.RequireServerJobArtifact(argument.Kind);
        }
        catch (ArgumentException exception)
        {
            throw new GeoprocessingValidationException(exception.Message);
        }
    }
}
