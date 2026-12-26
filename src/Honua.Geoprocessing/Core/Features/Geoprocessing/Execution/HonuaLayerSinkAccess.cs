// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing.Execution;

internal sealed record HonuaLayerSinkDestination(string Schema, string Table, HonuaLayerLoadMode LoadMode);

internal sealed record HonuaLayerSinkAccessRequest
{
    public required IServiceProvider Services { get; init; }

    public required ClaimsPrincipal Principal { get; init; }

    public required HonuaLayerSinkDestination Destination { get; init; }

    public RbacOptions? RbacOptions { get; init; }
}

internal static class HonuaLayerSinkAccess
{
    internal static HonuaLayerSinkDestination ParseDestination(IReadOnlyDictionary<string, string> parameters)
    {
        var inputs = new StepInputReader(parameters);
        var schema = SinkFeatureEncoder.Identifier(inputs.GetOrDefault("schema", "public"));
        var table = SinkFeatureEncoder.Identifier(inputs.Require("layer"));
        if (inputs.TryGet("geometryColumn", out var requestedGeometryColumn))
        {
            _ = SinkFeatureEncoder.Identifier(requestedGeometryColumn!);
        }

        _ = inputs.OptionalSrid("targetSrid");
        var loadMode = ParseLoadMode(inputs.GetOrDefault("loadMode", "append"));
        var keyFields = ParseKeyFields(inputs.GetOrDefault("keyFields", string.Empty));
        if (loadMode == HonuaLayerLoadMode.Upsert && keyFields.Count == 0)
        {
            throw new TransformInputException("loadMode 'upsert' requires a non-empty 'keyFields' list.");
        }

        return new HonuaLayerSinkDestination(schema, table, loadMode);
    }

    internal static async Task<string?> FindDenialAsync(
        HonuaLayerSinkAccessRequest request,
        CancellationToken cancellationToken)
    {
        var metadataProvider = request.Services.GetService<IMetadataV2GraphProvider>();
        if (metadataProvider is null)
        {
            return $"{HonuaLayerSinkExecutor.HandledProcessId} requires the catalog metadata provider, which is not configured in this deployment.";
        }

        var snapshot = await metadataProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var destination = request.Destination;

        // Resolve existing destinations to stable catalog resources and authorize against all of them,
        // rather than trusting the caller-supplied text: two different (schema, table) pairs can
        // never be treated as the same target, and the same pair always resolves to the same bound
        // catalog layers for the lifetime of this check.
        var existingLayers = CatalogLayerWriteAccess.FindExistingLayers(snapshot, destination.Schema, destination.Table);
        if (existingLayers.Count > 0)
        {
            return await FindExistingLayersDenialAsync(request, existingLayers, cancellationToken)
                .ConfigureAwait(false);
        }

        // No existing catalog layer resolves to this destination: this is a request to CREATE a
        // brand-new table. Ordinary per-layer write grants say nothing about that authority — an
        // editor of layer A must not be able to conjure layer B into existence in any schema the
        // Postgres role can reach — so creation is governed separately and requires an
        // administrative role.
        var rbacOptions = request.RbacOptions
            ?? request.Services.GetService<IOptions<RbacOptions>>()?.Value
            ?? new RbacOptions();
        return RbacRoleClaims.IsAdmin(request.Principal, rbacOptions, request.Services)
            ? null
            : $"creating a new {HonuaLayerSinkExecutor.HandledProcessId} destination requires an administrative role; target an " +
              "existing authorized catalog layer instead, or have an administrator create it first.";
    }

    private static async Task<string?> FindExistingLayersDenialAsync(
        HonuaLayerSinkAccessRequest request,
        IReadOnlyList<BoundLayer> existingLayers,
        CancellationToken cancellationToken)
    {
        var requiredOperations = RequiredOperations(request.Destination.LoadMode);
        foreach (var existingLayer in existingLayers)
        {
            var denied = await CatalogLayerWriteAccess.FindDeniedOperationAsync(
                new LayerWriteRequest
                {
                    Services = request.Services,
                    Principal = request.Principal,
                    Layer = existingLayer,
                    Operations = requiredOperations
                },
                cancellationToken).ConfigureAwait(false);
            if (denied is { } operation)
            {
                return $"loadMode '{request.Destination.LoadMode.ToString().ToLowerInvariant()}' needs " +
                       $"{operation.ToString().ToLowerInvariant()} permission on every catalog layer bound to this destination.";
            }
        }

        return null;
    }

    internal static AuthorizationOperation[] RequiredOperations(HonuaLayerLoadMode loadMode) => loadMode switch
    {
        HonuaLayerLoadMode.Append => [AuthorizationOperation.Insert],
        HonuaLayerLoadMode.Replace => [AuthorizationOperation.Insert, AuthorizationOperation.Delete],
        _ => [AuthorizationOperation.Insert, AuthorizationOperation.Update],
    };

    internal static HonuaLayerLoadMode ParseLoadMode(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "append" => HonuaLayerLoadMode.Append,
        "replace" => HonuaLayerLoadMode.Replace,
        "upsert" => HonuaLayerLoadMode.Upsert,
        _ => throw new TransformInputException($"loadMode '{raw}' is invalid; expected append, replace, or upsert.")
    };

    internal static List<string> ParseKeyFields(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keys = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            // Key fields are interpolated into JSONB accessors in the sink; validate them.
            keys.Add(SinkFeatureEncoder.Identifier(part));
        }

        return keys;
    }
}
