// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene.Assets;

namespace Honua.Scene;

internal static class I3sNodeStore
{
    public static I3sNodePages ReadNodePages(SceneDataset scene, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!SceneAssetResolver.TryResolve(scene, scene.TilesetFileName, out var resolved, out _))
        {
            return I3sNodePages.None;
        }

        try
        {
            var json = new SceneJsonBudget(cancellationToken).Admit(SceneJsonBudget.ReadFile(resolved.File.FullName));
            var tileset = JsonSerializer.Deserialize(json.Span, TilesetJsonContext.Default.TilesetDocument);
            return tileset is null ? I3sNodePages.None : new I3sNodePages(I3sNodePageProjector.BuildPages(tileset), LimitExceeded: null);
        }
        catch (InvalidDataException exception)
        {
            return new I3sNodePages([], exception.Message);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return I3sNodePages.None;
        }
    }
}

internal sealed record I3sNodePages(IReadOnlyList<I3sNodePageDocument> Pages, string? LimitExceeded)
{
    public static readonly I3sNodePages None = new([], LimitExceeded: null);
}
