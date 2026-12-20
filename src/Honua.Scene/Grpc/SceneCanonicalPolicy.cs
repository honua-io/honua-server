// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Licensing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Scene.Grpc;

internal readonly record struct ScenePolicyContext(
    ServerCallContext CallContext,
    ISceneDatasetRegistry Registry,
    IConfiguration? Configuration);

internal sealed record AuthorizedScene
{
    public required ResolvedScene Scene { get; init; }

    public required SceneCatalogEntry Entry { get; init; }

    public string? EditionGate { get; init; }

    public required bool EditionEntitled { get; init; }

    public required bool HttpSceneServingPermitted { get; init; }

    public required bool ThreeDTilesDeliveryPermitted { get; init; }

    public string? SuppressionReason { get; init; }
}

internal sealed record SceneDeliveryPolicyInput
{
    public required SceneCatalogEntry Entry { get; init; }

    public string? EditionGate { get; init; }

    public IConfiguration? Configuration { get; init; }

    public IServiceProvider? Services { get; init; }
}

internal static class SceneCanonicalPolicy
{
    internal const string ThreeDTilesCapabilityKey = "serve.3d-tiles-scene";

    public static async Task<AuthorizedScene> AuthorizeReadAsync(
        string sceneId,
        ScenePolicyContext policyContext)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "scene_id is required."));
        }

        var services = policyContext.CallContext.GetHttpContext()?.RequestServices;
        var registration = services?.GetService<ISceneRegistrationService>();
        var configuration = policyContext.Configuration ?? services?.GetService<IConfiguration>();

        var resolved = await SceneCatalog
            .FindActiveAsync(sceneId, registration, policyContext.Registry, policyContext.CallContext.CancellationToken)
            .ConfigureAwait(false);
        if (resolved is not { } scene)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Scene '{sceneId}' was not found."));
        }

        SceneAccessGuard.EnforceReadAccess(policyContext.CallContext, scene.AccessPolicy);

        return BuildAuthorizedScene(scene, configuration, services);
    }

    private static AuthorizedScene BuildAuthorizedScene(
        ResolvedScene scene,
        IConfiguration? configuration,
        IServiceProvider? services)
    {
        var entry = SceneCatalog.ToEntry(scene);
        var editionGate = scene.Record?.EditionGate;
        var editionEntitled = IsEditionGateSatisfied(services, editionGate);
        var httpSceneServingPermitted = editionEntitled && IsSceneServingCapabilityEnabled(configuration);
        var (permitted, reason) = EvaluateThreeDTilesDelivery(new SceneDeliveryPolicyInput
        {
            Entry = entry,
            EditionGate = editionGate,
            Configuration = configuration,
            Services = services,
        });

        return new AuthorizedScene
        {
            Scene = scene,
            Entry = entry,
            EditionGate = editionGate,
            EditionEntitled = editionEntitled,
            HttpSceneServingPermitted = httpSceneServingPermitted,
            ThreeDTilesDeliveryPermitted = permitted,
            SuppressionReason = reason,
        };
    }

    public static async Task<SceneDataset> AuthorizeTileDeliveryAsync(
        string sceneId,
        ScenePolicyContext policyContext)
    {
        var authorized = await AuthorizeReadAsync(sceneId, policyContext).ConfigureAwait(false);
        if (!authorized.ThreeDTilesDeliveryPermitted)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                authorized.SuppressionReason ?? "TileService delivery is not available for this scene."));
        }

        var dataset = authorized.Scene.Scene
            ?? await policyContext.Registry
                .FindAsync(sceneId, policyContext.CallContext.CancellationToken)
                .ConfigureAwait(false);
        if (dataset is null)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Scene '{sceneId}' was not found."));
        }

        if (SceneServingProjection.ResolveServingFormat(dataset) != SceneServingFormat.ThreeDTiles)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                "TileService delivery is only available for 3D Tiles scenes."));
        }

        return dataset;
    }

    internal static (bool Permitted, string? SuppressionReason) EvaluateThreeDTilesDelivery(
        SceneDeliveryPolicyInput input)
    {
        if (input.Entry.ServingFormat != SceneServingFormat.ThreeDTiles)
        {
            return (false, "TileService delivery is only available for 3D Tiles scenes.");
        }

        if (!IsSceneServingCapabilityEnabled(input.Configuration))
        {
            return (false, "3D Tiles scene delivery is disabled by server capability policy.");
        }

        if (!IsEditionGateSatisfied(input.Services, input.EditionGate))
        {
            return (false, "Scene edition entitlement requirements are not met.");
        }

        return (true, null);
    }

    internal static bool IsSceneServingCapabilityEnabled(IConfiguration? configuration)
        => configuration is null
            || CapabilityFlagOptions.IsExperimentalEnabled(configuration, ThreeDTilesCapabilityKey);

    internal static bool IsEditionGateSatisfied(IServiceProvider? services, string? editionGate)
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

        if (services is null)
        {
            return false;
        }

        if (ParseRequiredEdition(normalized) is { } requiredEdition)
        {
            return HasActiveEdition(services, requiredEdition);
        }

        return LicenseGate.CheckEntitlement(services, normalized).IsActive;
    }

    private static HonuaEdition? ParseRequiredEdition(string normalized) => normalized switch
    {
        "pro" => HonuaEdition.Pro,
        "enterprise" => HonuaEdition.Enterprise,
        _ => null,
    };

    private static bool HasActiveEdition(IServiceProvider services, HonuaEdition requiredEdition)
    {
        var entitlementService = services.GetService<ILicenseEntitlementService>();
        if (entitlementService is not null)
        {
            var snapshot = entitlementService.GetSnapshot();
            return snapshot.Mode == LicenseMode.Disabled
                || (snapshot.Edition >= requiredEdition && snapshot.ValidationState == LicenseValidationState.Valid);
        }

        var statusProvider = services.GetService<ILicenseStatusProvider>();
        if (statusProvider is not null)
        {
            var status = statusProvider.GetCurrentStatus();
            return status.Mode == LicenseMode.Disabled
                || (status.Edition >= requiredEdition && status.IsValid);
        }

        return false;
    }
}
