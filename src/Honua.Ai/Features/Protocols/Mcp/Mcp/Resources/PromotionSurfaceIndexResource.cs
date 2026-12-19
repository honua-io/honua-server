// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class PromotionSurfaceIndexResource : IMcpResource
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    private readonly IPublishedServiceStore? _services;
    private readonly IDeploymentStore? _deployments;
    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<PromotionSurfaceIndexResource> _logger;
    private readonly int _pageSize;

    public PromotionSurfaceIndexResource(
        IPublishedServiceStore? services,
        IDeploymentStore? deployments,
        IGeoprocessingJobService jobService,
        ILogger<PromotionSurfaceIndexResource> logger)
        : this(services, deployments, jobService, logger, DefaultPageSize)
    {
    }

    internal PromotionSurfaceIndexResource(
        IPublishedServiceStore? services,
        IDeploymentStore? deployments,
        IGeoprocessingJobService jobService,
        ILogger<PromotionSurfaceIndexResource> logger,
        int pageSize)
    {
        _services = services;
        _deployments = deployments;
        _jobService = jobService;
        _logger = logger;
        _pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
    }

    public string Family => McpTelemetry.ResourceFamily.PromotionIndex;

    // Counter telemetry routes through the per-URI family so the four promotion
    // roots — published-services, deployments, maps, apps —
    // emit distinct `resource_family` tag values. Without this the dispatcher
    // would collapse all four roots into a single `promotion-index` series and
    // lose per-root success/error observability.
    public string ResolveFamily(string uri)
    {
        if (string.Equals(uri, McpResourceUris.PublishedServicesRoot, StringComparison.Ordinal))
        {
            return McpTelemetry.ResourceFamily.PublishedServices;
        }

        if (string.Equals(uri, McpResourceUris.DeploymentsRoot, StringComparison.Ordinal))
        {
            return McpTelemetry.ResourceFamily.Deployments;
        }

        return Family;
    }

    public IReadOnlyList<McpResourceDescriptor> Describe() => _deployments is null
        ? [PublishedServicesDescriptor()]
        : AllDescriptors();

    private static McpResourceDescriptor PublishedServicesDescriptor() => new()
    {
        Uri = McpResourceUris.PublishedServicesRoot,
        Name = "Published services index",
        Description = "Published services currently serving requests.",
        MimeType = McpResourceHelpers.JsonMimeType
    };

    private static McpResourceDescriptor[] AllDescriptors() => new[]
    {
        PublishedServicesDescriptor(),
        new McpResourceDescriptor
        {
            Uri = McpResourceUris.DeploymentsRoot,
            Name = "Deployments index",
            Description = "Deployments whose publication state is Published (currently routable).",
            MimeType = McpResourceHelpers.JsonMimeType
        }
    };

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() => [];

    public bool CanHandle(string uri) =>
        string.Equals(uri, McpResourceUris.PublishedServicesRoot, StringComparison.Ordinal) ||
        (_deployments is not null && string.Equals(uri, McpResourceUris.DeploymentsRoot, StringComparison.Ordinal));

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);

        if (string.Equals(uri, McpResourceUris.PublishedServicesRoot, StringComparison.Ordinal))
        {
            return await ReadPublishedServiceIndexAsync(httpContext, principal, uri, cancellationToken).ConfigureAwait(false);
        }

        return await ReadDeploymentIndexAsync(httpContext, principal, uri, cancellationToken).ConfigureAwait(false);
    }

    private async Task<McpResourcesReadResult> ReadPublishedServiceIndexAsync(
        HttpContext httpContext,
        System.Security.Claims.ClaimsPrincipal principal,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListPublishedServices");
        await _jobService.EnsureCallerAuthorizedAsync(
                principal, OperatorResourceType.PublishedService, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);
        McpLog.ResourceRead(_logger, McpTelemetry.ResourceFamily.PublishedServices, uri);

        // ListActiveAsync only excludes decommissioned services, so we narrow to the
        // Active subset here to match the "active published services" descriptor
        // and keep the list root consistent with what agents expect when they ask
        // for the currently-serving catalog.
        var tenantOptions = httpContext.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        var promotionStore = PlatformAdminAuthorization.IsAuthorized(principal, tenantOptions) ? _services : null;
        IReadOnlyList<PublishedServiceRecord> records = promotionStore is null
            ? []
            : await promotionStore.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        var active = new List<PublishedServiceRecord>(records.Count);
        for (var i = 0; i < records.Count; i++)
        {
            if (records[i].Status == PublishedServiceStatus.Active)
            {
                active.Add(records[i]);
            }
        }
        // Impose a deterministic order before truncating so `truncated=true`
        // responses return the same prefix across calls regardless of the
        // backing store's iteration order.
        var activePromotionNames = new HashSet<string>(
            active.Select(record => record.ServiceId), StringComparer.OrdinalIgnoreCase);
        var items = active
            .Select(record => new McpPublishedServiceSummary
            {
                ServiceId = record.ServiceId,
                ResourceUri = McpResourceUris.PublishedServiceUri(record.ServiceId),
                Status = record.Status.ToString(),
                TargetKind = record.TargetKind.ToString(),
                UpdatedAt = record.UpdatedAt,
                Etag = PromotionSurfaceEtag.ForPublishedService(record)
            })
            .ToList();

        var graphProvider = httpContext.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is not null)
        {
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var catalog = await PublishedMetadataCatalogProjection.ListReadableAsync(
                httpContext, snapshot, cancellationToken).ConfigureAwait(false);
            // Detail reads also reserve the public URI for inactive promotions.
            // Fetch all matching identities in one query rather than doing a
            // store round trip for every catalog service before the page cap.
            var collidingNames = new HashSet<string>(
                promotionStore is null
                    ? []
                    : await promotionStore.FindCollidingPublicIdsAsync(
                        catalog.Select(service => service.ServiceName).ToArray(),
                        cancellationToken).ConfigureAwait(false),
                StringComparer.Ordinal);
            foreach (var service in catalog)
            {
                if (activePromotionNames.Contains(service.ServiceName) || collidingNames.Contains(service.ServiceName))
                {
                    throw new GeoprocessingValidationException(
                        $"Published service identity '{service.ServiceName}' is shared by a promotion and a catalog publication.");
                }

                if (service.Serving)
                {
                    items.Add(service.ToSummary());
                }
            }
        }

        items.Sort(static (a, b) => string.CompareOrdinal(a.ServiceId, b.ServiceId));
        var truncated = items.Count > _pageSize;
        items = items.Take(_pageSize).ToList();

        McpLog.PromotionListRead(_logger, McpTelemetry.ResourceFamily.PublishedServices, items.Count, truncated);

        var view = new McpPublishedServiceListView
        {
            ResourceUri = uri,
            Count = items.Count,
            Truncated = truncated,
            Items = items
        };
        return McpResourceHelpers.SingleJsonContent(uri, view, McpJsonContext.Default.McpPublishedServiceListView);
    }

    private IDeploymentStore RequireDeploymentStore() => _deployments
        ?? throw new GeoprocessingNotFoundException("Promotion deployment resources are not configured.");

    private async Task<McpResourcesReadResult> ReadDeploymentIndexAsync(
        HttpContext httpContext,
        System.Security.Claims.ClaimsPrincipal principal,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListDeployments");
        await EnsureDeploymentReadAuthorizedAsync(httpContext, principal, cancellationToken).ConfigureAwait(false);
        await _jobService.EnsureCallerAuthorizedAsync(
                principal, OperatorResourceType.Deployment, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);
        McpLog.ResourceRead(_logger, McpTelemetry.ResourceFamily.Deployments, uri);

        var records = await RequireDeploymentStore().ListActiveAsync(cancellationToken).ConfigureAwait(false);
        var published = DeploymentResource.FilterPublished(records);
        var orderedPublished = published
            .OrderBy(deployment => deployment.DeploymentId, StringComparer.Ordinal)
            .ToList();
        var truncated = orderedPublished.Count > _pageSize;
        var items = orderedPublished
            .Take(_pageSize)
            .Select(deployment => new McpDeploymentSummary
            {
                DeploymentId = deployment.DeploymentId,
                ResourceUri = McpResourceUris.DeploymentUri(deployment.DeploymentId),
                Status = deployment.Status.ToString(),
                PublicationState = deployment.PublicationState.ToString(),
                SourceKind = deployment.Source.Kind.ToString(),
                TargetId = deployment.Target.TargetId,
                UpdatedAt = deployment.UpdatedAt,
                Etag = PromotionSurfaceEtag.ForDeployment(deployment)
            })
            .ToList();

        McpLog.PromotionListRead(_logger, McpTelemetry.ResourceFamily.Deployments, items.Count, truncated);

        var view = new McpDeploymentListView
        {
            ResourceUri = uri,
            Count = items.Count,
            Truncated = truncated,
            Items = items
        };
        return McpResourceHelpers.SingleJsonContent(uri, view, McpJsonContext.Default.McpDeploymentListView);
    }

    private static async Task EnsureDeploymentReadAuthorizedAsync(
        HttpContext httpContext,
        System.Security.Claims.ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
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
    }
}
