// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.AgentNotes;

public sealed record LayerAgentNoteInput
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required MetadataV2Service Service { get; init; }

    public required MetadataV2Layer Publication { get; init; }

    public required MetadataV2Object VisibleResource { get; init; }

    public bool HasCallerFieldMasks { get; init; }

    public string? AdvertisedCollectionId { get; init; }
}

public static class LayerAgentNoteGenerator
{
    private static readonly string[] ProtocolOrder =
    [
        ServiceProtocols.OgcFeatures,
        ServiceProtocols.FeatureServer,
        ServiceProtocols.MapServer,
        ServiceProtocols.VectorTileServer,
        ServiceProtocols.ImageServer,
        ServiceProtocols.OgcApiTiles,
        ServiceProtocols.OgcApiMaps,
        ServiceProtocols.OgcApiCoverages,
        ServiceProtocols.Wfs20,
        ServiceProtocols.Wms,
        ServiceProtocols.Wmts,
        ServiceProtocols.Wcs,
        ServiceProtocols.OData,
        ServiceProtocols.Stac,
        ServiceProtocols.Grpc,
    ];

    public static AgentNoteDocument Generate(LayerAgentNoteInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var layerId = ResolveLayerId(input);
        var rawTitle = DescriptiveMetadataResolver.DatasetTitle(input.VisibleResource, input.Publication) ?? layerId;
        var title = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(rawTitle, 256);
        if (title.Length == 0)
        {
            title = layerId;
        }

        var enabledProtocols = ResolveEnabledProtocols(input.Service, input.Publication);
        var effectivePublication = ManagedWriteStorage.WithoutUnservableEdits(
            input.Snapshot,
            input.Service,
            input.Publication);
        var storageBinding = input.Snapshot.ResolveStorageBinding(input.Publication);

        var note = new AgentNoteDocument
        {
            Schema = AgentNoteConstants.Schema,
            Kind = AgentNoteConstants.LayerKind,
            Id = layerId,
            Title = title,
            SourceCatalog = BuildSourceCatalog(input),
            DeclaredCapabilities = BuildDeclaredCapabilities(input, effectivePublication, enabledProtocols),
            StableUrls = BuildStableUrls(input, layerId, enabledProtocols),
            QueryPatterns = BuildQueryPatterns(input, enabledProtocols),
            Caveats = BuildCaveats(input, storageBinding),
            LayerDetails = BuildLayerDetails(input, storageBinding),
        };

        AgentNoteValidator.EnsureValid(note);
        return note;
    }

    private static string ResolveLayerId(LayerAgentNoteInput input)
    {
        var candidate = !string.IsNullOrWhiteSpace(input.Publication.Metadata.Id)
            ? input.Publication.Metadata.Id
            : $"{input.Service.Metadata.Id}:{input.Publication.LayerIndex ?? 0}";
        return AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(candidate, 200);
    }

    private static AgentNoteSourceCatalog BuildSourceCatalog(LayerAgentNoteInput input)
    {
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"rev={input.Snapshot.Revision}|etag={input.Snapshot.Etag}|svc={input.Service.Metadata.Id}|pub={input.Publication.Metadata.Id}|res={input.VisibleResource.Metadata.Id}");
        return new AgentNoteSourceCatalog
        {
            Path = AgentNoteConstants.LiveSnapshotCatalogPath,
            Sha256 = McpCanonicalDigest.ComputeText(identity),
        };
    }

    private static List<string> ResolveEnabledProtocols(MetadataV2Service service, MetadataV2Layer publication)
    {
        var enabled = new List<string>();
        for (var i = 0; i < ProtocolOrder.Length; i++)
        {
            var protocol = ProtocolOrder[i];
            if (ServiceProtocols.IsProtocolEnabled(service, publication, protocol))
            {
                enabled.Add(protocol);
            }
        }

        return enabled;
    }

    private static List<string> BuildDeclaredCapabilities(
        LayerAgentNoteInput input,
        MetadataV2Layer effectivePublication,
        List<string> enabledProtocols)
    {
        var capabilities = new HashSet<string>(StringComparer.Ordinal);
        var resolved = MetadataV2EditCapabilities.Resolve(input.Service, effectivePublication);
        for (var i = 0; i < resolved.Count; i++)
        {
            var cap = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(resolved[i], 128);
            if (cap.Length > 0)
            {
                capabilities.Add(cap);
            }
        }

        for (var i = 0; i < enabledProtocols.Count; i++)
        {
            capabilities.Add($"protocol:{enabledProtocols[i]}");
        }

        if (capabilities.Count == 0)
        {
            capabilities.Add("Query");
        }

        var ordered = capabilities.ToList();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    private static AgentNoteStableUrls BuildStableUrls(
        LayerAgentNoteInput input,
        string layerId,
        List<string> enabledProtocols)
    {
        var safeSegment = AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(layerId, 180);
        string metadataPath;
        if (enabledProtocols.Contains(ServiceProtocols.OgcFeatures, StringComparer.Ordinal))
        {
            var collectionSegment = ResolveEscapedOgcCollectionId(input);
            metadataPath = $"/ogc/features/collections/{collectionSegment}/agents";
        }
        else if (input.Publication.LayerIndex is { } layerIndex
            && enabledProtocols.Contains(ServiceProtocols.FeatureServer, StringComparer.Ordinal))
        {
            var rawServicePath = MetadataV2ServicePaths.GeoServicesPath(input.Snapshot.Graph, input.Service);
            var safeServicePath = "/" + AgentNoteUntrustedTextSanitizer.SanitizeUriPathSegment(rawServicePath, 160);
            metadataPath = $"{safeServicePath}/FeatureServer/{layerIndex.ToString(CultureInfo.InvariantCulture)}";
        }
        else
        {
            metadataPath = $"/api/v1/layers/{safeSegment}/agents";
        }

        return new AgentNoteStableUrls
        {
            Metadata = metadataPath,
            McpResource = $"honua://layers/{safeSegment}/agents",
        };
    }

    private static List<AgentNoteQueryPattern> BuildQueryPatterns(
        LayerAgentNoteInput input,
        List<string> enabledProtocols)
    {
        var serviceId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(input.Service.Metadata.Id, 128);
        var layerIndex = (input.Publication.LayerIndex ?? 0).ToString(CultureInfo.InvariantCulture);
        var patterns = new List<AgentNoteQueryPattern>
        {
            new()
            {
                Protocol = "mcp",
                Description = "Inspect live schema, field types, extent, and row count before querying.",
                Command = $"honua_describe_layer(serviceId=\"{serviceId}\", serviceLayerIndex={layerIndex})",
            },
            new()
            {
                Protocol = "mcp",
                Description = "Query features with explicit limit and outFields.",
                Command = $"honua_query_features(serviceId=\"{serviceId}\", serviceLayerIndex={layerIndex}, limit=50)",
            },
        };

        AppendEnabledProtocolPatterns(patterns, input, enabledProtocols);
        return patterns;
    }

    private static void AppendEnabledProtocolPatterns(
        List<AgentNoteQueryPattern> patterns,
        LayerAgentNoteInput input,
        List<string> enabledProtocols)
    {
        var serviceId = AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(input.Service.Metadata.Id, 128);
        var layerIndex = (input.Publication.LayerIndex ?? 0).ToString(CultureInfo.InvariantCulture);
        AddOgcFeaturesPattern(patterns, input, enabledProtocols);
        (string Protocol, AgentNoteQueryPattern Pattern)[] rules =
        [
            (ServiceProtocols.FeatureServer, new AgentNoteQueryPattern { Protocol = "geoservices-rest", Description = "Query layer through the Honua SDK FeatureServer client.", Command = $"honua.featureServer.query(\"{serviceId}\", {layerIndex}, {{ where: \"1=1\", resultRecordCount: 50 }})" }),
            (ServiceProtocols.Wfs20, new AgentNoteQueryPattern { Protocol = "wfs", Description = "Fetch features through WFS 2.0 using the SDK WFS client.", Command = $"honua.wfs.getFeatures(\"{serviceId}\", {{ count: 50 }})" }),
            (ServiceProtocols.OData, new AgentNoteQueryPattern { Protocol = "odata", Description = "Query attributes through the OData entity set.", Command = $"honua.odata.query(\"{serviceId}\", {{ top: 50 }})" }),
        ];
        foreach (var (protocol, pattern) in rules)
        {
            if (enabledProtocols.Contains(protocol, StringComparer.Ordinal))
            {
                patterns.Add(pattern);
            }
        }
    }

    private static void AddOgcFeaturesPattern(
        List<AgentNoteQueryPattern> patterns,
        LayerAgentNoteInput input,
        List<string> enabledProtocols)
    {
        if (!enabledProtocols.Contains(ServiceProtocols.OgcFeatures, StringComparer.Ordinal)) return;
        var collection = ResolveEscapedOgcCollectionId(input);
        patterns.Add(new AgentNoteQueryPattern
        {
            Protocol = "ogc-api-features",
            Description = "Read features through the Honua SDK OGC API Features client.",
            Command = $"honua.ogcFeatures.items(\"{collection}\", {{ limit: 50 }})",
        });
    }

    private static string ResolveEscapedOgcCollectionId(LayerAgentNoteInput input)
    {
        var raw = FirstNonEmpty(
            input.AdvertisedCollectionId,
            input.Publication.ServiceLocalId,
            input.Publication.Path,
            input.Publication.Metadata.Name,
            input.VisibleResource.Metadata.Name,
            input.VisibleResource.Metadata.Id);
        var cleaned = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(raw, 160);
        return cleaned.Length == 0 || cleaned is "." or ".."
            ? "layer"
            : Uri.EscapeDataString(cleaned);
    }

    private static string? FirstNonEmpty(params ReadOnlySpan<string?> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static List<string> BuildCaveats(
        LayerAgentNoteInput input,
        MetadataV2StorageBinding? storageBinding)
    {
        var caveats = new List<string>();
        var isReadOnlyStorage = storageBinding?.StorageType is MetadataV2StorageType.SqlView or MetadataV2StorageType.SqlQuery
            || ManagedWriteStorage.SourceTableOf(input.Snapshot, input.Publication) is not null;

        if (isReadOnlyStorage)
        {
            caveats.Add("Read-only storage backing: feature mutations are refused on this layer.");
        }

        if (input.VisibleResource.PermanentFilter is not null || input.Publication.PermanentFilter is not null)
        {
            caveats.Add("A server-enforced definition filter restricts visible rows on this layer.");
        }

        if (input.HasCallerFieldMasks)
        {
            caveats.Add("Field-level masking is active for the current caller; masked attributes are omitted.");
        }

        if (FormatDisabledProtocolsCaveat(input.Publication.DisabledProtocols) is { } disabledCaveat)
        {
            caveats.Add(disabledCaveat);
        }

        var storageSrid = ResolveStorageSrid(input);
        if (storageSrid != 4326)
        {
            caveats.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Storage CRS is EPSG:{storageSrid}; pass explicit bboxSrid or CRS parameters when querying."));
        }

        return caveats;
    }

    private static string? FormatDisabledProtocolsCaveat(IReadOnlyList<string> disabledProtocols)
    {
        if (disabledProtocols.Count == 0)
        {
            return null;
        }

        var disabled = disabledProtocols
            .Select(static p => AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(p, 64))
            .Where(static p => p.Length > 0)
            .OrderBy(static p => p, StringComparer.Ordinal);
        return AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(
            "Disabled protocols on this layer: " + string.Join(", ", disabled) + ".",
            512);
    }

    private static AgentNoteLayerDetails BuildLayerDetails(
        LayerAgentNoteInput input,
        MetadataV2StorageBinding? storageBinding)
    {
        var storageSrid = ResolveStorageSrid(input);
        var governance = DescriptiveMetadataResolver.GovernanceFor(
            input.Snapshot.Graph,
            input.VisibleResource,
            input.Service);
        var license = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(governance.License, 256);
        var attribution = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(governance.Attribution, 512);

        var fields = input.VisibleResource.VisibleSchemaFields()
            .Select(static field => new AgentNoteField
            {
                Name = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(field.Name, 128),
                Type = field.Type.ToString().ToLowerInvariant(),
                Nullable = field.Nullable,
            })
            .Where(static field => field.Name.Length > 0)
            .ToArray();

        return new AgentNoteLayerDetails
        {
            StorageSrid = storageSrid,
            ReprojectionPolicy = string.Create(
                CultureInfo.InvariantCulture,
                $"Stored in EPSG:{storageSrid}; server reprojects on demand to CRS84 (EPSG:4326) or requested outSR."),
            IdAllocation = ResolveIdAllocation(input.VisibleResource, storageBinding),
            Fields = fields,
            License = license.Length > 0 ? license : null,
            Attribution = attribution.Length > 0 ? attribution : null,
        };
    }

    private static int ResolveStorageSrid(LayerAgentNoteInput input)
    {
        var srid = input.VisibleResource.ReadStorageSrid()
            ?? input.Service.ResolveSrid(input.VisibleResource);
        return srid > 0 ? srid : 4326;
    }

    private static string ResolveIdAllocation(MetadataV2Object resource, MetadataV2StorageBinding? storageBinding)
    {
        if (storageBinding?.StorageType == MetadataV2StorageType.SqlView)
        {
            return "read-only-view";
        }

        if (storageBinding?.StorageType == MetadataV2StorageType.SqlQuery)
        {
            return "read-only-query";
        }

        var idField = MetadataV2ObjectIdField.Resolve(resource);
        var safeIdName = idField is null
            ? null
            : AgentNoteUntrustedTextSanitizer.SanitizeIdentifier(idField.Name, 100);
        if (storageBinding is not null && !FeatureStorageMapping.IsServerManagedTable(resource, storageBinding))
        {
            return safeIdName is not null ? $"source-key:{safeIdName}" : "source-backed";
        }

        return safeIdName is not null ? $"sequence:{safeIdName}" : "sequence";
    }
}
