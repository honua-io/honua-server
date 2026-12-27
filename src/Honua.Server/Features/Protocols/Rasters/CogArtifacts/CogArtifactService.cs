// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Rasters.CogArtifacts;

internal enum CogArtifactPublishStatus
{
    Published,
    LayerNotFound,
    NoRaster,
    ExportFailed,
    UploadFailed,
}

internal sealed record CogArtifactPublishOutcome(
    CogArtifactPublishStatus Status,
    CogArtifactDescriptor? Descriptor,
    string? Error);

internal sealed record CogArtifactSource(
    int LayerId,
    MetadataV2Layer Publication,
    MetadataV2Object Resource,
    MetadataV2Service Service,
    MetadataV2StorageBinding Binding);

internal sealed record CogArtifactReadTarget(CloudFile File, CogArtifactSource Source);

internal readonly record struct CogArtifactScope(string? TenantId, string? SchemaName)
{
    public bool IsScoped => !string.IsNullOrWhiteSpace(TenantId) || !string.IsNullOrWhiteSpace(SchemaName);
}

internal sealed class CogArtifactService
{
    internal const string ContentType = "image/tiff; application=geotiff; profile=cloud-optimized";
    internal const string OperationMetadataKey = "operation";
    internal const string PublishOperationValue = "publish-cog";
    internal const string ProxyRoutePrefix = "/api/v1/rasters/cog/";
    internal const string TenantMetadataKey = "tenantId";
    internal const string SchemaMetadataKey = "schemaName";

    private readonly IRasterStore _rasterStore;
    private readonly ICloudFileStorage _storage;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILogger<CogArtifactService> _logger;
    private readonly ITenantContext? _tenantContext;
    private readonly ISchemaContext? _schemaContext;
    private readonly TenantContextOptions? _tenantOptions;
    private readonly TenantSchemaOptions? _schemaOptions;

    public CogArtifactService(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _rasterStore = services.GetRequiredService<IRasterStore>();
        _storage = services.GetRequiredService<ICloudFileStorage>();
        _graphProvider = services.GetRequiredService<IMetadataV2GraphProvider>();
        _logger = services.GetRequiredService<ILogger<CogArtifactService>>();
        _tenantContext = services.GetService<ITenantContext>();
        _schemaContext = services.GetService<ISchemaContext>();
        _tenantOptions = services.GetService<IOptions<TenantContextOptions>>()?.Value;
        _schemaOptions = services.GetService<IOptions<TenantSchemaOptions>>()?.Value;
    }

    public async Task<CogArtifactSource?> ResolveSourceAsync(
        int layerId,
        CancellationToken cancellationToken,
        string? tenantId = null)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var applyTenantScope = tenantId is not null
            || _tenantOptions?.Enabled == true
            || _schemaOptions?.Enabled == true;
        var publication = applyTenantScope
            ? CogPublicationBinding.Resolve(snapshot, layerId, NormalizeNullable(tenantId ?? _tenantContext?.TenantId))
            : CogPublicationBinding.Resolve(snapshot, layerId);
        if (publication is null || snapshot.ResolveResource(publication) is not { } resource ||
            !snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
            snapshot.ResolveStorageBinding(publication) is not { StorageLayerId: not null } binding ||
            !string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
        {
            return null;
        }

        return new CogArtifactSource(binding.StorageLayerId.Value, publication, resource, service, binding);
    }

    internal static string BuildObjectKey(int layerId, long rasterId)
        => $"cog/{layerId.ToString(CultureInfo.InvariantCulture)}/{rasterId.ToString(CultureInfo.InvariantCulture)}.tif";

    internal static string BuildObjectKey(int layerId, long rasterId, CogArtifactScope scope)
    {
        if (!scope.IsScoped)
        {
            return BuildObjectKey(layerId, rasterId);
        }

        var canonical = CloudTileCache.FormatScopeKey(
            NormalizeNullable(scope.TenantId),
            NormalizeNullable(scope.SchemaName));
        var scopeHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..32];
        return $"cog/scoped/{scopeHash}/{layerId.ToString(CultureInfo.InvariantCulture)}/{rasterId.ToString(CultureInfo.InvariantCulture)}.tif";
    }

    internal string BuildObjectKey(CogArtifactSource source, long rasterId)
        => BuildObjectKey(source.LayerId, rasterId, ResolveScope(source));

    internal CogArtifactScope ResolveScope(CogArtifactSource source)
    {
        var multiTenancyEnabled = _tenantOptions?.Enabled == true || _schemaOptions?.Enabled == true;
        var schemaRoutingEnabled = _schemaOptions?.Enabled == true;
        var entityTenant = FirstNonBlank(
            source.Publication.Metadata.Tenant,
            source.Resource.Metadata.Tenant,
            source.Service.Metadata.Tenant);
        var tenantId = entityTenant
            ?? (multiTenancyEnabled || (_tenantOptions is null && _schemaOptions is null)
                ? NormalizeNullable(_tenantContext?.TenantId)
                : null);
        var schemaName = schemaRoutingEnabled
            ? NormalizeNullable(_schemaContext?.CurrentSchema ?? SchemaContext.AmbientCurrentSchema)
            : (_tenantOptions is null && _schemaOptions is null
                ? NormalizeNullable(_schemaContext?.CurrentSchema)
                : null);
        return new CogArtifactScope(tenantId, schemaName);
    }

    public async Task<CogArtifactPublishOutcome> PublishAsync(CogArtifactSource source, CancellationToken cancellationToken)
    {
        var layerId = source.LayerId;
        if (source.Binding.StorageLayerId is not int storageLayerId)
        {
            return new CogArtifactPublishOutcome(CogArtifactPublishStatus.LayerNotFound, null, "The layer has no bound raster storage.");
        }

        var primary = await _rasterStore.GetPrimaryRasterInfoAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        if (primary is not { } raster)
        {
            return new CogArtifactPublishOutcome(CogArtifactPublishStatus.NoRaster, null, "The layer has no raster to export.");
        }

        RasterResult export;
        try
        {
            export = await _rasterStore.ExportImageAsync(
                storageLayerId,
                raster.Id,
                new RasterQuery { OutputFormat = RasterFormat.COG },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            CogArtifactLog.ExportFailed(_logger, layerId, raster.Id, ex);
            return new CogArtifactPublishOutcome(CogArtifactPublishStatus.ExportFailed, null, "COG export failed.");
        }

        if (export.Data is not { Length: > 0 })
        {
            CogArtifactLog.ExportFailed(_logger, layerId, raster.Id, null);
            return new CogArtifactPublishOutcome(CogArtifactPublishStatus.ExportFailed, null, "COG export produced no bytes.");
        }

        var scope = ResolveScope(source);
        var objectKey = BuildObjectKey(layerId, raster.Id, scope);
        await using var content = new MemoryStream(export.Data, writable: false);
        var upload = await _storage.UploadAsync(new FileUploadRequest
        {
            Content = content,
            FileName = Path.GetFileName(objectKey),
            ContentType = ContentType,
            SizeBytes = export.Data.LongLength,
            TimeToLive = null,
            ObjectKeyOverride = objectKey,
            Metadata = BuildUploadMetadata(source, (layerId, raster.Id), scope),
        }, cancellationToken).ConfigureAwait(false);

        if (!upload.Success || upload.File is null)
        {
            CogArtifactLog.UploadFailed(_logger, layerId, raster.Id, upload.ErrorMessage);
            return new CogArtifactPublishOutcome(CogArtifactPublishStatus.UploadFailed, null, "COG artifact upload failed.");
        }

        var descriptor = new CogArtifactDescriptor
        {
            ArtifactId = upload.File.FileId,
            LayerId = layerId,
            RasterId = raster.Id,
            SizeBytes = export.Data.LongLength,
            ContentType = ContentType,
            Url = ProxyRoutePrefix + upload.File.FileId,
            Width = export.Width,
            Height = export.Height,
            BandCount = raster.BandCount,
            Srid = export.Srid ?? raster.Srid,
            PublishedAt = upload.File.UploadedAt,
        };
        CogArtifactLog.Published(_logger, layerId, raster.Id, descriptor.ArtifactId, descriptor.SizeBytes);
        return new CogArtifactPublishOutcome(CogArtifactPublishStatus.Published, descriptor, null);
    }

    // The proxy accepts only objects this surface published, so it never serves an arbitrary file or rebinds an old artifact.
    public async Task<CogArtifactReadTarget?> ResolvePublishedAsync(string artifactId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
        {
            return null;
        }

        var metadata = await _storage.GetMetadataAsync(artifactId, cancellationToken).ConfigureAwait(false);
        if (metadata is null)
        {
            return null;
        }

        if (!string.Equals(metadata.ContentType, ContentType, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // S3 lowercases user-metadata keys on retrieval. Preserve the published
        // values while matching keys across storage providers, and fail closed if
        // a provider returns two spellings of the same key.
        var userMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in metadata.Metadata)
        {
            if (!userMetadata.TryAdd(pair.Key, pair.Value))
            {
                return null;
            }
        }

        if (!userMetadata.TryGetValue(OperationMetadataKey, out var operation)
            || !string.Equals(operation, PublishOperationValue, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!userMetadata.TryGetValue("layerId", out var layerValue) ||
            !int.TryParse(layerValue, NumberStyles.None, CultureInfo.InvariantCulture, out var layerId))
        {
            return null;
        }

        var source = await ResolveSourceAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (source is null ||
            !MatchesPublishedMetadata(userMetadata, source) ||
            !MatchesScope((artifactId, layerId), userMetadata, ResolveScope(source)))
        {
            return null;
        }

        return new CogArtifactReadTarget(metadata, source);
    }

    private static bool MatchesPublishedMetadata(
        Dictionary<string, string> userMetadata,
        CogArtifactSource source)
        => userMetadata.TryGetValue("publicationId", out var publicationId) &&
            string.Equals(publicationId, source.Publication.Metadata.Id, StringComparison.Ordinal) &&
            userMetadata.TryGetValue("resourceId", out var resourceId) &&
            string.Equals(resourceId, source.Resource.Metadata.Id, StringComparison.Ordinal) &&
            userMetadata.TryGetValue("serviceId", out var serviceId) &&
            string.Equals(serviceId, source.Service.Metadata.Id, StringComparison.Ordinal) &&
            userMetadata.TryGetValue("bindingId", out var bindingId) &&
            string.Equals(bindingId, source.Binding.Metadata.Id, StringComparison.Ordinal) &&
            userMetadata.TryGetValue("bindingFingerprint", out var bindingFingerprint) &&
            string.Equals(bindingFingerprint, BindingFingerprint(source.Binding), StringComparison.Ordinal);

    private static ImmutableDictionary<string, string> BuildUploadMetadata(
        CogArtifactSource source,
        (int LayerId, long RasterId) target,
        CogArtifactScope scope)
    {
        var metadata = ImmutableDictionary<string, string>.Empty
            .Add(OperationMetadataKey, PublishOperationValue)
            .Add("layerId", target.LayerId.ToString(CultureInfo.InvariantCulture))
            .Add("publicationId", source.Publication.Metadata.Id)
            .Add("resourceId", source.Resource.Metadata.Id)
            .Add("serviceId", source.Service.Metadata.Id)
            .Add("bindingId", source.Binding.Metadata.Id)
            .Add("bindingFingerprint", BindingFingerprint(source.Binding))
            .Add("rasterId", target.RasterId.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(scope.TenantId))
        {
            metadata = metadata.Add(TenantMetadataKey, scope.TenantId);
        }

        if (!string.IsNullOrWhiteSpace(scope.SchemaName))
        {
            metadata = metadata.Add(SchemaMetadataKey, scope.SchemaName);
        }

        return metadata;
    }

    private static bool MatchesScope(
        (string ArtifactId, int LayerId) target,
        IReadOnlyDictionary<string, string> userMetadata,
        CogArtifactScope scope)
        => MatchesTenantScope(target, userMetadata, scope.TenantId)
            && MatchesSchemaScope(userMetadata, scope.SchemaName);

    private static bool MatchesTenantScope(
        (string ArtifactId, int LayerId) target,
        IReadOnlyDictionary<string, string> userMetadata,
        string? expectedTenant)
    {
        if (userMetadata.TryGetValue(TenantMetadataKey, out var storedTenant)
            && !string.IsNullOrWhiteSpace(storedTenant))
        {
            return string.Equals(storedTenant, expectedTenant, StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(expectedTenant))
        {
            return true;
        }

        // Preserve read compatibility for pre-fix legacy cog/{layerId}/{rasterId}.tif keys
        // in shared-schema mode, while rejecting non-legacy keys that omit tenant metadata.
        return userMetadata.TryGetValue("rasterId", out var rasterValue)
            && long.TryParse(rasterValue, NumberStyles.None, CultureInfo.InvariantCulture, out var rasterId)
            && string.Equals(target.ArtifactId, BuildObjectKey(target.LayerId, rasterId), StringComparison.Ordinal);
    }

    private static bool MatchesSchemaScope(
        IReadOnlyDictionary<string, string> userMetadata,
        string? expectedSchema)
    {
        if (userMetadata.TryGetValue(SchemaMetadataKey, out var storedSchema)
            && !string.IsNullOrWhiteSpace(storedSchema))
        {
            return string.Equals(storedSchema, expectedSchema, StringComparison.Ordinal);
        }

        // Schema-per-tenant mode requires explicit schema binding so colliding per-schema IDs
        // can never read another tenant's or unscoped artifact.
        return string.IsNullOrWhiteSpace(expectedSchema);
    }

    private static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string? NormalizeNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string BindingFingerprint(MetadataV2StorageBinding binding)
    {
        // Binding IDs can be reused while their source locator changes. Bind a
        // published snapshot to the source-defining fields, not the graph revision
        // (policy-only changes must still be evaluated on every read).
        var text = new StringBuilder();
        static void Append(StringBuilder target, string? value)
        {
            if (value is null)
            {
                target.Append("-1:");
                return;
            }
            target.Append(value.Length).Append(':').Append(value);
        }

        Append(text, binding.ResourceId);
        Append(text, binding.ConnectionId);
        Append(text, binding.StorageType.ToString());
        Append(text, binding.Locator);
        Append(text, binding.StorageLayerId?.ToString(CultureInfo.InvariantCulture));
        foreach (var option in binding.Options.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            Append(text, option.Key);
            Append(text, option.Value.GetRawText());
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

internal static partial class CogArtifactLog
{
    [LoggerMessage(EventId = 7910, Level = LogLevel.Information,
        Message = "Published COG artifact {ArtifactId} for layer {LayerId} raster {RasterId} ({SizeBytes} bytes)")]
    public static partial void Published(ILogger logger, int layerId, long rasterId, string artifactId, long sizeBytes);

    [LoggerMessage(EventId = 7911, Level = LogLevel.Warning,
        Message = "COG export failed for layer {LayerId} raster {RasterId}")]
    public static partial void ExportFailed(ILogger logger, int layerId, long rasterId, Exception? exception);

    [LoggerMessage(EventId = 7912, Level = LogLevel.Warning,
        Message = "COG artifact upload failed for layer {LayerId} raster {RasterId}: {Error}")]
    public static partial void UploadFailed(ILogger logger, int layerId, long rasterId, string? error);
}
