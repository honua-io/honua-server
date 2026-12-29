// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal sealed record SceneResolveProjectionInput
{
    public required SceneCatalogEntry Entry { get; init; }

    public required SceneCatalogResolution Resolution { get; init; }

    public string? SafeHttpBaseUrl { get; init; }

    public required IReadOnlyList<ResolvedGrpcTileTarget> GrpcTargets { get; init; }

    public required bool EditionEntitled { get; init; }

    public required bool HttpSceneServingPermitted { get; init; }

    public required bool ThreeDTilesDeliveryPermitted { get; init; }

    public bool AllowAccessSessionAffordance { get; init; } = true;
}

internal static class SceneGrpcResolutionMapper
{
    private static readonly string[] ProtectedSchemes = ["Bearer", "ApiKey"];

    public static Proto.ResolveSceneResponse ToResolveSceneResponse(SceneResolveProjectionInput input)
    {
        var resolution = input.Resolution;
        var response = new Proto.ResolveSceneResponse
        {
            SceneId = resolution.SceneId,
            ServingFormat = ToProtoServingFormat(resolution.ServingFormat),
            ContentKind = ToProtoContentKind(resolution.ContentKind),
            Auth = ToProtoAuth(resolution),
        };

        response.Capabilities.AddRange(resolution.Capabilities);

        if (SceneGrpcTargetResolver.NormalizeCredentialFreeHttpBaseUrl(input.SafeHttpBaseUrl) is { } safeBaseUrl)
        {
            var selfLink = SceneCatalog.BuildLinks(input.Entry, safeBaseUrl)[0];
            response.Links.Add(ToProtoLink(selfLink));
            if (input.EditionEntitled)
            {
                AppendHttpEndpoints(response, input);
            }
        }

        if (input.EditionEntitled && CanAdvertiseGrpcTileDelivery(input))
        {
            AppendGrpcTileEndpoints(response, input);
        }

        return response;
    }

    public static Proto.SceneServingFormat ToProtoServingFormat(SceneServingFormat format) => format switch
    {
        SceneServingFormat.ThreeDTiles => Proto.SceneServingFormat.ThreeDTiles,
        SceneServingFormat.QuantizedMesh => Proto.SceneServingFormat.QuantizedMesh,
        SceneServingFormat.Copc => Proto.SceneServingFormat.Copc,
        _ => Proto.SceneServingFormat.Unspecified,
    };

    public static Proto.SceneContentKind ToProtoContentKind(SceneContentKind kind) => kind switch
    {
        SceneContentKind.Mesh => Proto.SceneContentKind.ThreeDObject,
        SceneContentKind.Buildings => Proto.SceneContentKind.Building,
        SceneContentKind.PointCloud => Proto.SceneContentKind.PointCloud,
        SceneContentKind.Terrain => Proto.SceneContentKind.Terrain,
        SceneContentKind.Vector3D => Proto.SceneContentKind.Vector3D,
        _ => Proto.SceneContentKind.Unclassified,
    };

    public static Proto.SceneEndpointFormat ToProtoEndpointFormat(string endpointFormat) => endpointFormat switch
    {
        SceneServingProjection.ThreeDTilesWireFormat => Proto.SceneEndpointFormat.ThreeDTiles,
        SceneServingProjection.I3sWireFormat => Proto.SceneEndpointFormat.I3S,
        SceneServingProjection.QuantizedMeshWireFormat => Proto.SceneEndpointFormat.QuantizedMesh,
        SceneServingProjection.CopcWireFormat => Proto.SceneEndpointFormat.Copc,
        _ => Proto.SceneEndpointFormat.Unspecified,
    };

    public static Proto.SceneAuthRequirement ToProtoAuth(SceneCatalogEntry entry)
    {
        var auth = new Proto.SceneAuthRequirement
        {
            RequiresAuthentication = entry.RequiresAuthentication,
        };

        if (entry.RequiresAuthentication)
        {
            auth.Schemes.AddRange(ProtectedSchemes);
        }

        return auth;
    }

    public static Proto.SceneLink ToProtoLink(SceneCatalogLink link)
        => new()
        {
            Rel = link.Rel,
            Href = link.Href,
            MediaType = link.Type ?? string.Empty,
            Title = link.Title ?? string.Empty,
        };

    private static void AppendHttpEndpoints(Proto.ResolveSceneResponse response, SceneResolveProjectionInput input)
    {
        var resolution = input.Resolution;
        foreach (var endpoint in resolution.Endpoints)
        {
            if (!input.HttpSceneServingPermitted && IsSceneEndpointsBackedFormat(endpoint.EndpointFormat))
            {
                continue;
            }

            if (SceneGrpcTargetResolver.NormalizeCredentialFreeHttpBaseUrl(endpoint.Url) is null)
            {
                continue;
            }

            var httpEndpoint = ToHttpEndpoint(resolution, endpoint);
            if (input.AllowAccessSessionAffordance)
            {
                AttachAccessSession(httpEndpoint.Http, endpoint);
            }

            response.Endpoints.Add(httpEndpoint);
        }
    }

    private static bool IsSceneEndpointsBackedFormat(string endpointFormat)
        => string.Equals(endpointFormat, SceneServingProjection.ThreeDTilesWireFormat, StringComparison.Ordinal)
            || string.Equals(endpointFormat, SceneServingProjection.CopcWireFormat, StringComparison.Ordinal);

    private static void AppendGrpcTileEndpoints(Proto.ResolveSceneResponse response, SceneResolveProjectionInput input)
    {
        var resolution = input.Resolution;
        foreach (var target in input.GrpcTargets)
        {
            response.Endpoints.Add(ToGrpcTileEndpoint(resolution, target));
        }
    }

    private static bool CanAdvertiseGrpcTileDelivery(SceneResolveProjectionInput input)
    {
        if (!input.ThreeDTilesDeliveryPermitted || input.GrpcTargets.Count == 0)
        {
            return false;
        }

        return input.Resolution.Endpoints.Any(static endpoint =>
            string.Equals(endpoint.EndpointFormat, SceneServingProjection.ThreeDTilesWireFormat, StringComparison.Ordinal));
    }

    private static Proto.ResolvedSceneEndpoint ToHttpEndpoint(
        SceneCatalogResolution resolution,
        SceneCatalogEndpoint endpoint)
        => new()
        {
            EndpointId = $"{resolution.SceneId}:{endpoint.EndpointFormat}:http",
            EndpointFormat = ToProtoEndpointFormat(endpoint.EndpointFormat),
            MediaType = endpoint.MediaType ?? string.Empty,
            Auth = ToProtoAuth(endpoint, resolution.AuthSchemes),
            Http = new Proto.SceneHttpDelivery { Url = endpoint.Url },
        };

    private static void AttachAccessSession(Proto.SceneHttpDelivery httpDelivery, SceneCatalogEndpoint endpoint)
    {
        if (endpoint.RequiresAuthentication
            && endpoint.AccessSession is { } session
            && SceneGrpcTargetResolver.NormalizeCredentialFreeHttpBaseUrl(session.Href) is not null)
        {
            httpDelivery.AccessSession = new Proto.SceneAccessSessionAffordance
            {
                Href = session.Href,
                Method = session.Method,
            };
        }
    }

    private static Proto.ResolvedSceneEndpoint ToGrpcTileEndpoint(
        SceneCatalogResolution resolution,
        ResolvedGrpcTileTarget target)
    {
        return new Proto.ResolvedSceneEndpoint
        {
            EndpointId = $"{resolution.SceneId}:{SceneServingProjection.ThreeDTilesWireFormat}:{target.EndpointSuffix}",
            EndpointFormat = Proto.SceneEndpointFormat.ThreeDTiles,
            MediaType = target.MediaType,
            Auth = ToProtoAuth(resolution),
            GrpcTile = new Proto.SceneGrpcTileDelivery
            {
                TargetUri = target.TargetUri,
                Authority = target.Authority,
                TransportProfile = target.TransportProfile,
                TlsRequired = target.TlsRequired,
                ServiceName = SceneGrpcTargetResolver.TileServiceName,
                SceneId = resolution.SceneId,
                GetTile = new Proto.SceneGrpcOperation
                {
                    FullMethodName = SceneGrpcTargetResolver.GetTileFullMethodName,
                    CallShape = Proto.SceneGrpcCallShape.Unary,
                },
                StreamTiles = new Proto.SceneGrpcOperation
                {
                    FullMethodName = SceneGrpcTargetResolver.StreamTilesFullMethodName,
                    CallShape = Proto.SceneGrpcCallShape.ServerStreaming,
                },
            },
        };
    }

    private static Proto.SceneAuthRequirement ToProtoAuth(SceneCatalogResolution resolution)
    {
        var auth = new Proto.SceneAuthRequirement
        {
            RequiresAuthentication = resolution.RequiresAuthentication,
        };

        if (resolution.RequiresAuthentication)
        {
            auth.Schemes.AddRange(resolution.AuthSchemes);
        }

        return auth;
    }

    private static Proto.SceneAuthRequirement ToProtoAuth(
        SceneCatalogEndpoint endpoint,
        IReadOnlyList<string> schemes)
    {
        var auth = new Proto.SceneAuthRequirement
        {
            RequiresAuthentication = endpoint.RequiresAuthentication,
        };

        if (endpoint.RequiresAuthentication)
        {
            auth.Schemes.AddRange(schemes);
        }

        return auth;
    }
}
