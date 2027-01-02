// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Admin.Domain;

public sealed class LayerPublishRequest
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Honua.Core.Features.Metadata.Domain.V2.MetadataV2FolderSelection FolderId { get; init; }

    public string? PublicName { get; init; }

    // An approved proposal's LayerPublicationScope fingerprint; server-set, never read from a request body.
    [JsonIgnore]
    public string? ExpectedPublicationScope { get; set; }

    [JsonIgnore]
    public Honua.Core.Features.Migration.Domain.GeoservicesImportTarget? ImportTarget { get; init; }

    // The caller refreshes the layer of this service that already publishes the table instead of publishing it again.
    [JsonIgnore]
    public bool RefreshesPublishedLayer { get; init; }

    public bool CreateEditableCopy { get; init; }

    public bool AllowEmptyTable { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required string LayerName { get; init; }

    public string? Description { get; init; }

    public string? GeometryColumn { get; init; }

    public string? GeometryType { get; init; }

    public bool HasZ { get; set; }

    public bool HasM { get; set; }

    public int? Srid { get; init; }

    public double? StorageCrsCoordinateEpoch { get; init; }

    public string? PrimaryKey { get; init; }

    public string? GlobalIdField { get; init; }

    public LayerEditorTracking? EditorTracking { get; init; }

    // A published date or date-time column; when set, the layer reports temporal history.
    public string? TemporalColumn { get; init; }

    // Opt-in temporal metadata (start/end time fields, track id, extent) persisted on the Metadata v2 resource.
    public MetadataV2ObjectTemporal? Temporal { get; init; }

    // Per-layer access policy persisted on the Metadata v2 resource.
    public AccessPolicy? AccessPolicy { get; set; }

    // Additional Metadata v2 resource extensions (for example declared WMS elevation dimensions).
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }

    public bool SupportsAttachments { get; init; }

    // Opt-in: numeric/decimal columns publish as Decimal and timestamptz as TimestampOffset
    // (the primary key and the temporal column keep their default types).
    public bool ExactTypes { get; init; }

    public IReadOnlyList<string> Fields { get; init; } = Array.Empty<string>();

    public string? ServiceName { get; init; }

    // When true, publishing refuses with Conflict if the service name or id already exists.
    public bool RequireNewService { get; init; }

    public int? ServiceLayerIndex { get; init; }

    // Kept when the Service has not given it to another layer; otherwise the next free index is used.
    public int? PreferredServiceLayerIndex { get; init; }

    // A grouping namespace requires a trusted tenant context; null keeps the legacy unscoped publication, and an existing service cannot be retagged.
    public string? Namespace { get; init; }

    public Guid? ConnectionId { get; init; }

    public bool Enabled { get; init; } = true;

    public LayerSourceGovernance? SourceGovernance { get; init; }

    public IReadOnlyDictionary<string, Honua.Core.Features.Metadata.Domain.V2.MetadataV2FieldDomain> FieldDomains { get; init; }
        = new Dictionary<string, Honua.Core.Features.Metadata.Domain.V2.MetadataV2FieldDomain>(StringComparer.OrdinalIgnoreCase);

    public Honua.Core.Features.Metadata.Domain.V2.MetadataV2Subtypes? Subtypes { get; init; }

    public IReadOnlyList<Honua.Core.Features.Metadata.Domain.V2.MetadataV2AttributeRule>? AttributeRules { get; init; }

    public LayerStorageMode StorageMode { get; init; } = LayerStorageMode.Source;

    public MetadataV2SqlQueryBinding? SqlQuery { get; init; }

    // Set by an authorized platform-admin call site when publishing a parameterized SQL query under multi-tenancy.
    [JsonIgnore]
    public bool PlatformAdminAuthorizedForSqlQuery { get; init; }

    public IReadOnlyList<string>? Capabilities { get; init; }

    public string? ConnectionEndpointFingerprint { get; set; }

    // Source evidence is revalidated on the server and is never read from an HTTP body.
    [JsonIgnore]
    public VerifiedCommittedSinkPublication? CommittedSinkPublication { get; set; }
}

public enum LayerStorageMode
{
    // Features are read from the live source table, and edits are refused because the server cannot write through that table.
    Source,

    Managed
}

public sealed record LayerEditorTracking
{
    public string? CreatorField { get; init; }

    public string? CreatedAtField { get; init; }

    public string? EditorField { get; init; }

    public string? UpdatedAtField { get; init; }

    [JsonIgnore]
    public bool HasAny =>
        !string.IsNullOrWhiteSpace(CreatorField) ||
        !string.IsNullOrWhiteSpace(CreatedAtField) ||
        !string.IsNullOrWhiteSpace(EditorField) ||
        !string.IsNullOrWhiteSpace(UpdatedAtField);
}

public sealed class TablePublishValidationRequest
{
    public bool AllowEmptyTable { get; init; }

    public bool ManagedStore { get; init; }

    // Reports numeric/decimal and timestamptz columns with their exact published types.
    public bool ExactTypes { get; init; }

    // With ExactTypes, this column keeps DateTime as it does on publish.
    public string? TemporalColumn { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public string? LayerName { get; init; }

    public string? ServiceName { get; init; }

    // The public name a new service will be published under, when it differs from ServiceName.
    public string? PublicName { get; init; }

    public int? TargetSrid { get; init; }

    public string? GeometryColumn { get; init; }

    // On a mixed table, the one geometry type to publish; without it a mixed table is an error.
    public string? GeometryType { get; init; }

    public string? PrimaryKey { get; init; }

    public IReadOnlyList<string> Fields { get; init; } = Array.Empty<string>();

    public string? ConnectionEndpointFingerprint { get; set; }

    [JsonIgnore]
    public VerifiedCommittedSinkPublication? CommittedSinkPublication { get; set; }

    // The registered connection the table is read through; a table in another database needs it.
    [JsonIgnore]
    public Guid? ConnectionId { get; init; }
}

public sealed class TablePublishValidationResult
{
    public bool IsValid { get; init; }

    public required string Status { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required string ServiceName { get; init; }

    public string? LayerName { get; init; }

    public string? GeometryColumn { get; init; }

    public string? GeometryType { get; init; }

    public string? PrimaryKey { get; init; }

    public string ObjectIdStrategy { get; init; } = "unresolved";

    public int? SourceSrid { get; init; }

    public int? ServiceSrid { get; init; }

    public int? TargetSrid { get; init; }

    public long? EstimatedRows { get; init; }

    public long? FeatureCount { get; init; }

    public long? NullGeometryCount { get; init; }

    public long? InvalidGeometryCount { get; init; }

    public TablePublishValidationField[] Fields { get; init; } = [];

    public TablePublishValidationCheck[] Checks { get; init; } = [];
}

public sealed class TablePublishValidationField
{
    public required string Name { get; init; }

    public required string DataType { get; init; }

    public required string FieldType { get; init; }

    public bool IsNullable { get; init; }

    public bool IsPrimaryKey { get; init; }

    public bool IsSelected { get; init; }

    public int? MaxLength { get; init; }
}

public sealed class TablePublishValidationCheck
{
    public required string Code { get; init; }

    public required string Severity { get; init; }

    public required string Message { get; init; }

    public string? Expected { get; init; }

    public string? Actual { get; init; }
}

// What an import may not change on a layer that already exists.
public sealed record PublishedLayerAccess
{
    public required bool Enabled { get; init; }

    public AccessPolicy? AccessPolicy { get; init; }

    public bool IsPublishedOnlyByOtherServices { get; init; }
}

public sealed record PublishedLayerReference(int LayerId, string ServiceName);

public sealed class PublishedLayerSummary
{
    public required int StorageLayerId { get; init; }

    // Deprecated wire alias of StorageLayerId; published clients still read layerId.
    public int LayerId => StorageLayerId;

    public int? ServiceLayerIndex { get; init; }

    public required string LayerName { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public string? Description { get; init; }

    public string? License { get; init; }

    public string? Attribution { get; init; }

    public string? Publisher { get; init; }

    public string? LicenseUrl { get; init; }

    public string? SourceUrl { get; init; }

    public required string GeometryType { get; init; }

    public int Srid { get; init; }

    public string? PrimaryKey { get; init; }

    public int FieldCount { get; init; }

    public bool Enabled { get; init; }

    public required string ServiceName { get; init; }

    public long? MetadataRevision { get; init; }

    public string? StorageMode { get; init; }

    public IReadOnlyList<string>? Capabilities { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }

    // What the publish found and did with invalid source geometry under the storage mode it used.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TablePublishValidationCheck? InvalidGeometryCheck { get; init; }

    // Stored layer extent in EPSG:4326, or null when the layer has none.
    public PublishedLayerExtent? Extent { get; init; }
}

// Axis-aligned bounding box in EPSG:4326 longitude/latitude.
public sealed class PublishedLayerExtent
{
    public required double MinX { get; init; }

    public required double MinY { get; init; }

    public required double MaxX { get; init; }

    public required double MaxY { get; init; }
}

public sealed class LayerExtentRefreshResult
{
    public required string ServiceName { get; init; }

    public int RefreshedLayerCount { get; init; }

    public int LayersWithExtent { get; init; }

    public int LayersWithoutExtent { get; init; }

    public bool ServiceExtentUpdated { get; init; }

    [JsonIgnore]
    public bool ServedExtentChanged { get; init; }

    public IReadOnlyList<LayerExtentRefreshLayerResult> Layers { get; init; } = [];
}

public sealed class LayerExtentRefreshLayerResult
{
    public int StorageLayerId { get; init; }

    // Deprecated wire alias of StorageLayerId; published clients still read layerId.
    public int LayerId => StorageLayerId;

    public required string LayerName { get; init; }

    public bool HasExtent { get; init; }

    public int? ExtentSrid { get; init; }
}

public sealed class MaterializedFeatureRefreshResult
{
    public int StorageLayerId { get; init; }

    // Deprecated wire alias of StorageLayerId; published clients still read layerId.
    public int LayerId => StorageLayerId;

    public required string LayerName { get; init; }

    public required string Schema { get; init; }

    public required string Table { get; init; }

    public int MaterializedFeatureCount { get; init; }

    // Source table columns the layer does not publish; a refresh never publishes them unless asked to by name.
    public IReadOnlyList<string> UnpublishedSourceColumns { get; init; } = [];
}

public sealed record SourceLayerRefreshRequest(string ConnectionString, int LayerId, Guid? ConnectionId)
{
    public IReadOnlyList<string> ColumnsToPublish { get; init; } = [];
}

public enum LayerPublishingErrorKind
{
    Validation,

    NotFound,

    Conflict,

    Unknown,

    // The request is well formed but its data cannot be published as asked.
    Unprocessable
}

public sealed class LayerPublishingException : Exception
{
    public LayerPublishingErrorKind ErrorKind { get; }

    public int? LayerId { get; }

    public LayerPublishingException(LayerPublishingErrorKind errorKind, string message, int? layerId = null)
        : base(message)
    {
        ErrorKind = errorKind;
        LayerId = layerId;
    }

    public LayerPublishingException(
        LayerPublishingErrorKind errorKind,
        string message,
        Exception innerException)
        : base(message, innerException)
    {
        ErrorKind = errorKind;
    }

    // One source table backs one layer, so publishing it again points the caller at the layer that already reads it.
    public static LayerPublishingException ForPublishedSourceTable(string qualifiedTable, int? existingLayerId)
        => new(
            LayerPublishingErrorKind.Conflict,
            existingLayerId is { } layerId
                ? $"Layer {layerId} already publishes '{qualifiedTable}'. Refresh it to pick up source changes "
                    + $"(POST /api/v1/admin/connections/{{id}}/layers/{layerId}/features/refresh) or delete it to publish again."
                : $"Layer already exists for table '{qualifiedTable}'.",
            existingLayerId);
}
