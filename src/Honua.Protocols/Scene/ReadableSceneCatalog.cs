// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Scene;

// The scenes a caller may read. Every public discovery surface reads the catalog through here,
// so no surface can show a scene that another one refuses.
internal static class ReadableSceneCatalog
{
    internal static async Task<IReadOnlyList<ResolvedScene>> ListAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var catalog = await SceneCatalog
            .ListActiveAsync(
                services.GetService<ISceneRegistrationService>(),
                services.GetRequiredService<ISceneDatasetRegistry>(),
                services.GetRequiredService<IOptions<SceneDatasetOptions>>().Value,
                cancellationToken)
            .ConfigureAwait(false);

        return catalog.Where(scene => SceneReadAccess.IsReadable(context, scene.AccessPolicy)).ToArray();
    }

    internal static async Task<(ResolvedScene? Scene, IResult? Denied)> FindAsync(
        string sceneId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var scene = await SceneCatalog
            .FindActiveAsync(
                sceneId,
                services.GetService<ISceneRegistrationService>(),
                services.GetRequiredService<ISceneDatasetRegistry>(),
                cancellationToken)
            .ConfigureAwait(false);

        return scene is { } resolved
            ? (resolved, RequireReadAccess(context, resolved))
            : (null, StandardErrorHelpers.CreateNotFound(context, "Scene was not found."));
    }

    private static IResult? RequireReadAccess(HttpContext context, ResolvedScene scene)
        => scene.AccessPolicy is { } accessPolicy
            ? AccessPolicyHelpers.CreateAccessDeniedResult(context, SceneReadAccess.Evaluate(context, accessPolicy))
            : null;
}
