// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene.Assets;

namespace Honua.Protocols.Scene;

internal sealed class OpenUsdManifestReadRequest
{
    public required SceneDataset Scene { get; init; }
    public OpenUsdSceneManifestReader.SceneDatasetRecordView? Record { get; init; }
    public required string ManifestUrl { get; init; }
    public required string TilesetUrl { get; init; }
    public string? AccessEnvelopeUrl { get; init; }
    public ISceneObjectOriginReader? OriginReader { get; init; }
}

internal sealed class OpenUsdAssetOpenRequest
{
    public required SceneDataset Scene { get; init; }
    public required string RelativeUri { get; init; }
    public ISceneObjectOriginReader? OriginReader { get; init; }
    public required string NotFoundReason { get; init; }
    public required string NotFoundMessage { get; init; }
    public required string InvalidPathMessage { get; init; }
}

internal static class OpenUsdSceneAssetReader
{
    public static async Task<OpenUsdTilesetManifestInput> ReadTilesetAsync(
        OpenUsdManifestReadRequest request,
        CancellationToken cancellationToken)
    {
        await using var stream = await OpenJsonAssetAsync(new OpenUsdAssetOpenRequest
        {
            Scene = request.Scene,
            RelativeUri = request.Scene.TilesetFileName,
            OriginReader = request.OriginReader,
            NotFoundReason = "tileset_not_found",
            NotFoundMessage = "Scene tileset.json was not found.",
            InvalidPathMessage = "Scene tileset path is invalid.",
        }, cancellationToken).ConfigureAwait(false);

        OpenUsdTilesetManifestInput? tileset;
        try
        {
            tileset = await JsonSerializer.DeserializeAsync(
                stream,
                OpenUsdSceneJsonContext.Default.OpenUsdTilesetManifestInput,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new OpenUsdManifestValidationException(
                "tileset_json_invalid",
                "Scene tileset.json could not be parsed.",
                ex);
        }

        return tileset ?? throw new OpenUsdManifestValidationException(
            "tileset_json_empty",
            "Scene tileset.json was empty.");
    }

    public static async Task<Stream> OpenJsonAssetAsync(
        OpenUsdAssetOpenRequest request,
        CancellationToken cancellationToken)
    {
        if (request.OriginReader is not null && request.OriginReader.IsObjectStoreAuthoritative(request.Scene))
        {
            return await OpenOriginJsonStreamAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (SceneAssetResolver.TryResolve(request.Scene, request.RelativeUri, out var localAsset, out var localError))
        {
            return localAsset.File.OpenRead();
        }

        if (localError == SceneAssetResolutionError.NotFound && request.OriginReader is not null)
        {
            return await OpenOriginJsonStreamAsync(request, cancellationToken).ConfigureAwait(false);
        }

        throw new OpenUsdManifestValidationException(
            request.NotFoundReason,
            localError == SceneAssetResolutionError.NotFound ? request.NotFoundMessage : request.InvalidPathMessage);
    }

    private static async Task<Stream> OpenOriginJsonStreamAsync(
        OpenUsdAssetOpenRequest request,
        CancellationToken cancellationToken)
    {
        var originReader = request.OriginReader!;
        var metadata = await originReader
            .GetMetadataAsync(request.Scene, request.RelativeUri, cancellationToken)
            .ConfigureAwait(false);
        if (metadata is null)
        {
            throw new OpenUsdManifestValidationException(request.NotFoundReason, request.NotFoundMessage);
        }

        var read = await originReader
            .OpenReadAsync(request.Scene, metadata, range: null, cancellationToken)
            .ConfigureAwait(false);
        if (read is not { Status: SceneObjectAssetReadStatus.Found, Content: { } content })
        {
            read.Dispose();
            throw new OpenUsdManifestValidationException(request.NotFoundReason, request.NotFoundMessage);
        }

        return content;
    }
}
