// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Caching;

internal readonly record struct CloudTileCacheHit(byte[] Data, string ContentType);

internal sealed record CloudTileCacheReadRequest
{
    public required ICloudFileStorage? Storage { get; init; }
    public required CloudStorageOptions? StorageOptions { get; init; }
    public required string ObjectKey { get; init; }
    public required string Protocol { get; init; }
}

internal sealed record CloudTileCacheWriteRequest
{
    public required ICloudFileStorage? Storage { get; init; }
    public required CloudStorageOptions? StorageOptions { get; init; }
    public required string ObjectKey { get; init; }
    public required byte[] Data { get; init; }
    public required string ContentType { get; init; }
    public required string FileName { get; init; }
    public required ImmutableDictionary<string, string> Metadata { get; init; }
}

internal readonly record struct TileCacheLayerPolicyTarget(int StorageLayerId, MetadataV2Object Resource);

internal readonly record struct TileFieldMaskSnapshot(
    string Fingerprint,
    ImmutableArray<ImmutableArray<string>> MaskedFields);

internal static class CloudTileCache
{
    private const string DefaultContentType = "application/octet-stream";

    // `unit: null` preserves the exported Prometheus series names (see MetricNameContractTests).
    private static readonly Counter<long> CacheHits = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.tile.cache.hits",
        unit: null,
        "Number of generated tile-cache serve-path hits.");

    private static readonly Counter<long> CacheMisses = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua.tile.cache.misses",
        unit: null,
        "Number of generated tile-cache serve-path misses.");

    // Other software can write a source table without advancing the metadata etag or change generation in a tile's key,
    // so one source-backed layer keeps the whole tile out of storage.
    internal static bool CanStoreTilesOf(MetadataV2GraphSnapshot snapshot, params IEnumerable<int> storageLayerIds)
        => !storageLayerIds.Any(layerId => StorageLayerFeatureReaders.HasSourceBackedBinding(snapshot, layerId));

    internal static async Task<CloudTileCacheHit?> TryReadAsync(
        CloudTileCacheReadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Storage is null || request.StorageOptions?.Enabled == false)
        {
            return null;
        }

        var hit = await TryReadCoreAsync(request.Storage, request.ObjectKey, cancellationToken).ConfigureAwait(false);
        var tags = new TagList { { "protocol", request.Protocol } };
        if (hit is null)
        {
            CacheMisses.Add(1, tags);
        }
        else
        {
            CacheHits.Add(1, tags);
        }

        return hit;
    }

    internal static async Task TryWriteAsync(
        CloudTileCacheWriteRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Storage is null || request.StorageOptions?.Enabled == false || request.Data.Length == 0)
        {
            return;
        }

        try
        {
            await WriteIfAbsentOrExpiredAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Cache writes are opportunistic; record the failure on the active span without failing the tile response.
            HonuaTelemetry.RecordException(Activity.Current, ex);
        }
    }

    internal static async Task WriteOrThrowAsync(
        CloudTileCacheWriteRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Storage is null || request.StorageOptions?.Enabled == false)
        {
            throw new InvalidOperationException("Tile cache storage is not configured or enabled.");
        }

        if (request.Data.Length == 0)
        {
            return;
        }

        await WriteIfAbsentOrExpiredAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildObjectKey(CloudStorageOptions? storageOptions, params string[] segments)
    {
        var normalized = new List<string>(segments.Length + 2);
        var prefix = storageOptions?.ProviderKeyPrefix();
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            AddSegments(normalized, prefix);
        }

        foreach (var segment in segments)
        {
            AddSegments(normalized, segment);
        }

        return string.Join('/', normalized);
    }

    internal static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    internal static string FormatScopeKey(string? tenantId, string? activeSchema)
    {
        var normalizedTenant = tenantId ?? string.Empty;
        var normalizedSchema = activeSchema ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"t:{normalizedTenant.Length}:{normalizedTenant}|s:{normalizedSchema.Length}:{normalizedSchema}");
    }

    internal static async Task<string> BuildRlsFingerprintAsync(
        IRowLevelSecurityFilterSource? rlsFilterSource,
        IReadOnlyList<TileCacheLayerPolicyTarget> layers,
        CancellationToken cancellationToken)
    {
        if (rlsFilterSource is null || layers.Count == 0)
        {
            return "none";
        }

        var hasFilter = false;
        var parts = new List<string>(layers.Count);
        foreach (var layer in layers.OrderBy(static l => l.StorageLayerId))
        {
            var fragment = await rlsFilterSource.ResolveAsync(layer.Resource, cancellationToken).ConfigureAwait(false);
            if (fragment is not null)
            {
                hasFilter = true;
            }

            parts.Add(EncodeRlsFragment(layer.StorageLayerId, fragment));
        }

        return hasFilter ? Hash(string.Join('|', parts)) : "none";
    }

    internal static async Task<TileFieldMaskSnapshot> ResolveFieldMaskSnapshotAsync(
        IFieldMaskSource? fieldMaskSource,
        IReadOnlyList<TileCacheLayerPolicyTarget> layers,
        CancellationToken cancellationToken)
    {
        var pinned = ImmutableArray.CreateBuilder<ImmutableArray<string>>(layers.Count);
        var entries = new List<(int StorageLayerId, ImmutableArray<string> Fields)>(layers.Count);

        foreach (var layer in layers)
        {
            var fields = fieldMaskSource is null
                ? ImmutableArray<string>.Empty
                : await fieldMaskSource.ResolveAsync(layer.Resource, cancellationToken).ConfigureAwait(false);
            pinned.Add(fields);
            entries.Add((layer.StorageLayerId, fields));
        }

        var parts = entries
            .OrderBy(static entry => entry.StorageLayerId)
            .Select(static entry => EncodeFieldMaskEntry(entry.StorageLayerId, entry.Fields));
        return new TileFieldMaskSnapshot(Hash(string.Join('|', parts)), pinned.MoveToImmutable());
    }

    private static async Task<CloudTileCacheHit?> TryReadCoreAsync(
        ICloudFileStorage storage,
        string objectKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await storage.GetMetadataAsync(objectKey, cancellationToken).ConfigureAwait(false);
            if (metadata is null || IsExpired(metadata))
            {
                return null;
            }

            var data = await storage.DownloadBytesAsync(objectKey, cancellationToken).ConfigureAwait(false);
            if (data is not { Length: > 0 } || IsExpired(metadata))
            {
                return null;
            }

            var contentType = string.IsNullOrWhiteSpace(metadata.ContentType)
                ? DefaultContentType
                : metadata.ContentType;
            return new CloudTileCacheHit(data, contentType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Cache reads are opportunistic; record the failure on the active span so the caller regenerates.
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return null;
        }
    }

    private static async Task WriteIfAbsentOrExpiredAsync(
        CloudTileCacheWriteRequest request,
        CancellationToken cancellationToken)
    {
        var storage = request.Storage!;
        var current = await storage.GetMetadataAsync(request.ObjectKey, cancellationToken).ConfigureAwait(false);
        if (current is not null && !IsExpired(current))
        {
            return;
        }

        if (current is not null && string.IsNullOrWhiteSpace(current.ETag))
        {
            throw new InvalidOperationException(
                $"The stale tile '{request.ObjectKey}' has no provider ETag for a generation-fenced replacement.");
        }

        var ttl = ResolveTileCacheTtl(request.StorageOptions);
        using var stream = new MemoryStream(request.Data, writable: false);
        _ = await storage.UploadIfMatchAsync(new FileUploadRequest
        {
            Content = stream,
            FileName = request.FileName,
            ContentType = request.ContentType,
            SizeBytes = request.Data.LongLength,
            TimeToLive = ttl,
            Metadata = request.Metadata,
            ObjectKeyOverride = request.ObjectKey,
            EnableChunkedUpload = false
        }, current?.ETag, cancellationToken).ConfigureAwait(false);
    }

    private static string EncodeRlsFragment(int storageLayerId, SqlFragment? fragment)
    {
        if (fragment is null)
        {
            return $"{storageLayerId.ToString(CultureInfo.InvariantCulture)}:none";
        }

        // Length-prefix SQL and parameters so delimiters inside claim values cannot collide.
        var encodedParams = string.Concat(fragment.Parameters.Select(EncodeRlsParameter));
        var sql = fragment.Sql ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{storageLayerId}:sql:{sql.Length}:{sql}:p:{fragment.Parameters.Count}:{encodedParams}");
    }

    private static string EncodeRlsParameter(object? parameter) => parameter switch
    {
        null => "n;",
        string text => string.Create(CultureInfo.InvariantCulture, $"s:{text.Length}:{text};"),
        byte[] bytes => string.Create(CultureInfo.InvariantCulture, $"b:{bytes.Length}:{Convert.ToHexStringLower(bytes)};"),
        bool flag => flag ? "bool:1;" : "bool:0;",
        DateTime dt => string.Create(CultureInfo.InvariantCulture, $"dt:{dt.Kind}:{dt.Ticks};"),
        DateTimeOffset dto => string.Create(CultureInfo.InvariantCulture, $"dto:{dto.UtcTicks}:{dto.Offset.Ticks};"),
        DateOnly d => string.Create(CultureInfo.InvariantCulture, $"d:{d.DayNumber};"),
        TimeOnly t => string.Create(CultureInfo.InvariantCulture, $"t:{t.Ticks};"),
        TimeSpan ts => string.Create(CultureInfo.InvariantCulture, $"ts:{ts.Ticks};"),
        Guid g => string.Create(CultureInfo.InvariantCulture, $"g:{g:D};"),
        float f => $"f:{f.ToString("R", CultureInfo.InvariantCulture)};",
        double d => $"dbl:{d.ToString("R", CultureInfo.InvariantCulture)};",
        decimal m => $"dec:{m.ToString(CultureInfo.InvariantCulture)};",
        sbyte or byte or short or ushort or int or uint or long or ulong or char
            => FormatScalarParameter(parameter),
        Array items => EncodeArrayParameter(items),
        _ => throw new NotSupportedException(
            $"Cannot build an exact tile cache RLS fingerprint for parameter type '{parameter.GetType().FullName}'."),
    };

    private static string FormatScalarParameter(object parameter)
    {
        var typeName = parameter.GetType().Name;
        var text = Convert.ToString(parameter, CultureInfo.InvariantCulture) ?? string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{typeName}:{text.Length}:{text};");
    }

    private static string EncodeArrayParameter(Array items)
    {
        var elementType = items.GetType().GetElementType()?.FullName ?? string.Empty;
        var encoded = string.Concat(items.Cast<object?>().Select(EncodeRlsParameter));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"arr:{elementType.Length}:{elementType}:{items.Length}:{encoded};");
    }

    private static string EncodeFieldMaskEntry(int storageLayerId, ImmutableArray<string> fields)
    {
        var normalized = fields
            .Where(static field => !string.IsNullOrWhiteSpace(field))
            .Select(static field => field.Trim())
            .OrderBy(static field => field, StringComparer.Ordinal)
            .ToArray();
        var encoded = string.Concat(normalized.Select(static field =>
            $"{field.Length.ToString(CultureInfo.InvariantCulture)}:{field}"));
        return $"{storageLayerId.ToString(CultureInfo.InvariantCulture)}:{normalized.Length.ToString(CultureInfo.InvariantCulture)}:{encoded}";
    }

    private static bool IsExpired(CloudFile metadata)
        => metadata.ExpiresAt.HasValue && metadata.ExpiresAt.Value <= DateTimeOffset.UtcNow;

    private static TimeSpan ResolveTileCacheTtl(CloudStorageOptions? storageOptions)
    {
        var ttl = storageOptions?.DefaultTimeToLive;
        return ttl.HasValue && ttl.Value > TimeSpan.Zero
            ? ttl.Value
            : TimeSpan.FromHours(24);
    }

    private static void AddSegments(List<string> target, string raw)
    {
        foreach (var part in raw.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var sanitized = SanitizeSegment(part);
            if (sanitized.Length > 0)
            {
                target.Add(sanitized);
            }
        }
    }

    private static string SanitizeSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }

        return builder.Length == 0 ? "segment" : builder.ToString().ToLower(CultureInfo.InvariantCulture);
    }
}
