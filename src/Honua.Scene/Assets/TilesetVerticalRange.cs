// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Microsoft.Extensions.Logging;

namespace Honua.Scene.Assets;

internal sealed partial record TilesetVerticalRange(double MinHeight, double MaxHeight)
{
    public const long MaxFileBytes = SceneTilesetArchiveImporter.DefaultMaxSingleEntryBytes;

    public const int MaxTokenBytes = 1024 * 1024;

    private const int BlockBytes = 64 * 1024;

    private const int BytesPerMebibyte = 1024 * 1024;

    // A tileset that is missing, damaged or over a limit has no known range; the caller then
    // describes the scene without one.
    public static async Task<TilesetVerticalRange?> TryReadAsync(
        SceneDataset scene, ILogger logger, CancellationToken cancellationToken)
    {
        if (!SceneAssetResolver.TryResolve(scene, scene.TilesetFileName, out var resolved, out _))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(resolved.File.FullName);
            if (stream.Length > MaxFileBytes)
            {
                throw new InvalidDataException($"The tileset file can hold at most {MaxFileBytes / BytesPerMebibyte} MiB.");
            }

            await SkipByteOrderMarkAsync(stream, cancellationToken).ConfigureAwait(false);
            return await ReadRootRegionAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            Log.HeightRangeSkipped(logger, scene.Id, exception.Message);
            return null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<TilesetVerticalRange?> ReadRootRegionAsync(Stream stream, CancellationToken cancellationToken)
    {
        var region = new RootRegionReader();
        var buffer = new byte[BlockBytes];
        var unread = 0;
        while (true)
        {
            var received = await stream.ReadAsync(buffer.AsMemory(unread), cancellationToken).ConfigureAwait(false);
            var available = unread + received;
            if (received == 0)
            {
                region.ReadLast(buffer.AsSpan(0, available));
                return region.Range;
            }

            var consumed = region.Read(buffer.AsSpan(0, available));
            if (region.IsFinished)
            {
                return region.Range;
            }

            unread = available - consumed;
            buffer.AsSpan(consumed, unread).CopyTo(buffer);
            if (unread == buffer.Length)
            {
                Array.Resize(ref buffer, GrowForOneToken(buffer.Length));
            }
        }
    }

    private static int GrowForOneToken(int bufferBytes)
        => bufferBytes < MaxTokenBytes
            ? bufferBytes * 2
            : throw new InvalidDataException($"One name or value in the tileset file can hold at most {MaxTokenBytes / BytesPerMebibyte} MiB.");

    private static async Task SkipByteOrderMarkAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var start = new byte[3];
        await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (!start.AsSpan().SequenceEqual("\uFEFF"u8))
        {
            stream.Position = 0;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8496, Level = LogLevel.Debug,
            Message = "The height range of scene '{SceneId}' was not read from its tileset: {Reason}")]
        public static partial void HeightRangeSkipped(ILogger logger, string sceneId, string reason);
    }
}
