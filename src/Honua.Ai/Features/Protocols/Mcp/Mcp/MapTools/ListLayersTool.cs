// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal sealed class ListLayersTool : IMcpTool
{
    public const string ToolName = "honua_list_layers";

    private readonly ILogger<ListLayersTool> _logger;

    public ListLayersTool(ILogger<ListLayersTool> logger)
    {
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "List layers",
        Description = "List the published services and layers available to query or render, with geometry type, extent, and a short description. Use the returned serviceId/serviceLayerIndex with honua_query_features and honua_render_map. "
            + "For a catalog-backed Studio draft copy studioSourceId into layer.sourceId; layer.id is a separate composition identity.",
        InputSchema = MapToolSchemas.ListLayersArgumentSchema,
        OutputSchema = McpToolOutputSchemas.ListLayersOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("List layers")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("ListLayers");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        McpAuthorizationHelper.EnsureScopePermits(httpContext, OperatorOperation.Discover);

        string? filter = null;
        var limit = MapToolSchemas.DefaultLayerLimit;
        var offset = 0;
        if (arguments is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            var argument = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpListLayersArgument);
            filter = string.IsNullOrWhiteSpace(argument.Filter) ? null : argument.Filter.Trim();

            if (argument.Limit is { } requestedLimit)
            {
                if (requestedLimit < 1)
                {
                    throw new GeoprocessingValidationException("'limit' must be a positive integer.");
                }

                limit = Math.Min(requestedLimit, MapToolSchemas.MaxLayerLimit);
            }

            if (argument.Offset is { } requestedOffset)
            {
                if (requestedOffset < 0)
                {
                    throw new GeoprocessingValidationException("'offset' must be a non-negative integer.");
                }

                offset = requestedOffset;
            }
        }

        var graphProvider = httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var layers = new List<McpLayerSummary>();
        var identities = new Dictionary<(string ServiceId, int ServiceLayerIndex),
            (string ResourceId, string? BindingId, McpLayerSummary Summary)>();
        var denied = 0;
        foreach (var service in snapshot.Graph.Services)
        {
            var publications = snapshot.PublicationsForService(service.Metadata.Id);
            foreach (var publication in publications)
            {
                var resource = snapshot.ResolveResource(publication);
                if (!snapshot.IsRoutable(publication) || publication.LayerIndex is not { } layerIndex
                    || !TenantScopeHelpers.IsPublicationVisible(httpContext, publication, resource, service))
                {
                    continue;
                }

                var access = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                    httpContext, resource!, service, AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
                if (!access.IsAllowed)
                {
                    denied++;
                    continue;
                }

                if (!StudioCatalogSourceIdentity.TryCreate(service.Metadata.Id, layerIndex, out _))
                {
                    continue;
                }

                var summary = ToSummary(service, publication, resource!, layerIndex);
                var identity = (service.Metadata.Id, layerIndex);
                var bindingId = snapshot.ResolveStorageBinding(publication)?.Metadata.Id;
                // A layer can have several protocol publications. Authorize each
                // before grouping so a denied publication cannot hide an allowed one.
                if (identities.TryGetValue(identity, out var existing))
                {
                    if (existing.ResourceId != resource!.Metadata.Id || existing.BindingId != bindingId
                        || !JsonElement.DeepEquals(
                            JsonSerializer.SerializeToElement(existing.Summary, MapToolJsonContext.Default.McpLayerSummary),
                            JsonSerializer.SerializeToElement(summary, MapToolJsonContext.Default.McpLayerSummary)))
                    {
                        throw new GeoprocessingValidationException(
                            "Published layer metadata is ambiguous for a service/layer identity.");
                    }

                    continue;
                }

                identities.Add(identity, (resource!.Metadata.Id, bindingId, summary));
                if (filter is null || Matches(summary, service, filter))
                {
                    layers.Add(summary);
                }
            }
        }

        layers.Sort(static (a, b) =>
        {
            var byService = string.CompareOrdinal(a.ServiceName, b.ServiceName);
            if (byService != 0)
            {
                return byService;
            }

            var byServiceId = string.CompareOrdinal(a.ServiceId, b.ServiceId);
            return byServiceId != 0 ? byServiceId : a.ServiceLayerIndex.CompareTo(b.ServiceLayerIndex);
        });

        var totalCount = layers.Count;
        var page = offset >= totalCount
            ? []
            : layers.GetRange(offset, Math.Min(limit, totalCount - offset));
        var hasMore = offset + page.Count < totalCount;

        var output = new McpListLayersOutput
        {
            AccessNote = identities.Count == 0 && denied > 0 ? NoReadAccessNote : null,
            LayerCount = page.Count,
            TotalCount = totalCount,
            Offset = offset,
            HasMore = hasMore,
            NextOffset = hasMore ? offset + page.Count : null,
            Layers = page
        };

        return McpToolHelpers.SuccessUntrustedResult(output, MapToolJsonContext.Default.McpListLayersOutput);
    }

    // An empty list must not read as an empty catalog when the key simply cannot read any layer.
    private const string NoReadAccessNote = "Published layers exist, but this key cannot read any of them. Ask an administrator "
        + "for a key that can read layers (Console API key preset 'AI Agent Key', or the read:* or read:{service} grant).";

    private static McpLayerSummary ToSummary(
        MetadataV2Service service,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        int layerIndex)
    {
        var spatial = resource.Spatial;
        var bbox = spatial?.Bbox;
        var name = !string.IsNullOrWhiteSpace(publication.TitleOverride)
            ? publication.TitleOverride!
            : (!string.IsNullOrWhiteSpace(resource.Metadata.Title)
                ? resource.Metadata.Title!
                : resource.Metadata.Name);

        return new McpLayerSummary
        {
            ServiceId = service.Metadata.Id,
            ServiceName = service.Metadata.Name,
            ServiceLayerIndex = layerIndex,
            Name = name,
            Type = resource.Type.ToString(),
            GeometryType = (spatial?.GeometryType ?? MetadataV2GeometryType.None).ToString(),
            Srid = spatial?.SpatialReference?.ResolveSrid(),
            Extent = bbox is null
                ? null
                : new McpExtent
                {
                    MinX = bbox.West,
                    MinY = bbox.South,
                    MaxX = bbox.East,
                    MaxY = bbox.North
                },
            Description = resource.Metadata.Description
        };
    }

    private static bool Matches(McpLayerSummary summary, MetadataV2Service service, string filter)
        => summary.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || summary.ServiceName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || service.Metadata.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || (summary.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
}
