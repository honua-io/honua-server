// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Ai.Protocols.Mcp.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class DeploymentResource : IMcpResource
{
    public const string Template = McpResourceUris.DeploymentsPrefix + "{deploymentId}";

    private readonly IDeploymentStore _deployments;
    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<DeploymentResource> _logger;

    public DeploymentResource(
        IDeploymentStore deployments,
        IGeoprocessingJobService jobService,
        ILogger<DeploymentResource> logger)
    {
        _deployments = deployments;
        _jobService = jobService;
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.Deployments;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() => new[]
    {
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Deployment",
            Description = "Hosted deployment record including status, publication state, rollout progression, transition audit trail, and provenance edges.",
            MimeType = McpResourceHelpers.JsonMimeType
        }
    };

    public bool CanHandle(string uri)
    {
        if (!uri.StartsWith(McpResourceUris.DeploymentsPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = uri.AsSpan(McpResourceUris.DeploymentsPrefix.Length);
        return remainder.Length > 0 && !remainder.Contains('/');
    }

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetDeployment");
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        var adminAuthorized = await OperationAdminAuthorization
            .IsAuthorizedAsync(httpContext, principal, OperationSideEffectClass.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        var tenantOptions = httpContext.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (!adminAuthorized || !PlatformAdminAuthorization.IsAuthorized(principal, tenantOptions))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to read deployment records.",
                resourceType: OperatorResourceType.Deployment,
                operation: OperatorOperation.Read);
        }

        await _jobService.EnsureCallerAuthorizedAsync(
                principal, OperatorResourceType.Deployment, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var deploymentId = uri[McpResourceUris.DeploymentsPrefix.Length..];
        McpLog.ResourceRead(_logger, Family, uri);

        var deployment = await _deployments.GetAsync(deploymentId, cancellationToken).ConfigureAwait(false);
        if (deployment is null)
        {
            throw new GeoprocessingNotFoundException($"Deployment '{deploymentId}' not found.");
        }

        McpLog.DeploymentRead(_logger, deploymentId, deployment.Status.ToString());

        var view = ToView(deployment);
        return McpResourceHelpers.SingleJsonContent(uri, view, McpJsonContext.Default.McpDeploymentView);
    }

    internal static McpDeploymentView ToView(Deployment deployment) => new()
    {
        DeploymentId = deployment.DeploymentId,
        ResourceUri = McpResourceUris.DeploymentUri(deployment.DeploymentId),
        Status = deployment.Status.ToString(),
        PublicationState = deployment.PublicationState.ToString(),
        RolloutState = deployment.RolloutState.ToString(),
        SourceKind = deployment.Source.Kind.ToString(),
        SourceId = deployment.Source.SourceId,
        SourceResourceUri = ResolveSourceResourceUri(deployment.Source),
        TargetId = deployment.Target.TargetId,
        TargetKind = deployment.Target.Kind.ToString(),
        HostingMode = deployment.Target.HostingMode.ToString(),
        Environment = deployment.Target.Environment,
        RoutePrefix = deployment.Target.RoutePrefix,
        PublicUrl = deployment.Runtime.PublicUrl,
        RuntimeHealth = deployment.Runtime.Health.ToString(),
        CreatedAt = deployment.CreatedAt,
        UpdatedAt = deployment.UpdatedAt,
        ActivatedAt = deployment.ActivatedAt,
        RetiredAt = deployment.RetiredAt,
        FailureReason = deployment.FailureReason,
        Etag = PromotionSurfaceEtag.ForDeployment(deployment),
        Transitions = deployment.Transitions
            .Select(transition => new McpDeploymentTransitionView
            {
                From = transition.From.ToString(),
                To = transition.To.ToString(),
                At = transition.At,
                RolloutState = transition.RolloutState?.ToString(),
                Reason = transition.Reason
            })
            .ToList(),
        Provenance = new McpHostedProvenance
        {
            PublishedServiceResourceUri = deployment.Source.PublishedServiceId is { } publishedServiceId
                ? McpResourceUris.PublishedServiceUri(publishedServiceId)
                : null,
            SupersededByDeploymentResourceUri = deployment.SupersededByDeploymentId is { } successor
                ? McpResourceUris.DeploymentUri(successor)
                : null
        }
    };

    internal static IReadOnlyList<Deployment> FilterPublished(IReadOnlyList<Deployment> deployments)
    {
        var published = new List<Deployment>(deployments.Count);
        for (var i = 0; i < deployments.Count; i++)
        {
            if (deployments[i].PublicationState == DeploymentPublicationState.Published)
            {
                published.Add(deployments[i]);
            }
        }

        return published;
    }

    private static string? ResolveSourceResourceUri(DeploymentSource source) => source.Kind switch
    {
        DeploymentSourceKind.PublishedService => McpResourceUris.PublishedServiceUri(source.SourceId),
        _ => null
    };
}
