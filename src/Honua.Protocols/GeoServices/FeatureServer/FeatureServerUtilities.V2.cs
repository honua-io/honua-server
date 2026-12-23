// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Protocols.GeoServices.Models;
using Microsoft.Extensions.Primitives;

using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal static FeatureServerResponse MapServiceToResponseV2(
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        PublicationEditAvailability editAvailability,
        QueryLimits queryLimits,
        bool supportsGeobufOutput,
        bool supportsAttachmentUploads,
        bool branchVersioningEnabled,
        bool versionManagementEnabled,
        bool offlineSyncEnabled,
        string? versionManagementServerUrl = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(publications);
        var snapshot = editAvailability.Snapshot;
        publications = [.. publications.Select(pair =>
            (editAvailability.Project(service, pair.Publication), pair.Resource))];
        offlineSyncEnabled &= publications.All(pair => TracksChangesForSync(snapshot, pair));

        var objectIdField = ResolveServiceObjectIdFieldV2(service, snapshot);
        var supportsStatistics = true;
        var supportsAdvancedQueries = ServiceSupportsAdvancedQueriesV2(service);
        var hasGeometry = publications.Any(pair =>
            pair.Resource.Spatial is { GeometryType: not MetadataV2GeometryType.None });

        var visibleFields = publications
            .SelectMany(pair => ResolveVisibleFieldsV2(pair.Resource))
            .Select(field => MapFieldInfoV2(field, objectIdField))
            .ToArray();

        var supportedFormats = ReadServiceSupportedFormatsV2(service);
        var supportsEditing = ServiceSupportsEditingV2(service, publications);
        var srid = service.SpatialReference?.ResolveSrid();
        var spatialReference = srid.HasValue
            ? SpatialReference.Create(srid.Value).ToSpatialReferenceInfo()
            : SpatialReference.WGS84.ToSpatialReferenceInfo();
        var serviceExtent = ResolveServiceExtentV2(publications, srid ?? SpatialReference.WGS84.Wkid);
        var relationships = ResolveServiceRelationships(publications, snapshot);
        var hasUnambiguousRelationshipIds = relationships.Clashes.Count == 0;
        var described = PublishedMetadataProjection.ForServiceResource(snapshot.Graph, service);

        return new FeatureServerResponse
        {
            ServiceName = service.EffectivePublicName,
            ServiceDescription = described.Description ?? string.Empty,
            CopyrightText = string.IsNullOrWhiteSpace(described.Attribution)
                ? described.License
                : described.Attribution,
            License = described.License,
            Publisher = described.Publisher,
            Links = GeoServicesGovernanceProjection.ProjectLinks(described),
            Layers = [.. publications.Where(pair => pair.Resource.Type != MetadataV2ObjectType.Table)
                .Select(pair => MapLayerInfoV2(pair.Resource, pair.Publication, snapshot))],
            Tables = [.. publications.Where(pair => pair.Resource.Type == MetadataV2ObjectType.Table)
                .Select(pair => MapLayerInfoV2(pair.Resource, pair.Publication, snapshot))],
            SpatialReference = spatialReference,
            InitialExtent = serviceExtent,
            FullExtent = serviceExtent,
            MaxRecordCount = queryLimits.MaxRecordCount,
            SupportedQueryFormats = NormalizeSupportedQueryFormats(supportedFormats, supportsGeobufOutput),
            Capabilities = BuildServiceCapabilitiesV2(service, publications, supportsAttachmentUploads, offlineSyncEnabled),
            Fields = visibleFields,
            SupportsRelationshipsResource = hasUnambiguousRelationshipIds,
            // Ambiguous ids withhold the whole list, never the layers: clients must still open the service.
            Relationships = hasUnambiguousRelationshipIds
                ? [.. relationships.Classes.Select(relationship => new ServiceRelationshipSummary
                {
                    Id = relationship.Id,
                    Name = relationship.Name
                })]
                : null,
            ObjectIdField = objectIdField,
            SupportsAdvancedQueries = supportsAdvancedQueries,
            SupportsStatistics = supportsStatistics,
            HasGeometryProperties = hasGeometry,
            AllowGeometryUpdates = supportsEditing,
            SyncEnabled = offlineSyncEnabled && ServiceSupportsSyncV2(service),
            SyncCapabilities = offlineSyncEnabled && ServiceSupportsSyncV2(service) ? new FeatureServerSyncCapabilities() : null,
            HasVersionedData = branchVersioningEnabled,
            IsDataVersioned = branchVersioningEnabled,
            SupportsBranchVersioning = versionManagementEnabled,
            VersionManagementServerUrl = versionManagementEnabled
                ? versionManagementServerUrl ?? $"{GeoServicesServiceUrls.CanonicalPath(snapshot.Graph, service)}/VersionManagementServer"
                : null,
        };
    }

    internal static LayerResponse MapLayerToResponseV2(
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        PublicationEditAvailability editAvailability,
        QueryLimits queryLimits,
        FeatureServerTimeInfo? timeInfo,
        JsonElement? drawingInfo,
        JsonElement? popupInfo,
        FeatureServerExtrusionInfo? extrusionInfo,
        bool supportsGeobufOutput,
        bool supportsAttachmentUploads,
        bool branchVersioningEnabled,
        bool offlineSyncEnabled,
        LayerRelationshipInfo[]? authorizedRelationships = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(publication);
        var snapshot = editAvailability.Snapshot;
        publication = editAvailability.Project(service, publication);

        var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var displayField = ResolveDisplayFieldFromResource(resource, objectIdField);
        var globalIdField = ResolveGlobalIdFieldV2(resource);
        var subtypes = ResolveVisibleSubtypes(resource);
        var supportsStatistics = true;
        var supportsAdvancedQueries = ServiceSupportsAdvancedQueriesV2(service);
        var relationships = authorizedRelationships ?? BuildRelationshipResponseV2(resource, snapshot, service);
        var supportsRelated = relationships.Length > 0;
        var supportsOrderBy = supportsAdvancedQueries;
        var supportsDistinct = supportsAdvancedQueries;
        var supportsPagination = supportsAdvancedQueries;
        var supportsEditing = !MetadataV2RelationshipEditPolicy.RequiresReadOnly(resource) &&
            ServiceSupportsEditingV2(service, publication);
        var supportsAttachments = ResourceSupportsAttachmentsV2(resource);
        var supportsReturningGeometryCentroid = supportsAdvancedQueries && IsPolygonalGeometryTypeV2(resource.ReadGeometryType());
        // The layer advertises queryAttachments only when it declares attachment
        // support AND the runtime has attachment uploads wired up. This single value
        // feeds both the layer-root flag and the nested operations block so they stay
        // consistent (the @arcgis/core JS SDK reads the nested flag).
        var supportsQueryAttachments = supportsAttachments && supportsAttachmentUploads;
        var advancedQueryCapabilities = BuildAdvancedQueryCapabilities(
            supportsAdvancedQueries,
            supportsStatistics,
            supportsOrderBy,
            supportsDistinct,
            supportsPagination,
            supportsQueryAttachments,
            supportsReturningGeometryCentroid,
            hasGeometry: resource.Type != MetadataV2ObjectType.Table);

        var srid = resource.ReadSrid();
        var spatialReference = srid.HasValue
            ? SpatialReference.Create(srid.Value).ToSpatialReferenceInfo()
            : SpatialReference.WGS84.ToSpatialReferenceInfo();

        var supportedFormats = ReadServiceSupportedFormatsV2(service);
        var extent = ResolveLayerExtentV2(resource, srid ?? SpatialReference.WGS84.Wkid);
        var governance = DescriptiveMetadataResolver.GovernanceFor(snapshot.Graph, resource, service);
        var descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource, service, publication));

        return new LayerResponse
        {
            Id = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1,
            Name = resource.Metadata.Name,
            Description = descriptive.Description,
            CopyrightText = string.IsNullOrWhiteSpace(governance.Attribution)
                ? governance.License
                : governance.Attribution,
            License = governance.License,
            Publisher = governance.Publisher,
            Links = GeoServicesGovernanceProjection.ProjectLinks(governance),
            Type = resource.Type == MetadataV2ObjectType.Table ? "Table" : "Feature Layer",
            GeometryType = resource.Type == MetadataV2ObjectType.Table
                ? null : MapGeometryTypeV2(resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None),
            SpatialReference = resource.Type == MetadataV2ObjectType.Table ? null : spatialReference,
            // Advertise hasZ/hasM from the authored Metadata v2 display flags so 3D/measured
            // layers self-describe to GSR clients. Both default to false and are
            // omitted from the response when unset to keep 2D documents CITE/byte-stable.
            HasZ = resource.Display?.HasZ ?? false,
            HasM = resource.Display?.HasM ?? false,
            Extent = resource.Type == MetadataV2ObjectType.Table ? null : extent,
            TimeInfo = timeInfo,
            ExtrusionInfo = extrusionInfo,
            Fields = [.. ResolveVisibleFieldsV2(resource).Select(field => MapFieldInfoV2(field, objectIdField, globalIdField))],
            MaxRecordCount = queryLimits.MaxRecordCount,
            ObjectIdField = objectIdField,
            DisplayField = displayField,
            DefaultVisibility = resource.Display?.DefaultVisibility ?? true,
            MinScale = resource.Display?.MinScale,
            MaxScale = resource.Display?.MaxScale,
            GlobalIdField = globalIdField,
            UniqueIdField = new UniqueIdFieldInfo { Name = objectIdField, IsSystemMaintained = true },
            DrawingInfo = drawingInfo.HasValue ? drawingInfo.Value : null,
            PopupInfo = popupInfo.HasValue ? popupInfo.Value : null,
            Capabilities = BuildLayerCapabilitiesV2(
                service,
                resource,
                publication,
                supportsAttachmentUploads,
                offlineSyncEnabled && TracksChangesForSync(snapshot, (publication, resource))),
            SupportsAdvancedQueries = supportsAdvancedQueries,
            SupportsStatistics = supportsStatistics,
            SupportsCountDistinct = supportsStatistics,
            SupportsOrderBy = supportsOrderBy,
            SupportsDistinct = supportsDistinct,
            SupportsPagination = supportsPagination,
            SupportsTrueCurve = false,
            SupportsReturningQueryExtent = supportsAdvancedQueries && resource.Type != MetadataV2ObjectType.Table,
            SupportsRollbackOnFailureParameter = supportsEditing,
            SupportsApplyEditsWithGlobalIds = supportsEditing
                && ManagedWriteStorage.SourceTableOf(snapshot, publication) is null
                && !string.IsNullOrWhiteSpace(globalIdField),
            IsDataVersioned = branchVersioningEnabled,
            IsDataBranchVersioned = branchVersioningEnabled,
            HasAttachments = supportsQueryAttachments,
            // When the layer exposes attachments, advertise the attachment-capability
            // flags GSR clients inspect. The JS SDK gates queryAttachments(where) on
            // supportsQueryAttachments, and the attachment query surface honors the
            // documented keywords/uploadId parameters. The same value is mirrored
            // into advancedQueryCapabilities so the nested operations block stays consistent.
            SupportsQueryAttachments = supportsQueryAttachments,
            SupportsAttachmentKeywords = supportsQueryAttachments,
            // Chunked upload-id attachment operations are not implemented. Direct attachment
            // routes may be available, but this flag must remain false until an uploads resource
            // and its register/upload lifecycle are served.
            SupportsAttachmentsByUploadId = false,
            SupportsQueryRelated = supportsRelated,
            SupportedQueryFormats = NormalizeSupportedQueryFormats(supportedFormats, supportsGeobufOutput),
            SupportsCoordinatesQuantization = true,
            Relationships = relationships,
            AllowGeometryUpdates = supportsEditing,
            EditFieldsInfo = ResolveEditFieldsInfo(resource),
            EditingInfo = supportsEditing ? new EditingInfo() : null,
            // GSR projects a layer's editing types/templates from its subtypes (one type per
            // subtype, each carrying an editing template seeded with the subtype's default
            // values + subtype code). Honua has no separate template authoring on the canonical
            // graph, so the subtype-derived types ARE the layer template surface. The
            // layer-root `templates` array stays empty because, in the GSR model, when a layer
            // has typed/subtyped templates they live inside each `types[]` entry; it is populated
            // only by layers without subtypes (none authored on the canonical graph today).
            Templates = [],
            TypeIdField = subtypes?.SubtypeField,
            Types = GeoServicesTemplateMapper.MapTypes(
                subtypes,
                MapGeometryTypeV2(resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None)),
            AdvancedQueryCapabilities = advancedQueryCapabilities,
            // GSR subtype surface (subtypeField / subtypes / defaultSubtypeCode) carried
            // from the canonical resource so it survives import → publish → compat-compile
            // and reaches GSR clients. Omitted when the layer has none.
            SubtypeField = subtypes?.SubtypeField,
            DefaultSubtypeCode = subtypes?.DefaultSubtypeCode,
            Subtypes = GeoServicesSubtypeMapper.Map(subtypes),
            // Contingent-value definition surfaced on the layer metadata from the canonical
            // resource's contingentValueGroups (the same source the service-level
            // queryContingentValues operation reads), reusing GeoServicesContingentValueMapper.
            // Omitted when the layer declares no contingent values.
            ContingentValuesDefinition = GeoServicesContingentValueMapper.Map(
                publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1,
                [.. resource.ContingentValueGroups.Where(group => !group.Fields.Any(resource.IsHiddenSchemaField))])
        };
    }

    private static LayerInfo MapLayerInfoV2(
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentNullException.ThrowIfNull(snapshot);

        return new LayerInfo
        {
            Id = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1,
            Name = resource.Metadata.Name,
            DefaultVisibility = resource.Display?.DefaultVisibility ?? true,
            SubLayerIds = null,
            MinScale = resource.Display?.MinScale,
            MaxScale = resource.Display?.MaxScale,
            Type = resource.Type == MetadataV2ObjectType.Table ? "Table" : "Feature Layer",
            GeometryType = resource.Type == MetadataV2ObjectType.Table
                ? null : MapGeometryTypeV2(resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None)
        };
    }

    internal static GeoServicesFieldInfo MapFieldInfoV2(MetadataV2Field field, string objectIdFieldName, string? globalIdFieldName = null)
    {
        ArgumentNullException.ThrowIfNull(field);

        var isObjectId = field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase);
        var isGlobalId = field.Type == MetadataV2FieldType.Uuid && field.Name.Equals(globalIdFieldName, StringComparison.OrdinalIgnoreCase);
        var geoServicesType = isObjectId ? "esriFieldTypeOID" : isGlobalId ? "esriFieldTypeGlobalID" : GeoServicesFieldConventions.MapFieldType(field.Type);
        var sqlType = MapFieldTypeToSqlV2(field.Type);
        var isGeometry = field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

        return new GeoServicesFieldInfo
        {
            Name = field.Name,
            Type = geoServicesType,
            SqlType = sqlType,
            Alias = field.Alias ?? field.Title ?? field.Name,
            // GSR clients require a positive length on string fields (a null length is
            // mapped to 0 and breaks inserts/updates). String fields source their length
            // from the canonical field's declared varchar length, falling back to the
            // GSR-conventional default; non-string fields report their declared length.
            Length = !isObjectId && geoServicesType == "esriFieldTypeString"
                ? GeoServicesFieldConventions.ResolveStringFieldLength(field.Length)
                : field.Length,
            Nullable = field.Nullable && !isObjectId,
            Editable = !isGeometry && !isObjectId && !isGlobalId,
            DefaultValue = GeoServicesFieldConventions.NormalizeFieldDefault(field),
            Domain = GeoServicesFieldDomainMapper.Map(field.Domain),
            Visible = !field.Hidden
        };
    }

    internal static string BuildServiceCapabilitiesV2(MetadataV2Service service)
        => BuildServiceCapabilitiesV2(service, [], supportsAttachmentUploads: false, offlineSyncEnabled: true);

    internal static string BuildServiceCapabilitiesV2(MetadataV2Service service, bool offlineSyncEnabled)
        => BuildServiceCapabilitiesV2(service, [], supportsAttachmentUploads: false, offlineSyncEnabled);

    // A service as a directory listing sees it: the resources the caller may discover through it.
    internal sealed record ListedService(
        MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot, IReadOnlyCollection<MetadataV2Object> VisibleResources)
    {
        internal IReadOnlySet<string>? WritableSources { get; init; }
    }

    internal static async Task<IReadOnlySet<string>> ResolveWritableSourcesAsync(
        HttpContext context, IEnumerable<PublicationEditTarget> targets, CancellationToken cancellationToken)
    {
        var writable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (await target.HasSourceWriterAsync(context, cancellationToken).ConfigureAwait(false))
            {
                writable.Add(target.Publication.Metadata.Id);
            }
        }
        return writable;
    }

    internal static async Task<ListedService> ResolveListedWritersAsync(
        HttpContext context, ListedService listed, CancellationToken cancellationToken)
    {
        var targets = listed.Snapshot.PublicationsForService(listed.Service.Metadata.Id)
            .Where(p => listed.Snapshot.IsRoutable(p, ServiceProtocols.FeatureServer))
            .Where(p => listed.Snapshot.ResolveResource(p) is { } resource && listed.VisibleResources.Contains(resource))
            .Select(p => new PublicationEditTarget(listed.Snapshot, listed.Service, p));
        var writable = await ResolveWritableSourcesAsync(context, targets, cancellationToken).ConfigureAwait(false);
        return listed with { WritableSources = writable };
    }

    // The service capabilities a directory listing shows: editing only where a publication the caller can see
    // has storage that takes managed writes, the same rule the service metadata applies.
    internal static string BuildListedServiceCapabilitiesV2(ListedService listed, bool offlineSyncEnabled)
    {
        var (service, snapshot, visible) = listed;
        var editAvailability = new PublicationEditAvailability(snapshot, listed.WritableSources);
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications =
        [
            .. snapshot.PublicationsForService(service.Metadata.Id)
                .Where(publication => snapshot.IsRoutable(publication, ServiceProtocols.FeatureServer))
                .Select(publication => (Publication: editAvailability.Project(service, publication),
                    Resource: snapshot.ResolveResource(publication)))
                .Where(pair => pair.Resource is not null && visible.Contains(pair.Resource))
                .Select(static pair => (pair.Publication, pair.Resource!))
        ];
        return BuildServiceCapabilitiesV2(
            service,
            publications,
            supportsAttachmentUploads: false,
            offlineSyncEnabled && publications.All(pair => TracksChangesForSync(snapshot, pair)));
    }

    // Only the server's own features table records the change generations a replica syncs from.
    internal static bool TracksChangesForSync(
        MetadataV2GraphSnapshot snapshot,
        (MetadataV2Layer Publication, MetadataV2Object Resource) layer)
        => snapshot.ResolveStorageBinding(layer.Publication) is not { } binding
            || FeatureStorageMapping.IsServerManagedTable(layer.Resource, binding);

    internal static string BuildServiceCapabilitiesV2(
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications)
        => BuildServiceCapabilitiesV2(service, publications, supportsAttachmentUploads: false, offlineSyncEnabled: true);

    private static string BuildServiceCapabilitiesV2(
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        bool supportsAttachmentUploads,
        bool offlineSyncEnabled)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(publications);

        var capabilities = new List<string>();
        var declared = ReadServiceCapabilitiesV2(service);

        if (declared.Any(capability => capability.Equals("Query", StringComparison.OrdinalIgnoreCase)))
        {
            capabilities.Add("Query");
        }

        AddDeclaredEditCapabilities(capabilities, service, publications);

        if (declared.Any(capability => capability.Equals("Extract", StringComparison.OrdinalIgnoreCase)))
        {
            capabilities.Add("Extract");
        }

        // Advertise "Sync" when the service declares it (syncEnabled). The
        // createReplica / synchronizeReplica endpoints are served, but GSR SDK
        // clients only attempt the sync surface when the capabilities string
        // includes "Sync"; omitting it left a working sync backend unreachable.
        if (offlineSyncEnabled && ServiceSupportsSyncV2(service))
        {
            capabilities.Add("Sync");
        }

        // Intentionally do NOT advertise the GSR "Uploads" capability: that token promises
        // the chunked item-upload protocol (uploads/register, uploads/{itemID}/upload,
        // uploads/{itemID}), which this server does not implement (those routes 404).
        // Attachment editing is served by addAttachment/updateAttachment/deleteAttachments
        // and signaled honestly per layer via hasAttachments (bug hunt — capability honesty).

        return string.Join(',', capabilities.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string BuildLayerCapabilitiesV2(
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        bool supportsAttachmentUploads,
        bool offlineSyncEnabled)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(resource);

        var capabilities = new List<string>();
        var declared = ReadServiceCapabilitiesV2(service);

        if (declared.Any(capability => capability.Equals("Query", StringComparison.OrdinalIgnoreCase)))
        {
            capabilities.Add("Query");
        }

        AddDeclaredEditCapabilities(capabilities, service, [(publication, resource)]);

        if (declared.Any(capability => capability.Equals("Extract", StringComparison.OrdinalIgnoreCase)))
        {
            capabilities.Add("Extract");
        }

        // Advertise "Sync" when the service declares it (syncEnabled). The
        // createReplica / synchronizeReplica endpoints are served, but GSR SDK
        // clients only attempt the sync surface when the capabilities string
        // includes "Sync"; omitting it left a working sync backend unreachable.
        if (offlineSyncEnabled && ServiceSupportsSyncV2(service))
        {
            capabilities.Add("Sync");
        }

        // "Uploads" is intentionally not advertised; the GSR chunked item-upload endpoints
        // are not implemented. Attachment support is signaled via hasAttachments and served
        // by the addAttachment/updateAttachment/deleteAttachments routes (bug hunt).

        return string.Join(',', capabilities.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string ResolveServiceObjectIdFieldV2(
        MetadataV2Service service,
        MetadataV2GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(snapshot);

        var candidates = snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Where(pub => snapshot.IsRoutable(pub, ServiceProtocols.FeatureServer))
            .Select(pub => snapshot.ResolveResource(pub))
            .Where(resource => resource is not null)
            .Select(resource => GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource!))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return candidates.Length == 1 ? candidates[0] : FieldNames.ObjectId;
    }

    private static ExtentInfo? ResolveLayerExtentV2(MetadataV2Object resource, int fallbackSrid)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var bbox = resource.ReadBbox();
        if (bbox is null)
        {
            return null;
        }

        var srid = resource.ReadSrid() ?? fallbackSrid;
        return FeatureExtent.Create(bbox.West, bbox.South, bbox.East, bbox.North, srid).ToExtentInfo();
    }

    private static ExtentInfo? ResolveServiceExtentV2(
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications,
        int fallbackSrid)
    {
        double? west = null;
        double? south = null;
        double? east = null;
        double? north = null;

        foreach (var (_, resource) in publications)
        {
            var bbox = resource.ReadBbox();
            if (bbox is null)
            {
                continue;
            }

            west = west.HasValue ? Math.Min(west.Value, bbox.West) : bbox.West;
            south = south.HasValue ? Math.Min(south.Value, bbox.South) : bbox.South;
            east = east.HasValue ? Math.Max(east.Value, bbox.East) : bbox.East;
            north = north.HasValue ? Math.Max(north.Value, bbox.North) : bbox.North;
        }

        return west.HasValue && south.HasValue && east.HasValue && north.HasValue
            ? FeatureExtent.Create(west.Value, south.Value, east.Value, north.Value, fallbackSrid).ToExtentInfo()
            : null;
    }

    private static string ResolveDisplayFieldFromResource(MetadataV2Object resource, string objectIdField)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var visibleAttributes = ResolveVisibleAttributeFieldsV2(resource).ToArray();

        var configuredDisplayField = resource.Display?.DisplayField;
        if (!string.IsNullOrWhiteSpace(configuredDisplayField))
        {
            var configured = visibleAttributes.FirstOrDefault(
                field => field.Name.Equals(configuredDisplayField, StringComparison.OrdinalIgnoreCase));
            if (configured is not null)
            {
                return configured.Name;
            }
        }

        var preferredNameField = visibleAttributes.FirstOrDefault(
            field => field.Name.Equals("name", StringComparison.OrdinalIgnoreCase));
        if (preferredNameField is not null)
        {
            return preferredNameField.Name;
        }

        var firstStringField = visibleAttributes.FirstOrDefault(
            field => field.Type == MetadataV2FieldType.String);
        return firstStringField?.Name ?? objectIdField;
    }

    private static IEnumerable<MetadataV2Field> ResolveVisibleFieldsV2(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.SchemaFields.Where(static field => !field.Hidden);
    }

    private static IEnumerable<MetadataV2Field> ResolveVisibleAttributeFieldsV2(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.SchemaFields.Where(field =>
            !field.Hidden &&
            field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography));
    }

    // The layer's time extent is read through the reader bound to its storage, so a layer published from a
    // customer's table reports the table's current time range rather than the range at publish.
    internal static async Task<FeatureServerTimeInfo?> BuildTimeInfoV2Async(
        MetadataV2ServiceLayerTriple layer,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var (resource, publication, snapshot) = (layer.Resource, layer.Publication, layer.Snapshot
            ?? throw new ArgumentException("The layer must carry the snapshot it was resolved from.", nameof(layer)));
        if (!TemporalExtentHelpers.HasOptInTemporalFields(resource))
        {
            return null;
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource)
            ?? publication.LayerIndex
            ?? -1;
        if (storageLayerId < 0)
        {
            return null;
        }

        var featureReader = await LayerFeatureReaders.ResolveAsync(
            services, layer with { StorageLayerId = storageLayerId }, cancellationToken).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.Push(publication);
        var temporalRange = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource,
            storageLayerId,
            featureReader,
            cancellationToken).ConfigureAwait(false);
        if (temporalRange is null)
        {
            return null;
        }

        var range = temporalRange.Value;
        long? minMs = range.Min?.ToUnixTimeMilliseconds();
        long? maxMs = range.Max is { } max ? TemporalExtentResult.CeilingToMillisecond(max).ToUnixTimeMilliseconds() : null;

        return new FeatureServerTimeInfo
        {
            StartTimeField = range.StartFieldName,
            EndTimeField = range.EndFieldName,
            TrackIdField = resource.Temporal?.TrackIdField,
            TimeExtent = new long?[] { minMs, maxMs }
        };
    }

    internal static (MetadataV2Layer Publication, MetadataV2Object Resource)[] GetRoutableServicePublicationsV2(
        MetadataV2Service service, MetadataV2GraphSnapshot snapshot, HttpContext context)
        => snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Where(publication => snapshot.IsRoutable(publication, ServiceProtocols.FeatureServer))
            .Where(publication => TenantScopeHelpers.IsPublicationVisible(
                context, publication, snapshot.ResolveResource(publication), service))
            .Select(publication => (publication, snapshot.ResolveResource(publication)!))
            .ToArray();

    internal readonly record struct ServiceLayerSelectionRequest(
        MetadataV2Service Service,
        MetadataV2GraphSnapshot Snapshot,
        HttpContext Context,
        IReadOnlyDictionary<string, StringValues> Values);

    internal static bool TryResolveRequestedServiceLayersV2(
        ServiceLayerSelectionRequest request,
        out (MetadataV2Layer Publication, MetadataV2Object Resource)[] layers,
        out bool selectorSpecified,
        out string? error)
    {
        var (service, snapshot, context, values) = request;
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(snapshot);

        var allPairs = GetRoutableFeaturePublicationsV2(service, snapshot, context);

        layers = allPairs;
        selectorSpecified = false;
        error = null;

        HashSet<int>? requestedLayerIds = null;

        if (TryGetValue(values, "layerId", out var layerIdRaw) && !StringValues.IsNullOrEmpty(layerIdRaw))
        {
            if (!int.TryParse(layerIdRaw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
            {
                error = "layerId must be an integer.";
                return false;
            }

            requestedLayerIds = [layerId];
        }

        if (TryGetValue(values, "layers", out var layersRaw) && !StringValues.IsNullOrEmpty(layersRaw))
        {
            if (!TryParseLayerIdList(layersRaw.ToString(), out var parsedLayerIds, out error))
            {
                return false;
            }

            requestedLayerIds ??= [];
            foreach (var layerId in parsedLayerIds)
            {
                requestedLayerIds.Add(layerId);
            }
        }

        if (requestedLayerIds is null or { Count: 0 })
        {
            return true;
        }

        selectorSpecified = true;
        layers =
        [
            ..allPairs.Where(pair =>
            {
                var id = pair.Publication.LayerIndex ?? snapshot.ResolveStorageLayerId(pair.Resource) ?? -1;
                return requestedLayerIds.Contains(id);
            })
        ];
        if (layers.Length != requestedLayerIds.Count)
        {
            error = "layers must reference valid layer identifiers in the service.";
            return false;
        }

        return true;
    }

    internal static (MetadataV2Layer Publication, MetadataV2Object Resource)[] FilterAccessibleLayersV2(
        ResourceAccessSet access,
        MetadataV2GraphSnapshot snapshot,
        IEnumerable<(MetadataV2Layer Publication, MetadataV2Object Resource)> layers)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(layers);

        return
        [
            ..layers.Where(pair =>
                snapshot.IsRoutable(pair.Publication) &&
                access.IsAccessible(pair.Resource))
        ];
    }

    internal static LayerRelationshipInfo[] BuildRelationshipResponseV2(
        MetadataV2Object resource,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(service);

        if (resource.Relationships.Count == 0)
        {
            return [];
        }

        var result = new List<LayerRelationshipInfo>(resource.Relationships.Count);
        foreach (var relationship in resource.Relationships)
        {
            var relatedResource = snapshot.Index.ResourcesById.TryGetValue(relationship.RelatedResourceId, out var found)
                ? found
                : null;
            var relatedPublication = relatedResource is null ? null
                : snapshot.Index.PublicationsByResource[relatedResource.Metadata.Id]
                    .Where(pub => snapshot.IsRoutable(pub, ServiceProtocols.FeatureServer) &&
                        pub.ServiceId.Equals(service.Metadata.Id, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(pub => pub.IsPrimary)
                    .ThenBy(pub => pub.LayerIndex ?? snapshot.ResolveStorageLayerId(relatedResource) ?? -1)
                    .FirstOrDefault();
            if (relatedPublication is null)
            {
                continue;
            }

            var relatedLayerId = relatedPublication.LayerIndex ?? snapshot.ResolveStorageLayerId(relatedResource!) ?? -1;
            if (relatedLayerId < 0)
            {
                continue;
            }

            result.Add(ToRelationshipInfo(relationship, relatedLayerId));
        }

        return [.. result];
    }

    // Relationships to the layers a protocol serves, each named by the layer ID that protocol serves its related layer at.
    internal static LayerRelationshipInfo[] BuildRelationshipResponseV2(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, int> relatedLayerIds)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(relatedLayerIds);
        return
        [
            .. resource.Relationships
                .Where(relationship => relatedLayerIds.ContainsKey(relationship.RelatedResourceId))
                .Select(relationship => ToRelationshipInfo(relationship, relatedLayerIds[relationship.RelatedResourceId]))
        ];
    }

    private static LayerRelationshipInfo ToRelationshipInfo(MetadataV2Relationship relationship, int relatedLayerId)
        => new()
        {
            // GeoServices REST clients expect a numeric relationship id; prefer the explicit protocol id on
            // the V2 relationship, else derive a stable integer from the relationship's
            // string id hash so it round-trips across requests.
            Id = EffectiveRelationshipId(relationship),
            Name = relationship.Name,
            RelatedTableId = relatedLayerId,
            Role = MapEsriRelationshipRole(relationship.Role),
            Cardinality = MapEsriCardinality(relationship.Cardinality),
            Composite = relationship.Composite,
            KeyField = relationship.OriginField,
            OriginKeyField = relationship.OriginField,
            DestinationKeyField = relationship.DestinationField,
            Description = relationship.Description
        };

    private static string MapEsriCardinality(string? cardinality)
        => (cardinality ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "one-to-one" => "esriRelCardinalityOneToOne",
            "many-to-many" => "esriRelCardinalityManyToMany",
            _ => "esriRelCardinalityOneToMany",
        };

    private static string MapEsriRelationshipRole(string? role)
    {
        var value = role?.Trim() ?? string.Empty;
        if (value.Equals("origin", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("esriRelRoleOrigin", StringComparison.OrdinalIgnoreCase))
        {
            return "esriRelRoleOrigin";
        }

        if (IsDestinationRelationshipRole(value))
        {
            return "esriRelRoleDestination";
        }

        return role ?? string.Empty;
    }

    private static bool IsDestinationRelationshipRole(string? role)
        => role?.Trim() is { } value &&
           (value.Equals("destination", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("esriRelRoleDestination", StringComparison.OrdinalIgnoreCase));

    internal static int StableStringHash(string value)
    {
        // FNV-1a 32-bit hash, then clamped to a non-negative int so the GSR client doesn't
        // refuse a "negative" relationship id.
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        var hash = offsetBasis;
        foreach (var ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }
        return (int)(hash & 0x7FFFFFFFu);
    }

    private static string? MapGeometryTypeV2(MetadataV2GeometryType geometryType)
        => QueryFormatter.MapGeometryType(geometryType);

    private static string MapFieldTypeToSqlV2(MetadataV2FieldType type)
        // Shared with the query response so the layer resource and /query cannot
        // disagree about the same field.
        => GeoServicesFieldConventions.MapSqlType(type);

    private static List<string> ReadServiceCapabilitiesV2(MetadataV2Service service)
    {
        if (service.Options is not null &&
            service.Options.TryGetValue("capabilities", out var element) &&
            element.ValueKind == JsonValueKind.Array)
        {
            var list = element.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString())
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value!)
                .ToList();
            if (list.Count > 0)
            {
                return list;
            }
        }
        return ["Query"];
    }

    private static string[]? ReadServiceSupportedFormatsV2(MetadataV2Service service)
    {
        if (service.Options is not null &&
            service.Options.TryGetValue("supportedFormats", out var element) &&
            element.ValueKind == JsonValueKind.Array)
        {
            var list = element.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString())
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value!)
                .ToList();
            return list.Count == 0 ? null : list.ToArray();
        }
        return null;
    }

    private static bool ServiceSupportsEditingV2(MetadataV2Service service)
        => ServiceSupportsOperationV2(service, "Create") ||
           ServiceSupportsOperationV2(service, "Update") ||
           ServiceSupportsOperationV2(service, "Delete");

    private static bool ServiceSupportsEditingV2(
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)> publications)
        => publications.Count == 0
            ? ServiceSupportsEditingV2(service)
            : publications.Any(pair =>
                !MetadataV2RelationshipEditPolicy.RequiresReadOnly(pair.Resource) &&
                ServiceSupportsEditingV2(service, pair.Publication));

    private static bool ServiceSupportsEditingV2(MetadataV2Service service, MetadataV2Layer publication)
        => ServiceSupportsOperationV2(service, "Create", publication) ||
           ServiceSupportsOperationV2(service, "Update", publication) ||
           ServiceSupportsOperationV2(service, "Delete", publication);

    internal static bool ServiceSupportsOperationV2(MetadataV2Service service, string operation)
        => ServiceSupportsOperationV2(service, operation, publication: null);

    // Delegates to the shared resolver so the GSR edits surface and the OGC API Features
    // write surface answer the same question the same way.
    internal static bool ServiceSupportsOperationV2(
        MetadataV2Service service,
        string operation,
        MetadataV2Layer? publication)
        => MetadataV2EditCapabilities.Supports(service, publication, operation);

    private static void AddDeclaredEditCapabilities(
        List<string> capabilities,
        MetadataV2Service service,
        IReadOnlyList<(MetadataV2Layer Publication, MetadataV2Object Resource)>? publications = null)
    {
        var hasPublications = publications is { Count: > 0 };
        var supportsCreate = hasPublications
            ? publications!.Any(pair => !MetadataV2RelationshipEditPolicy.RequiresReadOnly(pair.Resource) && ServiceSupportsOperationV2(service, "Create", pair.Publication))
            : ServiceSupportsOperationV2(service, "Create");
        var supportsUpdate = hasPublications
            ? publications!.Any(pair => !MetadataV2RelationshipEditPolicy.RequiresReadOnly(pair.Resource) && ServiceSupportsOperationV2(service, "Update", pair.Publication))
            : ServiceSupportsOperationV2(service, "Update");
        var supportsDelete = hasPublications
            ? publications!.Any(pair => !MetadataV2RelationshipEditPolicy.RequiresReadOnly(pair.Resource) && ServiceSupportsOperationV2(service, "Delete", pair.Publication))
            : ServiceSupportsOperationV2(service, "Delete");

        if (supportsCreate)
        {
            capabilities.Add("Create");
        }
        if (supportsUpdate)
        {
            capabilities.Add("Update");
        }
        if (supportsDelete)
        {
            capabilities.Add("Delete");
        }
        if (supportsCreate || supportsUpdate || supportsDelete)
        {
            capabilities.Add("Editing");
        }
    }

    private static bool ServiceSupportsAdvancedQueriesV2(MetadataV2Service service)
        => ReadServiceCapabilitiesV2(service)
            .Any(capability => capability.Equals("Query", StringComparison.OrdinalIgnoreCase));

    private static bool ServiceSupportsSyncV2(MetadataV2Service service)
        => ReadServiceCapabilitiesV2(service)
            .Any(capability => capability.Equals("Sync", StringComparison.OrdinalIgnoreCase));

    internal static EditFieldsInfo? ResolveEditFieldsInfo(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var editing = resource.Editing;
        if (editing is null ||
            (string.IsNullOrWhiteSpace(editing.CreatorField) &&
             string.IsNullOrWhiteSpace(editing.CreatedAtField) &&
             string.IsNullOrWhiteSpace(editing.EditorField) &&
             string.IsNullOrWhiteSpace(editing.UpdatedAtField)))
        {
            return null;
        }

        // A hidden or masked editor-tracking field is not named, as it is not listed.
        var info = new EditFieldsInfo
        {
            CreatorField = VisibleOrNull(resource, editing.CreatorField),
            CreationDateField = VisibleOrNull(resource, editing.CreatedAtField),
            EditorField = VisibleOrNull(resource, editing.EditorField),
            EditDateField = VisibleOrNull(resource, editing.UpdatedAtField),
        };
        return info is { CreatorField: null, CreationDateField: null, EditorField: null, EditDateField: null } ? null : info;
    }

    // Subtype codes over a hidden or masked field, and per-subtype defaults and domains of one, would disclose it.
    internal static MetadataV2Subtypes? ResolveVisibleSubtypes(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var subtypes = resource.Subtypes;
        if (subtypes is null || resource.IsHiddenSchemaField(subtypes.SubtypeField))
        {
            return null;
        }

        var hidden = resource.HiddenSchemaFieldNames();
        return hidden.Count == 0
            ? subtypes
            : subtypes with
            {
                Subtypes = [.. subtypes.Subtypes.Select(subtype => subtype with
                {
                    FieldOverrides = subtype.FieldOverrides
                        .Where(pair => !hidden.Contains(pair.Key))
                        .ToDictionary(StringComparer.OrdinalIgnoreCase)
                })]
            };
    }

    private static string? VisibleOrNull(MetadataV2Object resource, string? fieldName)
        => string.IsNullOrWhiteSpace(fieldName) || resource.IsHiddenSchemaField(fieldName) ? null : fieldName;

    internal static string? ResolveGlobalIdFieldV2(MetadataV2Object resource)
        => resource.SchemaFields.FirstOrDefault(field => !field.Hidden && field.Type == MetadataV2FieldType.Uuid &&
            field.Name.Equals(resource.Editing?.GlobalIdField, StringComparison.OrdinalIgnoreCase))?.Name;

    internal static bool ResourceSupportsAttachmentsV2(MetadataV2Object resource)
    {
        return resource.Editing?.SupportsAttachments ??
               TryReadBoolAnnotation(resource.Metadata.Annotations, "honua.io/attachments") ??
               TryReadBoolAnnotation(resource.Metadata.Annotations, "supportsAttachments") ??
               false;
    }

    private static bool IsPolygonalGeometryTypeV2(MetadataV2GeometryType geometryType)
        => geometryType is MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon;

    private static bool? TryReadBoolAnnotation(IReadOnlyDictionary<string, string>? annotations, string key)
    {
        if (annotations is not null &&
            annotations.TryGetValue(key, out var raw) &&
            bool.TryParse(raw, out var parsed))
        {
            return parsed;
        }
        return null;
    }
}
