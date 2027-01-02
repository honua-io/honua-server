// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Scene.Assets;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Domain = Honua.Core.Features.Scene.Domain;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

[BindServiceMethod(typeof(HonuaTileServiceBinding), nameof(HonuaTileServiceBinding.BindService))]
internal sealed partial class HonuaTileGrpcService : Proto.TileService.TileServiceBase
{
    private const int CatalogCacheCapacity = 64;

    private const int DefaultGrpcSendMessageSize = 16 * 1024 * 1024;

    private const long AbsoluteMaxTileContentBytes = 256L * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, SceneTileCatalogCacheEntry> CatalogCache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim[] CatalogLoadGates = Enumerable.Range(0, CatalogCacheCapacity).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly ISceneDatasetRegistry _registry;
    private readonly ILogger<HonuaTileGrpcService> _logger;
    private readonly IConfiguration? _configuration;
    private readonly ISceneAssetHydrator? _hydrator;

    private readonly long _maxTileContentBytes;

    public HonuaTileGrpcService(
        ISceneDatasetRegistry registry,
        ILogger<HonuaTileGrpcService> logger,
        IConfiguration? configuration = null,
        ISceneAssetHydrator? hydrator = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);

        _registry = registry;
        _logger = logger;
        _configuration = configuration;
        _hydrator = hydrator;

        // Clamp the tile pre-read size check to the actual gRPC send budget so
        // the FileInfo guard rejects tiles that the gRPC layer would reject
        // anyway, rather than reading up to ~512 MiB (2x 256 MiB) into managed
        // memory only to get ResourceExhausted at send time.
        var configuredSendSize = (configuration is null ? null : configuration.GetValue<int?>("Grpc:MaxSendMessageSize"))
            ?? DefaultGrpcSendMessageSize;
        _maxTileContentBytes = Math.Min(AbsoluteMaxTileContentBytes, configuredSendSize);
    }

    public override async Task<Proto.GetTileResponse> GetTile(
        Proto.GetTileRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(request.NodeId))
        {
            Log.InvalidArgument(_logger, SceneGrpcTelemetry.GetTileOperation, request.SceneId, "node_id is required.");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "node_id is required."));
        }

        using var activity = HonuaTelemetry.StartActivity(SceneGrpcTelemetry.GetTileActivity);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneGrpcTelemetry.GetTileOperation);
        activity?.SetTag(SceneGrpcTelemetry.SceneIdTag, request.SceneId);
        activity?.SetTag(SceneGrpcTelemetry.NodeIdTag, request.NodeId);

        var location = await ResolveSceneAsync(request.SceneId, SceneGrpcTelemetry.GetTileOperation, context).ConfigureAwait(false);
        var catalog = await LoadCatalogAsync(location, context.CancellationToken).ConfigureAwait(false);

        if (!catalog.ById.TryGetValue(request.NodeId, out var entry))
        {
            Log.TileNodeNotFound(_logger, SceneGrpcTelemetry.GetTileOperation, request.SceneId, request.NodeId);
            throw new RpcException(new Status(StatusCode.NotFound, $"Tile node '{request.NodeId}' was not found in scene '{request.SceneId}'."));
        }

        var tile = await BuildTileAsync(entry, location.AssetRoot, _maxTileContentBytes, context.CancellationToken).ConfigureAwait(false);
        activity?.SetTag(SceneGrpcTelemetry.TileBytesTag, tile.Content.Length);
        return new Proto.GetTileResponse { Tile = tile };
    }

    public override async Task StreamTiles(
        Proto.StreamTilesRequest request,
        IServerStreamWriter<Proto.Tile> responseStream,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);

        using var activity = HonuaTelemetry.StartActivity(SceneGrpcTelemetry.StreamTilesActivity);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneGrpcTelemetry.StreamTilesOperation);
        activity?.SetTag(SceneGrpcTelemetry.SceneIdTag, request.SceneId);

        var location = await ResolveSceneAsync(request.SceneId, SceneGrpcTelemetry.StreamTilesOperation, context).ConfigureAwait(false);
        var catalog = await LoadCatalogAsync(location, context.CancellationToken).ConfigureAwait(false);

        var streamedTiles = 0;
        var streamedBytes = 0L;
        foreach (var entry in catalog.Entries)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            // Only nodes that carry a payload are streamable.
            if (string.IsNullOrEmpty(GetContentUri(entry)))
            {
                continue;
            }

            if (entry.Lod < request.MinLod)
            {
                continue;
            }

            if (request.MaxLod > 0 && entry.Lod > request.MaxLod)
            {
                continue;
            }

            if (request.MaxGeometricError > 0 && entry.Node.GeometricError > request.MaxGeometricError)
            {
                continue;
            }

            if (!SceneTileCatalog.IntersectsExtent(entry.Node, request.Extent))
            {
                continue;
            }

            var tile = await BuildTileAsync(entry, location.AssetRoot, _maxTileContentBytes, context.CancellationToken).ConfigureAwait(false);
            await responseStream.WriteAsync(tile, context.CancellationToken).ConfigureAwait(false);
            streamedTiles++;
            streamedBytes += tile.Content.Length;
        }

        activity?.SetTag(SceneGrpcTelemetry.TileCountTag, streamedTiles);
        activity?.SetTag(SceneGrpcTelemetry.TileBytesTag, streamedBytes);
    }

    private static async Task<Proto.Tile> BuildTileAsync(SceneTileEntry entry, string assetRoot, long maxContentBytes, CancellationToken cancellationToken)
    {
        var tile = new Proto.Tile
        {
            Node = SceneTileCatalog.ToProtoNode(entry),
            ContentType = Proto.TileContentType.Unspecified,
            Content = ByteString.Empty,
        };

        var uri = GetContentUri(entry);
        if (string.IsNullOrEmpty(uri))
        {
            return tile;
        }

        if (!TryResolveAssetFile(assetRoot, uri, out var fullPath))
        {
            throw new RpcException(new Status(
                StatusCode.NotFound,
                $"Tile content '{uri}' for node '{entry.NodeId}' was not found."));
        }

        // Stat the file before reading: the whole payload is buffered (and copied
        // again by ByteString.CopyFrom), so cap it to the effective gRPC send
        // budget to avoid an unbounded ~2x allocation from an oversized or
        // corrupted on-disk tile that would fail at send time anyway.
        var info = new FileInfo(fullPath);
        if (info.Exists && info.Length > maxContentBytes)
        {
            throw new RpcException(new Status(
                StatusCode.ResourceExhausted,
                $"Tile content '{uri}' for node '{entry.NodeId}' exceeds the maximum tile size of {maxContentBytes} bytes."));
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file was removed between the FileInfo stat and the read (e.g.
            // a publish promotion cleaned up a stale directory). Return NotFound
            // so the status code matches the resolve-failure path rather than
            // mapping to an opaque 5xx via the gRPC exception interceptor.
            throw new RpcException(new Status(
                StatusCode.NotFound,
                $"Tile content '{uri}' for node '{entry.NodeId}' was not found."));
        }

        tile.ContentType = SceneTileCatalog.ContentTypeFromUri(uri);
        tile.Content = ByteString.CopyFrom(bytes);
        return tile;
    }

    private async Task<SceneLocation> ResolveSceneAsync(string sceneId, string operation, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            Log.InvalidArgument(_logger, operation, sceneId, "scene_id is required.");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "scene_id is required."));
        }

        try
        {
            var scene = await SceneCanonicalPolicy
                .AuthorizeTileDeliveryAsync(sceneId, new ScenePolicyContext(context, _registry, _configuration))
                .ConfigureAwait(false);
            if (_hydrator is not null)
            {
                await _hydrator.EnsureLocalAsync(scene, context.CancellationToken).ConfigureAwait(false);
            }

            return new SceneLocation(scene.AssetRoot, scene.TilesetFileName);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            Log.SceneNotFound(_logger, operation, sceneId);
            throw;
        }
    }

    private static string? GetContentUri(SceneTileEntry entry)
        => entry.ContentUri;

    private static bool AreSourceTimestampsUnchanged(IReadOnlyDictionary<string, DateTime> sourceTimestamps)
    {
        foreach (var (path, recordedUtc) in sourceTimestamps)
        {
            try
            {
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) != recordedUtc)
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record NestedLoadState(string AssetRoot, Dictionary<string, DateTime> SourceTimestamps);

    private static async Task<SceneTileCatalogCacheEntry> LoadCatalogAsync(SceneLocation location, CancellationToken cancellationToken)
    {
        if (!TryResolveAssetFile(location.AssetRoot, location.TilesetFileName, out var tilesetPath))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Scene tileset was not found."));
        }

        var lastWriteUtc = ReadLastWriteUtcOrThrow(tilesetPath, "Scene tileset was not found.");
        if (CatalogCache.TryGetValue(tilesetPath, out var cached)
            && AreSourceTimestampsUnchanged(cached.SourceTimestamps))
        {
            return cached;
        }

        var gate = CatalogLoadGates[(StringComparer.Ordinal.GetHashCode(tilesetPath) & int.MaxValue) % CatalogLoadGates.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CatalogCache.TryGetValue(tilesetPath, out cached)
                && AreSourceTimestampsUnchanged(cached.SourceTimestamps))
            {
                return cached;
            }

            var built = await BuildCatalogCacheEntryAsync(location, (tilesetPath, lastWriteUtc), cancellationToken).ConfigureAwait(false);
            if (CatalogCache.Count >= CatalogCacheCapacity)
            {
                CatalogCache.Clear();
            }

            CatalogCache[tilesetPath] = built;
            return built;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<SceneTileCatalogCacheEntry> BuildCatalogCacheEntryAsync(
        SceneLocation location,
        (string Path, DateTime LastWriteUtc) rootFile,
        CancellationToken cancellationToken)
    {
        var sourceTimestamps = new Dictionary<string, DateTime>(StringComparer.Ordinal)
        {
            [rootFile.Path] = rootFile.LastWriteUtc,
        };
        var state = new NestedLoadState(location.AssetRoot, sourceTimestamps);
        var document = await LoadTilesetAsync(rootFile.Path, cancellationToken).ConfigureAwait(false);
        var options = new NestedTilesetLoadOptions(
            location.TilesetFileName,
            (nestedUri, ct) => LoadNestedTilesetAsync(nestedUri, state, ct));
        var entries = await BuildEntriesOrThrowAsync(document, options, cancellationToken).ConfigureAwait(false);
        var byId = new Dictionary<string, SceneTileEntry>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            byId[entry.NodeId] = entry;
        }

        return new SceneTileCatalogCacheEntry(entries, byId, sourceTimestamps);
    }

    private static async Task<IReadOnlyList<SceneTileEntry>> BuildEntriesOrThrowAsync(
        Domain.TilesetDocument document,
        NestedTilesetLoadOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SceneTileCatalog.BuildAsync(document, options, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
        catch (TileTransformNotSupportedException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
    }

    private static DateTime ReadLastWriteUtcOrThrow(string path, string notFoundDetail)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (IOException)
        {
            throw new RpcException(new Status(StatusCode.NotFound, notFoundDetail));
        }
    }

    private static async Task<Domain.TilesetDocument> LoadNestedTilesetAsync(
        string relativeUri,
        NestedLoadState state,
        CancellationToken cancellationToken)
    {
        if (!TryResolveAssetFile(state.AssetRoot, relativeUri, out var nestedPath))
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Nested tileset '{relativeUri}' was not found."));
        }

        state.SourceTimestamps[nestedPath] = ReadLastWriteUtcOrThrow(nestedPath, $"Nested tileset '{relativeUri}' was not found.");
        try
        {
            return await LoadTilesetAsync(nestedPath, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new RpcException(new Status(StatusCode.Internal, $"Nested tileset '{relativeUri}' could not be parsed."));
        }
    }

    private static Task<Domain.TilesetDocument> LoadTilesetAsync(string tilesetPath, CancellationToken cancellationToken)
    {
        try
        {
            var json = new SceneJsonBudget(cancellationToken).Admit(SceneJsonBudget.ReadFile(tilesetPath));
            var document = JsonSerializer.Deserialize(json.Span, Domain.TilesetJsonContext.Default.TilesetDocument);
            if (document is null)
            {
                throw new RpcException(new Status(StatusCode.Internal, "Scene tileset could not be parsed."));
            }

            return Task.FromResult(document);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException && ex is not InvalidDataException)
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Scene tileset was not found."));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            throw new RpcException(new Status(StatusCode.Internal, "Scene tileset could not be parsed."));
        }
    }

    private static bool TryResolveAssetFile(string assetRoot, string relativePath, out string fullPath)
    {
        if (SceneAssetResolver.TryResolve(assetRoot, relativePath, out var resolved, out _))
        {
            fullPath = resolved.File.FullName;
            return true;
        }

        fullPath = string.Empty;
        return false;
    }

    private readonly record struct SceneLocation(string AssetRoot, string TilesetFileName);

    private sealed record SceneTileCatalogCacheEntry(
        IReadOnlyList<SceneTileEntry> Entries,
        IReadOnlyDictionary<string, SceneTileEntry> ById,
        IReadOnlyDictionary<string, DateTime> SourceTimestamps);

    private static partial class Log
    {
        [LoggerMessage(EventId = 8445, Level = LogLevel.Debug,
            Message = "gRPC tile {Operation} rejected scene {SceneId}: {Reason}")]
        public static partial void InvalidArgument(ILogger logger, string operation, string sceneId, string reason);

        [LoggerMessage(EventId = 8446, Level = LogLevel.Debug,
            Message = "gRPC tile {Operation} did not find scene {SceneId}.")]
        public static partial void SceneNotFound(ILogger logger, string operation, string sceneId);

        [LoggerMessage(EventId = 8447, Level = LogLevel.Debug,
            Message = "gRPC tile {Operation} did not find node {NodeId} in scene {SceneId}.")]
        public static partial void TileNodeNotFound(ILogger logger, string operation, string sceneId, string nodeId);
    }
}
