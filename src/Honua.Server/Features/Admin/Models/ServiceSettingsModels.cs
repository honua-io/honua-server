// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin.Models;

internal sealed class ServiceSettingsResponse
{
    public required string ServiceName { get; init; }

    public required string[] EnabledProtocols { get; init; }

    public required string[] AvailableProtocols { get; init; }

    public AccessPolicyResponse? AccessPolicy { get; init; }

    public TimeInfoResponse? TimeInfo { get; init; }

    public required MapServerSettingsResponse MapServer { get; init; }
}

internal sealed class AccessPolicyResponse
{
    public bool AllowAnonymous { get; init; }

    public bool AllowAnonymousWrite { get; init; }

    public string[]? AllowedRoles { get; init; }

    public string[]? AllowedWriteRoles { get; init; }
}

internal sealed class TimeInfoResponse
{
    public string? StartTimeField { get; init; }

    public string? EndTimeField { get; init; }

    public string? TrackIdField { get; init; }
}

internal sealed class UpdateAccessPolicyRequest
{
    // Optional exact metadata ETag returned by settings inspection. A stale value rejects the update.
    public string? ExpectedMetadataEtag { get; init; }

    public bool? AllowAnonymous { get; init; }

    public bool? AllowAnonymousWrite { get; init; }

    public string[]? AllowedRoles { get; init; }

    public string[]? AllowedWriteRoles { get; init; }
}

internal sealed class UpdateTimeInfoRequest
{
    public string? StartTimeField { get; init; }

    public string? EndTimeField { get; init; }

    public string? TrackIdField { get; init; }
}

internal sealed class LayerMetadataEditingPolicyResponse
{
    public bool AllowCreate { get; init; }

    public bool AllowUpdate { get; init; }

    public bool AllowDelete { get; init; }

    public bool SupportsAttachments { get; init; }

    public string? GlobalIdField { get; init; }

    public bool CanModify { get; init; }
}

internal sealed class LayerMetadataDisplayResponse
{
    public double? MinScale { get; init; }

    public double? MaxScale { get; init; }

    public bool DefaultVisibility { get; init; } = true;

    public string? DisplayField { get; init; }

    public bool Queryable { get; init; } = true;

    public bool HasZ { get; init; }

    public bool HasM { get; init; }
}

internal sealed class LayerMetadataResponse
{
    public MetadataV2ObjectEditing? Editing { get; init; }

    public LayerMetadataEditingPolicyResponse? EditingPolicy { get; init; }

    public LayerMetadataDisplayResponse? Display { get; init; }

    public required int ServiceLayerIndex { get; init; }

    // Deprecated wire alias of ServiceLayerIndex; published clients still read layerId.
    public int LayerId => ServiceLayerIndex;

    public string? ServiceName { get; init; }

    // The storage layer id names this layer where no service is given, as in tile operations.
    public int? StorageLayerId { get; init; }

    public required string LayerName { get; init; }

    public string? License { get; init; }

    public string? Attribution { get; init; }

    public string? Publisher { get; init; }

    public string? LicenseUrl { get; init; }

    public string? SourceUrl { get; init; }

    public AccessPolicyResponse? AccessPolicy { get; init; }

    public TimeInfoResponse? TimeInfo { get; init; }

    public RasterMosaicResponse? RasterMosaic { get; init; }

    public MetadataV2ExtrusionInfo? Extrusion { get; init; }
}

internal sealed class UpdateLayerMetadataRequest
{
    public MetadataV2EditingPatch? Editing { get; init; }

    public LayerDisplayUpdateRequest? Display { get; init; }

    public string? License { get; init; }

    public string? Attribution { get; init; }

    public string? Publisher { get; init; }

    public string? LicenseUrl { get; init; }

    public string? SourceUrl { get; init; }

    public UpdateAccessPolicyRequest? AccessPolicy { get; init; }

    public UpdateTimeInfoRequest? TimeInfo { get; init; }

    public UpdateRasterMosaicRequest? RasterMosaic { get; init; }

    public MetadataV2ExtrusionInfo? Extrusion { get; init; }
}

internal sealed class RasterMosaicResponse
{
    public string? MergeStrategy { get; init; }
}

internal sealed class UpdateRasterMosaicRequest
{
    public string? MergeStrategy { get; init; }
}

internal sealed class MapServerSettingsResponse
{
    public int MaxImageWidth { get; init; }

    public int MaxImageHeight { get; init; }

    public int DefaultImageWidth { get; init; }

    public int DefaultImageHeight { get; init; }

    public int DefaultDpi { get; init; }

    public required string DefaultFormat { get; init; }

    public bool DefaultTransparent { get; init; }

    public int MaxFeaturesPerLayer { get; init; }
}

internal sealed class UpdateProtocolsRequest
{
    public required string[] EnabledProtocols { get; init; }
}

internal sealed class UpdateMapServerSettingsRequest
{
    public int? MaxImageWidth { get; init; }

    public int? MaxImageHeight { get; init; }

    public int? DefaultImageWidth { get; init; }

    public int? DefaultImageHeight { get; init; }

    public int? DefaultDpi { get; init; }

    public string? DefaultFormat { get; init; }

    public bool? DefaultTransparent { get; init; }

    public int? MaxFeaturesPerLayer { get; init; }
}

internal sealed class ServiceSummary
{
    public IReadOnlyList<string> FolderMutationIssues { get; init; } = [];
    public string? ConnectionId { get; init; }
    public string? FolderId { get; init; }
    public string? FolderName { get; init; }
    public string? PublicName { get; init; }
    public string? Title { get; init; }

    public required string ServiceName { get; init; }

    public required string Description { get; init; }

    public int LayerCount { get; init; }

    public string[]? EnabledProtocols { get; init; }
}

internal sealed class ServiceSettingsCapsResponse
{
    public required string ServiceName { get; init; }

    public int? MaxRecordCount { get; init; }

    public int? DefaultRecordCount { get; init; }

    public int? MaxFeaturesPerLayer { get; init; }

    public int? QueryTimeoutMs { get; init; }

    public int? MaxEditsPerTransaction { get; init; }

    public long? MaxPayloadBytes { get; init; }

    public IReadOnlyList<string> SupportedFormats { get; init; } = Array.Empty<string>();

    public string? DefaultFormat { get; init; }

    public string? DefaultTileMatrixSet { get; init; }

    public bool SupportsAttachments { get; init; }

    public long? MaxAttachmentSizeBytes { get; init; }

    public bool SyncEnabled { get; init; }
}

internal sealed class UpdateServiceSettingsCapsRequest
{
    public int? MaxRecordCount { get; init; }

    public int? DefaultRecordCount { get; init; }

    public int? MaxFeaturesPerLayer { get; init; }

    public int? QueryTimeoutMs { get; init; }

    public int? MaxEditsPerTransaction { get; init; }

    public long? MaxPayloadBytes { get; init; }

    public IReadOnlyList<string>? SupportedFormats { get; init; }

    public string? DefaultFormat { get; init; }

    public string? DefaultTileMatrixSet { get; init; }

    public bool? SupportsAttachments { get; init; }

    public long? MaxAttachmentSizeBytes { get; init; }

    public bool? SyncEnabled { get; init; }
}
