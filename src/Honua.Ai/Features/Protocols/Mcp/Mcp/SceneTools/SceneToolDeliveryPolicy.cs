// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Licensing;

namespace Honua.Ai.Protocols.Mcp.SceneTools;

internal sealed class SceneDeliveryRequest
{
    public required IServiceProvider Services { get; init; }

    public required string SceneId { get; init; }

    public required SceneCatalogResolution Resolution { get; init; }

    public required CancellationToken CancellationToken { get; init; }
}

internal static class SceneToolDeliveryPolicy
{
    private const string ThreeDTilesCapabilityKey = "serve.3d-tiles-scene";

    public static async Task<SceneCatalogResolution> ApplyAsync(SceneDeliveryRequest request)
    {
        var registration = request.Services.GetService<ISceneRegistrationService>();
        var record = registration is null
            ? null
            : await registration.GetBySceneIdAsync(request.SceneId, request.CancellationToken).ConfigureAwait(false);
        if (!IsEditionGateSatisfied(request.Services, record?.EditionGate))
        {
            return request.Resolution with
            {
                TilesetUrl = null,
                Endpoints = [],
                Capabilities = [],
            };
        }

        var sceneServingEnabled = IsSceneServingEnabled(request.Services);
        var permittedEndpoints = sceneServingEnabled
            ? request.Resolution.Endpoints
            : ExcludeSceneEndpointsBackedFormats(request.Resolution.Endpoints);
        var permittedCapabilities = sceneServingEnabled
            ? request.Resolution.Capabilities
            : ExcludeSceneEndpointsBackedCapabilities(request.Resolution.Capabilities);
        var hasThreeDTiles = HasThreeDTilesEndpoint(permittedEndpoints);

        return request.Resolution with
        {
            TilesetUrl = hasThreeDTiles ? request.Resolution.TilesetUrl : null,
            Endpoints = permittedEndpoints,
            Capabilities = permittedCapabilities,
        };
    }

    public static IReadOnlyList<SceneCatalogLink> FilterLinks(
        IReadOnlyList<SceneCatalogLink> links,
        SceneCatalogResolution resolution)
        => resolution.Endpoints.Count > 0
            ? links
            : links.Where(static link => string.Equals(link.Rel, "self", StringComparison.Ordinal)).ToArray();

    private static bool IsSceneServingEnabled(IServiceProvider services)
    {
        var configuration = services.GetService<IConfiguration>();
        return configuration is null
            || CapabilityFlagOptions.IsExperimentalEnabled(configuration, ThreeDTilesCapabilityKey);
    }

    private static bool HasThreeDTilesEndpoint(IReadOnlyList<SceneCatalogEndpoint> endpoints)
        => endpoints.Any(static endpoint =>
            string.Equals(
                endpoint.EndpointFormat,
                SceneServingProjection.ThreeDTilesWireFormat,
                StringComparison.Ordinal));

    private static SceneCatalogEndpoint[] ExcludeSceneEndpointsBackedFormats(
        IReadOnlyList<SceneCatalogEndpoint> endpoints)
        => endpoints
            .Where(static endpoint => !IsSceneEndpointsBackedFormat(endpoint.EndpointFormat))
            .ToArray();

    private static string[] ExcludeSceneEndpointsBackedCapabilities(
        IReadOnlyList<string> capabilities)
        => capabilities
            .Where(static capability => !IsSceneEndpointsBackedFormat(capability))
            .ToArray();

    private static bool IsSceneEndpointsBackedFormat(string format)
        => string.Equals(format, SceneServingProjection.ThreeDTilesWireFormat, StringComparison.Ordinal)
            || string.Equals(format, SceneServingProjection.CopcWireFormat, StringComparison.Ordinal);

    private static bool IsEditionGateSatisfied(IServiceProvider services, string? editionGate)
    {
        if (string.IsNullOrWhiteSpace(editionGate))
        {
            return true;
        }

        var normalized = editionGate.Trim().ToLowerInvariant();
        if (string.Equals(normalized, "community", StringComparison.Ordinal))
        {
            return true;
        }

        HonuaEdition? requiredEdition = normalized switch
        {
            "pro" => HonuaEdition.Pro,
            "enterprise" => HonuaEdition.Enterprise,
            _ => null,
        };
        return requiredEdition is { } edition
            ? LicenseGate.HasActiveEdition(services, edition)
            : LicenseGate.CheckEntitlement(services, normalized).IsActive;
    }
}
