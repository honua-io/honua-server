// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private sealed record MapServerPublicationSelection(
        MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot, MapServerMetadataLayerDescriptor[] Layers);

    private static Task<ServiceResourceValidationHelpers.ServiceValidationV2Result> ValidateMapServerServiceAsync(
        HttpContext context, string serviceId, CancellationToken cancellationToken)
        => ServiceResourceValidationHelpers.ValidateServiceV2Async(
            context.RequestServices.GetRequiredService<IResourceValidator>(), serviceId, ServiceProtocols.MapServer,
            context, cancellationToken: cancellationToken);

    private static async Task<(MapServerPublicationSelection? Selection, IResult? Error)> ResolveMapServerPublicationSelectionAsync(
        HttpContext context, string serviceId, CancellationToken cancellationToken)
    {
        var result = await ValidateMapServerServiceAsync(context, serviceId, cancellationToken).ConfigureAwait(false);
        if (!result.IsValid)
        {
            return (null, result.ErrorResult!);
        }
        var snapshot = await GetMapServerSnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        return (SelectMapServerPublications(context, result.Service!, snapshot), null);
    }

    private static ValueTask<MetadataV2GraphSnapshot> GetMapServerSnapshotAsync(
        HttpContext context, CancellationToken cancellationToken)
        => context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(cancellationToken);

    private static MapServerPublicationSelection SelectMapServerPublications(
        HttpContext context, MetadataV2Service service, MetadataV2GraphSnapshot snapshot)
    {
        var layers = ResolveMapServerMetadataLayers(snapshot, service, context);
        if (!HasExplicitLayerSelector(context.Request.Query))
        {
            LayerUsageContext.RecordPublications(context, service, layers.Select(static layer => layer.Publication).ToArray());
        }

        return new(service, snapshot, layers);
    }

    private static bool HasExplicitLayerSelector(IQueryCollection query)
    {
        ReadOnlySpan<string> keys = ["layers", "LAYERS", "layerDefs", "layerdefs", "layerId", "layerid"];
        foreach (var key in keys)
        {
            if (query.TryGetValue(key, out var values) && !string.IsNullOrWhiteSpace(values.ToString()))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(ResourceAccessSet Access, IResult? Error)> AuthorizeMapServerExportAsync(
        HttpContext context, MapServerPublicationSelection selection, CancellationToken cancellationToken)
    {
        var resources = selection.Layers.Select(static layer => layer.Resource).ToArray();
        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context, resources, selection.Service, AuthorizationOperation.Export, cancellationToken).ConfigureAwait(false);
        return (access, access.RequireAny(resources));
    }
}
