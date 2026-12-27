// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Scene.PointCloud;

namespace Honua.Worker.Gdal.Execution;

internal readonly record struct PointCloudInputResolution
{
    public byte[]? InlineBytes { get; init; }
    public string? StagedPath { get; init; }
    public string? Error { get; init; }
    public bool IsSuccess => Error is null;
}

internal static class StagedPointCloudInputResolver
{
    public static PointCloudInputResolution Resolve(
        IReadOnlyDictionary<string, string> parameters,
        GdalWorkerOptions opts,
        long sourceLimit)
    {
        if (GdalJobInputReader.TryGetInput(parameters, "sourcePath", out var rawPath)
            && !string.IsNullOrWhiteSpace(rawPath))
        {
            return ResolveStagedPath(rawPath, opts);
        }

        return GdalJobInputReader.TryGetBase64Input(parameters, "source", sourceLimit, out var sourceBytes, out var inputError)
            ? new PointCloudInputResolution { InlineBytes = sourceBytes }
            : new PointCloudInputResolution { Error = inputError };
    }

    public static string? ValidateDeclaredHeader(byte[] headerBytes, GdalWorkerOptions opts, long sourceLimit)
    {
        if (!LasPublicHeader.TryReadPointCount(headerBytes, out var declaredPoints, out var recordLength))
        {
            return null;
        }

        if (declaredPoints > (ulong)opts.MaxPointCloudPoints)
        {
            return $"Invalid point-cloud conversion inputs: declared point count {declaredPoints.ToString(CultureInfo.InvariantCulture)} "
                + $"exceeds configured MaxPointCloudPoints={opts.MaxPointCloudPoints.ToString(CultureInfo.InvariantCulture)}.";
        }

        if (recordLength > 0 && declaredPoints > (ulong)(sourceLimit / recordLength))
        {
            return $"Invalid point-cloud conversion inputs: declared point count {declaredPoints.ToString(CultureInfo.InvariantCulture)} "
                + $"exceeds configured MaxArtifactBytes={sourceLimit.ToString(CultureInfo.InvariantCulture)}.";
        }

        return null;
    }

    public static async Task<byte[]> ReadHeaderPrefixAsync(string path, CancellationToken cancellationToken)
    {
        var buffer = new byte[375];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return offset == buffer.Length ? buffer : buffer[..offset];
    }

    private static PointCloudInputResolution ResolveStagedPath(string rawPath, GdalWorkerOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.LocalCoverageRoot))
        {
            return new PointCloudInputResolution { Error = "staged 'sourcePath' input requires LocalCoverageRoot to be configured" };
        }

        if (Path.IsPathRooted(rawPath) || rawPath.Contains("..", StringComparison.Ordinal) || rawPath.Contains('\0', StringComparison.Ordinal))
        {
            return new PointCloudInputResolution { Error = "staged 'sourcePath' must be a safe relative path under LocalCoverageRoot" };
        }

        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(opts.LocalCoverageRoot));
        var candidate = Path.GetFullPath(Path.Join(canonicalRoot, rawPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return new PointCloudInputResolution { Error = "staged 'sourcePath' escapes LocalCoverageRoot" };
        }

        return ValidateStagedFile(candidate, opts.MaxStagedArtifactBytes);
    }

    private static PointCloudInputResolution ValidateStagedFile(string candidate, long maxBytes)
    {
        var info = new FileInfo(candidate);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new PointCloudInputResolution { Error = "staged 'sourcePath' does not exist or is not a regular file" };
        }

        if (info.Length == 0 || info.Length > maxBytes)
        {
            return new PointCloudInputResolution { Error = $"staged 'sourcePath' size must be between 1 and {maxBytes} bytes" };
        }

        return new PointCloudInputResolution { StagedPath = candidate };
    }
}
