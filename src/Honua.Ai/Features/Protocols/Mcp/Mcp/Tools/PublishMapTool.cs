// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Geoprocessing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class PublishMapTool : IMcpApprovedReplayTool
{
    public const string ToolName = "honua_publish_map";

    private const string AgentApprovalPolicyRef = "operator.agent.map-publish";

    private const string AgentApprovalGuidance =
        "Agent map publication requires one human approval; the call files a governed proposal.";

    private readonly ILogger<PublishMapTool> _logger;

    public PublishMapTool(ILogger<PublishMapTool> logger)
    {
        _logger = logger;
    }

    public string Name => ToolName;

    public IReadOnlyList<ReplayedOperation> ReplayedOperations { get; } = [ReplayedOperation.ServicePublish];

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Lifecycle;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.MutatesState;

    public McpToolApprovalPolicy? ApprovalPolicy => new(AgentApprovalPolicyRef, AgentApprovalGuidance);

    public string? SourceJobId(JsonElement arguments) => null;

    public McpProposalDescription DescribeProposal(JsonElement arguments)
    {
        var title = McpApprovedToolCall.StringArgument(arguments, "title")
            ?? McpApprovedToolCall.StringArgument(arguments, "routeSlug")
            ?? "map";
        return new(OperationClass.ServicePublish, $"Publish hosted map {ApprovalSummaryText.Quote(title)}.");
    }

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Publish map",
        Description = "Publish a hosted map document to a versioned route through the canonical content publication registry. "
            + "An agent's call files a proposal; read honua://proposals/{proposalId} until Succeeded.",
        InputSchema = McpToolSchemas.PublishMapArgumentSchema,
        OutputSchema = McpToolOutputSchemas.PublishMapOutputSchema,
        Annotations = McpToolAnnotationSets.Write("Publish map", destructive: false, idempotent: false)
    };

    public async Task AuthorizeAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await ServicePublishMcpAuthorization
            .EnsureAuthorizedAndApprovedAsync(httpContext, principal, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("PublishMap");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await ServicePublishMcpAuthorization
            .EnsureAuthorizedAndApprovedAsync(httpContext, principal, cancellationToken)
            .ConfigureAwait(false);

        var argument = ParseArgument(arguments);
        var publications = httpContext.RequestServices.GetService<IContentPublicationService>();
        if (publications is null)
        {
            return McpToolHelpers.ErrorResult(
                new InvalidOperationException("The content publication registry is unavailable in this composition."));
        }

        var actor = McpAuthorizationHelper.ResolveActorId(principal) ?? "mcp-admin";
        var request = BuildRequest(argument);
        var detail = await PublishAsync(
                publications,
                new MapPublishCall(request, actor, httpContext.TraceIdentifier),
                cancellationToken)
            .ConfigureAwait(false);

        var output = MapOutput(detail);
        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpPublishMapOutput);
    }

    public async Task<McpToolsCallResult> ProposeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ProposePublishMap");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await ServicePublishMcpAuthorization
            .EnsureAuthorizedAndApprovedAsync(httpContext, principal, cancellationToken)
            .ConfigureAwait(false);

        var argument = ParseArgument(arguments);
        BuildRequest(argument);

        return await McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal
            {
                Tool = this,
                Arguments = arguments,
                NextStep = "Read honua://proposals/{proposalId} until it is Succeeded to obtain the published routePath.",
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record MapPublishCall(PublishContentRequest Request, string Actor, string? CorrelationId);

    private static async Task<ContentPublicationDetail> PublishAsync(
        IContentPublicationService publications,
        MapPublishCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            return await publications.PublishAsync(call.Request, call.Actor, call.CorrelationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ContentPublicationValidationException ex)
        {
            throw new GeoprocessingValidationException(ex.Message);
        }
        catch (ContentPublicationConflictException ex)
        {
            throw new GeoprocessingPreconditionFailedException(ex.Message);
        }
    }

    private static McpPublishMapArgument ParseArgument(JsonElement? arguments)
    {
        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpPublishMapArgument);
        if (string.IsNullOrWhiteSpace(argument.Title) && string.IsNullOrWhiteSpace(argument.RouteSlug))
        {
            throw new GeoprocessingValidationException("Either 'title' or 'routeSlug' is required.");
        }

        return argument;
    }

    private static PublishContentRequest BuildRequest(McpPublishMapArgument argument)
    {
        return new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            Title = argument.Title,
            RouteSlug = argument.RouteSlug,
            SourceContentId = argument.SourceContentId,
            ContentPayload = SerializePayload(argument.ContentPayload),
            DefaultViewBbox = MapBbox(argument.DefaultViewBbox),
            Policy = MapPolicy(argument.Visibility),
            Dependencies = MapDependencies(argument.Dependencies)
        };
    }

    private static string? SerializePayload(JsonElement? payload)
    {
        if (payload is not { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } element)
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : element.GetRawText();
    }

    private static ContentPublicationBbox? MapBbox(McpPublishMapBboxArgument? bbox)
    {
        if (bbox is null)
        {
            return null;
        }

        return new ContentPublicationBbox
        {
            Crs = string.IsNullOrWhiteSpace(bbox.Crs) ? "EPSG:4326" : bbox.Crs,
            MinX = bbox.MinX,
            MinY = bbox.MinY,
            MaxX = bbox.MaxX,
            MaxY = bbox.MaxY
        };
    }

    private static ContentPublicationPolicy? MapPolicy(string? visibility)
    {
        if (string.IsNullOrWhiteSpace(visibility))
        {
            return null;
        }

        var parsed = visibility.Trim().ToLowerInvariant() switch
        {
            "private" => ContentPublicationVisibility.Private,
            "organization" => ContentPublicationVisibility.Organization,
            "team" => ContentPublicationVisibility.Team,
            "public" => ContentPublicationVisibility.Public,
            _ => throw new GeoprocessingValidationException(
                $"Unsupported visibility '{visibility}'. Expected one of: private, organization, team, public.")
        };

        return new ContentPublicationPolicy { Visibility = parsed };
    }

    private static List<ContentPublicationDependencyRef>? MapDependencies(
        IReadOnlyList<McpPublishMapDependencyArgument>? dependencies)
    {
        if (dependencies is null || dependencies.Count == 0)
        {
            return null;
        }

        var mapped = new List<ContentPublicationDependencyRef>(dependencies.Count);
        foreach (var dep in dependencies)
        {
            mapped.Add(MapDependency(dep));
        }

        return mapped;
    }

    private static ContentPublicationDependencyRef MapDependency(McpPublishMapDependencyArgument dep)
    {
        if (string.IsNullOrWhiteSpace(dep.RefId))
        {
            throw new GeoprocessingValidationException("Each dependency requires a non-empty 'refId'.");
        }

        var kind = (dep.Kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "service" => ContentPublicationDependencyKind.Service,
            "dataset" => ContentPublicationDependencyKind.Dataset,
            "layer" => ContentPublicationDependencyKind.Layer,
            "published-service" => ContentPublicationDependencyKind.PublishedService,
            "deployment" => ContentPublicationDependencyKind.Deployment,
            "map" => ContentPublicationDependencyKind.Map,
            _ => throw new GeoprocessingValidationException(
                $"Unsupported dependency kind '{dep.Kind}'. Expected one of: service, dataset, layer, published-service, deployment, map.")
        };

        return new ContentPublicationDependencyRef
        {
            Kind = kind,
            RefId = dep.RefId,
            Label = dep.Label
        };
    }

    private static McpPublishMapOutput MapOutput(ContentPublicationDetail detail)
    {
        var route = detail.Route;
        var active = detail.Versions.FirstOrDefault(v =>
            string.Equals(v.VersionId, route.ActiveVersionId, StringComparison.Ordinal))
            ?? (detail.Versions.Count > 0 ? detail.Versions[^1] : null);

        return new McpPublishMapOutput
        {
            PublicationId = route.PublicationId,
            VersionId = route.ActiveVersionId,
            Revision = route.ActiveRevision,
            RouteSlug = route.RouteSlug,
            RoutePath = route.RoutePath,
            Title = active?.Title,
            Visibility = route.Policy.Visibility.ToString().ToLowerInvariant(),
            ContentHash = active?.ContentHash,
            PublishedAt = active?.CreatedAt ?? route.UpdatedAt
        };
    }
}
