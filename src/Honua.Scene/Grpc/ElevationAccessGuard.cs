// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Grpc.Core;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Scene.Grpc;

internal static class ElevationAccessGuard
{
    internal readonly record struct AuthorizedElevationLayer(MetadataV2Object Resource, int StorageLayerId);

    internal readonly record struct ElevationAccessRequest(int LayerId, string? DatasetId = null);

    private readonly record struct ResolvedElevationLayer
    {
        public required int LayerId { get; init; }

        public string? DatasetId { get; init; }

        public required MetadataV2GraphSnapshot Snapshot { get; init; }

        public required MetadataV2Layer Publication { get; init; }

        public required MetadataV2Object Resource { get; init; }

        public required MetadataV2Service? Service { get; init; }
    }

    public static Task<AuthorizedElevationLayer> EnforceReadAccessAsync(
        ServerCallContext context,
        int layerId,
        CancellationToken cancellationToken)
        => EnforceReadAccessAsync(context, new ElevationAccessRequest(layerId), cancellationToken);

    public static async Task<AuthorizedElevationLayer> EnforceReadAccessAsync(
        ServerCallContext context,
        ElevationAccessRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var http = context.GetHttpContext();
        if (http is null)
        {
            throw new RpcException(new Status(StatusCode.Internal, "Elevation access context unavailable."));
        }

        var layer = await ResolveRoutableLayerAsync(http, request.LayerId, cancellationToken).ConfigureAwait(false);
        return await AuthorizeAndResolveStorageLayerAsync(
            http,
            layer with { DatasetId = request.DatasetId },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResolvedElevationLayer> ResolveRoutableLayerAsync(
        HttpContext http,
        int layerId,
        CancellationToken cancellationToken)
    {
        var provider = http.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var (publication, resource, service, ambiguityError) = await LayerValidationHelpers.ResolveV2TripleAsync(
            http,
            (snapshot, layerId, ServiceProtocols.Elevation, AuthorizationOperation.Query),
            cancellationToken).ConfigureAwait(false);
        if (ambiguityError is not null)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ambiguityError));
        }

        if (publication is null || resource is null || !snapshot.IsRoutable(publication))
        {
            // Mirror the HTTP elevation surface, which 404s an unknown/retired
            // dataset. A NotFound here also avoids leaking whether a protected
            // layer exists to an unauthorized caller beyond what HTTP reveals.
            throw new RpcException(new Status(StatusCode.NotFound, $"Elevation layer {layerId} not found."));
        }

        return new ResolvedElevationLayer
        {
            LayerId = layerId,
            Snapshot = snapshot,
            Publication = publication,
            Resource = resource,
            Service = service,
        };
    }

    private static async Task<AuthorizedElevationLayer> AuthorizeAndResolveStorageLayerAsync(
        HttpContext http,
        ResolvedElevationLayer layer,
        CancellationToken cancellationToken)
    {
        await EnsureReadAccessAllowedAsync(http, layer, cancellationToken).ConfigureAwait(false);

        // ResolveV2TripleForTenant treats the protocol as a preference and falls back to another
        // publication of the same layer. HTTP elevation returns 404 when Elevation is disabled.
        if (!ServiceProtocols.IsProtocolEnabled(layer.Service, ServiceProtocols.Elevation))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Elevation is not enabled for this service."));
        }

        if (!string.IsNullOrWhiteSpace(layer.DatasetId) && !MatchesDatasetId(layer.DatasetId, layer))
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Elevation layer {layer.LayerId} was not found in dataset '{layer.DatasetId}'."));
        }

        var storageLayerId = layer.Snapshot.ResolveStorageLayerId(layer.Publication, layer.Resource);
        if (!storageLayerId.HasValue)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Elevation layer {layer.LayerId} not found."));
        }

        return new AuthorizedElevationLayer(layer.Resource, storageLayerId.Value);
    }

    private static bool MatchesDatasetId(string datasetId, ResolvedElevationLayer layer)
    {
        if (string.Equals(datasetId, layer.Resource.Metadata.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(datasetId, layer.Service?.Metadata.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(datasetId, layer.Publication.Metadata.Id, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(layer.Publication.Metadata.Name)
                && string.Equals(datasetId, layer.Publication.Metadata.Name, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(layer.Resource.Metadata.Name)
                && string.Equals(datasetId, layer.Resource.Metadata.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return int.TryParse(datasetId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLayerId)
            && (parsedLayerId == layer.LayerId || parsedLayerId == layer.Publication.LayerIndex);
    }

    private static async Task EnsureReadAccessAllowedAsync(
        HttpContext http,
        ResolvedElevationLayer layer,
        CancellationToken cancellationToken)
    {
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            http,
            layer.Resource,
            layer.Service,
            AccessPolicyHelpers.DefaultOperationForScope(AccessScope.Read),
            cancellationToken).ConfigureAwait(false);

        if (!decision.IsAllowed)
        {
            var status = decision.RequiresAuthentication
                ? StatusCode.Unauthenticated
                : StatusCode.PermissionDenied;
            throw new RpcException(new Status(
                status,
                decision.FailureReason ?? "Access to this elevation layer is denied."));
        }
    }
}
