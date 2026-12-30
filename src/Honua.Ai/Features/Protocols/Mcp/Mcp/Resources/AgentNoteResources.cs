// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class LayerAgentNoteResource : IMcpResource
{
    public const string Template = McpResourceUris.LayersPrefix + "{layerId}" + McpResourceUris.AgentsSuffix;

    private readonly ILogger<LayerAgentNoteResource> _logger;

    public LayerAgentNoteResource(ILogger<LayerAgentNoteResource> logger)
    {
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.Catalog;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() =>
    [
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Published layer agent note",
            Description = "Live catalog-derived agent note (honua.agent-note/v1) for a published layer, honoring tenant visibility, access policies, disabled protocols, and field masks.",
            MimeType = McpResourceHelpers.JsonMimeType,
        },
    ];

    public bool CanHandle(string uri) => McpResourceUris.ParseLayerAgentNoteUri(uri) is not null;

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetLayerAgentNote");
        McpAuthorizationHelper.EnsureScopePermits(httpContext, OperatorOperation.Read);

        if (McpResourceUris.ParseLayerAgentNoteUri(uri) is not { } layerId)
        {
            throw new GeoprocessingValidationException("The layer agent note URI is not canonically encoded.");
        }

        McpLog.ResourceRead(_logger, Family, uri);

        var graphProvider = httpContext.RequestServices.GetService<IMetadataV2GraphProvider>()
            ?? throw new GeoprocessingNotFoundException($"Layer '{layerId}' not found.");
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = ResolvePublication(httpContext, snapshot, layerId)
            ?? throw new GeoprocessingNotFoundException($"Layer '{layerId}' not found.");
        var (visibleResource, hasCallerFieldMasks) = await AuthorizeAndMaskLayerReadAsync(
                httpContext,
                resolved,
                cancellationToken)
            .ConfigureAwait(false);

        var note = LayerAgentNoteGenerator.Generate(new LayerAgentNoteInput
        {
            Snapshot = snapshot,
            Service = resolved.Service,
            Publication = resolved.Publication,
            VisibleResource = visibleResource,
            HasCallerFieldMasks = hasCallerFieldMasks,
            AdvertisedCollectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, resolved.Publication, resolved.Resource),
        });

        return McpResourceHelpers.SingleJsonContent(uri, note, AgentNoteJsonContext.Default.AgentNoteDocument);
    }

    private static async Task<(MetadataV2Object VisibleResource, bool HasCallerFieldMasks)> AuthorizeAndMaskLayerReadAsync(
        HttpContext httpContext,
        ResolvedLayer resolved,
        CancellationToken cancellationToken)
    {
        if (!TenantScopeHelpers.IsPublicationVisible(httpContext, resolved.Publication, resolved.Resource, resolved.Service))
        {
            throw new GeoprocessingNotFoundException("Layer was not found in the published catalog.");
        }

        var decision = await AccessPolicyHelpers
            .EvaluateResourceAccessAsync(httpContext, resolved.Resource, resolved.Service, AuthorizationOperation.Metadata, cancellationToken)
            .ConfigureAwait(false);
        if (decision.RequiresAuthentication)
        {
            throw new GeoprocessingAuthorizationException(requiresAuthentication: true);
        }

        if (!decision.IsAllowed)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                "You do not have read access to the requested layer.");
        }

        var baseHiddenCount = resolved.Resource.HiddenSchemaFieldNames().Count;
        var visibleResource = await CallerVisibleSchema
            .HideMaskedFieldsAsync(httpContext, resolved.Resource, cancellationToken)
            .ConfigureAwait(false);
        return (visibleResource, visibleResource.HiddenSchemaFieldNames().Count > baseHiddenCount);
    }

    private readonly record struct ResolvedLayer(
        MetadataV2Service Service,
        MetadataV2Layer Publication,
        MetadataV2Object Resource);

    private static ResolvedLayer? ResolvePublication(
        HttpContext httpContext,
        MetadataV2GraphSnapshot snapshot,
        string layerId)
    {
        if (snapshot.Index.PublicationsById.TryGetValue(layerId, out var byId)
            && BuildResolved(snapshot, byId) is { } resolvedById)
        {
            return resolvedById;
        }

        var separator = layerId.LastIndexOfAny([':', '/']);
        if (separator > 0
            && int.TryParse(layerId[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var layerIndex)
            && ResolveByServiceAndIndex(new LayerLookupContext(httpContext, snapshot), layerId[..separator], layerIndex) is { } resolvedByIndex)
        {
            return resolvedByIndex;
        }

        foreach (var publication in snapshot.Graph.Publications)
        {
            if (string.Equals(publication.Metadata.Name, layerId, StringComparison.OrdinalIgnoreCase)
                && BuildVisibleResolved(httpContext, snapshot, publication) is { } resolvedByName)
            {
                return resolvedByName;
            }
        }

        return null;
    }

    private readonly record struct LayerLookupContext(HttpContext HttpContext, MetadataV2GraphSnapshot Snapshot);

    private static ResolvedLayer? ResolveByServiceAndIndex(
        LayerLookupContext context,
        string serviceId,
        int layerIndex)
    {
        return FindVisibleServicePublication(context, new ServiceLayerQuery(serviceId, layerIndex, static s => s.Metadata.Id))
            ?? FindVisibleServicePublication(context, new ServiceLayerQuery(serviceId, layerIndex, static s => s.Metadata.Name));
    }

    private readonly record struct ServiceLayerQuery(
        string ServiceKey,
        int LayerIndex,
        Func<MetadataV2Service, string> KeySelector);

    private static ResolvedLayer? FindVisibleServicePublication(
        LayerLookupContext context,
        ServiceLayerQuery query)
    {
        foreach (var service in context.Snapshot.Graph.Services)
        {
            if (!string.Equals(query.KeySelector(service), query.ServiceKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var publication in context.Snapshot.PublicationsForService(service.Metadata.Id))
            {
                if (publication.LayerIndex == query.LayerIndex
                    && BuildVisibleResolved(context.HttpContext, context.Snapshot, publication) is { } resolved)
                {
                    return resolved;
                }
            }
        }

        return null;
    }

    private static ResolvedLayer? BuildVisibleResolved(
        HttpContext httpContext,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        if (BuildResolved(snapshot, publication) is not { } resolved)
        {
            return null;
        }

        return TenantScopeHelpers.IsPublicationVisible(httpContext, resolved.Publication, resolved.Resource, resolved.Service)
            ? resolved
            : null;
    }

    private static ResolvedLayer? BuildResolved(MetadataV2GraphSnapshot snapshot, MetadataV2Layer publication)
    {
        if (!snapshot.IsRoutable(publication))
        {
            return null;
        }

        var resource = snapshot.ResolveResource(publication);
        var service = snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId);
        if (resource is null || service is null || !service.IsRoutable())
        {
            return null;
        }

        return new ResolvedLayer(service, publication, resource);
    }
}

internal sealed class OperationAgentNoteResource : IMcpResource
{
    public const string Template = McpResourceUris.OperationsPrefix + "{operationId}" + McpResourceUris.AgentsSuffix;

    private readonly IGeoprocessingJobService _jobService;
    private readonly IProcessCatalog _processCatalog;
    private readonly ILogger<OperationAgentNoteResource> _logger;

    public OperationAgentNoteResource(
        IGeoprocessingJobService jobService,
        IProcessCatalog processCatalog,
        ILogger<OperationAgentNoteResource> logger)
    {
        _jobService = jobService;
        _processCatalog = processCatalog;
        _logger = logger;
    }

    public OperationAgentNoteResource(
        IGeoprocessingJobService jobService,
        ILogger<OperationAgentNoteResource> logger)
        : this(jobService, new BuiltInProcessCatalog(), logger)
    {
    }

    public string Family => McpTelemetry.ResourceFamily.Catalog;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() =>
    [
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "Operation agent note",
            Description = "Live catalog-derived agent note (honua.agent-note/v1) for a geoprocessing operation.",
            MimeType = McpResourceHelpers.JsonMimeType,
        },
    ];

    public bool CanHandle(string uri) => McpResourceUris.ParseOperationAgentNoteUri(uri) is not null;

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetOperationAgentNote");
        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Catalog, OperatorOperation.Discover, cancellationToken)
            .ConfigureAwait(false);

        if (McpResourceUris.ParseOperationAgentNoteUri(uri) is not { } operationId)
        {
            throw new GeoprocessingValidationException("The operation agent note URI is not canonically encoded.");
        }

        McpLog.ResourceRead(_logger, Family, uri);

        var process = FindProcess(operationId)
            ?? throw new GeoprocessingNotFoundException($"Operation '{operationId}' not found in process catalog.");
        var catalogVersion = _processCatalog is BuiltInProcessCatalog
            ? BuiltInProcessCatalog.CatalogVersion
            : "honua.process_catalog.custom.v1";

        var note = OperationAgentNoteGenerator.Generate(process, catalogVersion);
        return McpResourceHelpers.SingleJsonContent(uri, note, AgentNoteJsonContext.Default.AgentNoteDocument);
    }

    private ProcessDefinition? FindProcess(string operationId)
    {
        var dotted = operationId.Replace('/', '.');
        foreach (var process in _processCatalog.ListProcesses())
        {
            if (string.Equals(process.ProcessId, operationId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(process.ProcessId, dotted, StringComparison.OrdinalIgnoreCase))
            {
                return process;
            }
        }

        return null;
    }
}
