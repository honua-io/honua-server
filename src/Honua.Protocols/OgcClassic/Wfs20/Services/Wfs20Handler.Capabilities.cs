// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Services;
using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Security.Claims;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{

    public async Task<WfsCapabilities> HandleGetCapabilitiesAsync(
        HttpContext context,
        string? acceptVersions,
        IReadOnlySet<string>? requestedSections,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.get_capabilities", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetCapabilities);

        Wfs20Log.GetCapabilitiesRequested(_logger);

        try
        {
            var featureTypes = await WithoutRefusedTypesAsync(context, SelectAdvertisedFeatureTypes(
                await GetPublishedFeatureTypesAsync(context, cancellationToken)), cancellationToken).ConfigureAwait(false);
            var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var capabilities = await BuildCapabilitiesModelAsync(
                context,
                new WfsCapabilitiesBuildInput
                {
                    Snapshot = snapshot,
                    RequestedSections = requestedSections,
                    BaseUrl = baseUrl,
                    FeatureTypes = featureTypes
                },
                cancellationToken).ConfigureAwait(false);
            Wfs20Log.GetCapabilitiesReturned(_logger);
            return capabilities;
        }
        catch (Exception ex)
        {
            activity?.SetTag(HonuaTelemetry.Tags.Error, "true");
            activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, ex.Message);
            throw;
        }
    }

    private sealed class WfsCapabilitiesBuildInput
    {
        internal required MetadataV2GraphSnapshot Snapshot { get; init; }
        internal required IReadOnlySet<string>? RequestedSections { get; init; }
        internal required string BaseUrl { get; init; }
        internal required ImmutableArray<WfsFeatureTypeDescriptor> FeatureTypes { get; init; }
    }

    private async Task<WfsCapabilities> BuildCapabilitiesModelAsync(
        HttpContext context,
        WfsCapabilitiesBuildInput input,
        CancellationToken cancellationToken)
    {
        var metadata = PublishedMetadataProjection.ForCapabilities(input.Snapshot.Graph, service: null);
        var wfsUrl = BaseUrlResolver.PreserveToken(context.Request, $"{input.BaseUrl}/wfs");
        var builtTypes = ShouldIncludeCapabilitiesSection(input.RequestedSections, "FeatureTypeList")
            ? await BuildFeatureTypesAsync(input.FeatureTypes, cancellationToken).ConfigureAwait(false)
            : [];

        var capabilities = new WfsCapabilities
        {
            UpdateSequence = Wfs20Utilities.CurrentUpdateSequence,
            ServiceIdentification = ShouldIncludeCapabilitiesSection(input.RequestedSections, "ServiceIdentification")
                ? CreateCatalogIdentification(metadata)
                : null,
            ServiceProvider = ShouldIncludeCapabilitiesSection(input.RequestedSections, "ServiceProvider")
                ? CreateCatalogServiceProvider(metadata)
                : null,
            OperationsMetadata = ShouldIncludeCapabilitiesSection(input.RequestedSections, "OperationsMetadata")
                ? BuildOperationsMetadata(wfsUrl, ResolveCountLimits(context))
                : null,
            FeatureTypeList = builtTypes.Length > 0
                ? new FeatureTypeList { FeatureTypes = builtTypes }
                : null,
            FilterCapabilities = ShouldIncludeCapabilitiesSection(input.RequestedSections, "Filter_Capabilities")
                ? BuildFilterCapabilities()
                : null
        };

        foreach (var featureType in input.FeatureTypes.DistinctBy(featureType => featureType.NamespacePrefix))
        {
            capabilities.Namespaces.Add(featureType.NamespacePrefix, featureType.NamespaceUri);
        }

        return capabilities;
    }

    private static WfsFeatureCountLimits ResolveCountLimits(HttpContext context)
    {
        var limits = Wfs20Utilities.ResolveLimits(context);
        return new WfsFeatureCountLimits(
            Wfs20Utilities.ResolveDefaultFeatures(limits),
            Wfs20Utilities.ResolveMaxFeatures(limits));
    }


    private static ServiceIdentification CreateCatalogIdentification(MetadataV2ObjectMetadata metadata) => new()
    {
        Title = metadata.Title ?? "Honua WFS 2.0",
        Abstract = metadata.Description ?? string.Empty,
        Keywords = metadata.Keywords.Count == 0 ? null : metadata.Keywords.ToArray(),
        Fees = metadata.Fees ?? string.Empty,
        AccessConstraints = metadata.AccessConstraints ?? string.Empty
    };

    private static Models.ServiceProvider CreateCatalogServiceProvider(MetadataV2ObjectMetadata metadata) => new()
    {
        ProviderName = metadata.Publisher ?? string.Empty,
        ProviderSite = string.IsNullOrWhiteSpace(metadata.ContactPoint?.Url)
            ? null : new ProviderSite { Href = metadata.ContactPoint.Url },
        ServiceContact = new ServiceContact
        {
            IndividualName = metadata.ContactPoint?.Name,
            ContactInfo = metadata.ContactPoint is { } contact ? new ContactInfo
            {
                Phone = string.IsNullOrWhiteSpace(contact.Phone) ? null : new Phone { Voice = contact.Phone },
                Address = string.IsNullOrWhiteSpace(contact.Email) ? null : new Address { ElectronicMailAddress = contact.Email },
                OnlineResource = string.IsNullOrWhiteSpace(contact.Url) ? null : new OnlineResource { Href = contact.Url }
            } : null
        }
    };

    public async Task<string> HandleDescribeFeatureTypeAsync(
        HttpContext context,
        string? typeNames,
        string? outputFormat,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.describe_feature_type", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.DescribeFeatureType);
        activity?.SetTag("wfs.type_names", typeNames ?? "ALL");

        Wfs20Log.DescribeFeatureTypeRequested(_logger, typeNames ?? "ALL");

        try
        {
            var requestedTypes = Wfs20Utilities.ParseTypeNames(typeNames);
            var publishedTypes = await GetPublishedFeatureTypesAsync(context, cancellationToken);
            var describedTypes = SelectDescribedFeatureTypes(publishedTypes, requestedTypes);
            var selectedTypes = await WithCallerMasksAsync(
                context,
                requestedTypes.Length == 0 ? await WithoutRefusedTypesAsync(context, describedTypes, cancellationToken).ConfigureAwait(false) : describedTypes,
                cancellationToken).ConfigureAwait(false);
            if (selectedTypes.Length == 0 && requestedTypes.Length > 0)
            {
                throw new ArgumentException($"Requested feature type(s) not found: {string.Join(", ", requestedTypes)}.");
            }

            var schema = GenerateFeatureSchema(selectedTypes, context, "2.0.0");

            Wfs20Log.DescribeFeatureTypeReturned(_logger, selectedTypes.Length == 0 ? requestedTypes.Length : selectedTypes.Length);
            return schema;
        }
        catch (Exception ex)
        {
            activity?.SetTag(HonuaTelemetry.Tags.Error, "true");
            activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, ex.Message);
            throw;
        }
    }


    private async Task<ImmutableArray<WfsFeatureTypeDescriptor>> GetPublishedFeatureTypesFromSnapshotAsync(
        HttpContext context,
        PublishedFeatureTypeQuery query,
        CancellationToken cancellationToken)
    {
        var snapshot = query.Snapshot;
        var enforceAccess = query.AccessMode == FeatureTypeAccessMode.Enforce;
        var candidates = new List<(int StorageLayerId, MetadataV2Object Resource, MetadataV2Layer Publication, MetadataV2Service Service)>();
        foreach (var publication in snapshot.Graph.Publications)
        {
            if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
                !MetadataV2ServiceProtocols.IsProtocolEnabled(service, MetadataV2ServiceProtocols.Wfs20))
            {
                continue;
            }

            var resource = snapshot.ResolveResource(publication);
            if (!snapshot.IsRoutable(publication) ||
                !TenantScopeHelpers.IsTenantVisible(context, publication, resource, service) ||
                (enforceAccess && !await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context,
                    resource!,
                    service,
                    AuthorizationOperation.Query,
                    cancellationToken).ConfigureAwait(false)))
            {
                continue;
            }

            var storageLayerId = snapshot.ResolveStorageLayerId(publication);
            if (!storageLayerId.HasValue)
            {
                continue;
            }

            candidates.Add((storageLayerId.Value, resource!, publication, service!));
        }

        var naming = new WfsTypeNaming(snapshot);
        var descriptors = ImmutableArray.CreateBuilder<WfsFeatureTypeDescriptor>(candidates.Count);
        foreach (var candidate in candidates.OrderBy(static candidate => candidate.Publication.Metadata.Id, StringComparer.Ordinal))
        {
            descriptors.Add(CreateFeatureTypeDescriptor(candidate, snapshot, naming));
        }

        return WithLongerFeatureIdPrefixes(OnePublicationPerLayer(descriptors));
    }

    private static ImmutableArray<WfsFeatureTypeDescriptor> WithLongerFeatureIdPrefixes(
        ImmutableArray<WfsFeatureTypeDescriptor> featureTypes)
    {
        var prefixes = featureTypes.Select(static featureType => featureType.FeatureIdPrefix)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return featureTypes.Select(featureType => featureType with
        {
            LongerFeatureIdPrefixes = prefixes
                .Where(prefix => prefix.Length > featureType.FeatureIdPrefix.Length
                    && prefix.StartsWith(featureType.FeatureIdPrefix, StringComparison.Ordinal))
                .ToImmutableArray()
        }).ToImmutableArray();
    }

    // A layer published twice on one service (its feature and STAC collection publications)
    // carries one type name; the feature publication answers it because it holds the edit capabilities.
    private static ImmutableArray<WfsFeatureTypeDescriptor> OnePublicationPerLayer(
        IEnumerable<WfsFeatureTypeDescriptor> descriptors)
        => InPublicationPreference(descriptors)
            .DistinctBy(static featureType => (featureType.Publication.ServiceId, featureType.LocalName))
            .OrderBy(static featureType => featureType.Publication.Metadata.Id, StringComparer.Ordinal)
            .ToImmutableArray();

    // STAC collection publications come last because they do not carry the layer's edit capabilities.
    private static IOrderedEnumerable<WfsFeatureTypeDescriptor> InPublicationPreference(
        IEnumerable<WfsFeatureTypeDescriptor> featureTypes)
        => featureTypes
            .OrderBy(static featureType => featureType.Publication.LayerTypeValue.Value == MetadataV2LayerType.StacCollection)
            .ThenBy(static featureType => featureType.Publication.LayerIndex ?? int.MaxValue)
            .ThenBy(static featureType => featureType.Publication.Metadata.Id, StringComparer.Ordinal);

    // A storage layer published through several WFS-enabled services (the compat svc-*-ogc and
    // svc-*-feature pair) would otherwise be listed once per publication under the same title, which
    // OWSLib rejects as ambiguous. Only discovery listings collapse; explicit typenames and RESOURCEID
    // requests still resolve every publication. Publishing also writes a STAC collection publication
    // beside the feature publication; it is listed only when the layer has no other publication,
    // because it does not carry the layer's declared edit capabilities.
    private static ImmutableArray<WfsFeatureTypeDescriptor> SelectAdvertisedFeatureTypes(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes)
        => InPublicationPreference(publishedTypes)
            .DistinctBy(static featureType => featureType.StorageLayerId)
            .OrderBy(static featureType => featureType.StorageLayerId)
            .ToImmutableArray();


    private static WfsFeatureTypeDescriptor CreateFeatureTypeDescriptor(
        (int StorageLayerId, MetadataV2Object Resource, MetadataV2Layer Publication, MetadataV2Service Service) candidate,
        MetadataV2GraphSnapshot snapshot,
        WfsTypeNaming naming)
    {
        var servicePrefix = naming.ServicePrefixOf(candidate.Service);
        var localName = naming.LayerNameOf(candidate.Service, candidate.Publication);
        var declared = WfsDeclaredEncoding.Read(candidate.Resource);
        if (declared.NamespacePrefix is not null && !naming.KeepsDeclaredNamespace(candidate.Publication))
        {
            declared = declared.WithoutNamespace();
        }

        var namespacePrefix = declared.NamespacePrefix ?? servicePrefix;
        return new WfsFeatureTypeDescriptor(
            candidate.Resource,
            candidate.Publication,
            candidate.Service,
            candidate.StorageLayerId,
            $"{namespacePrefix}:{localName}",
            localName,
            namespacePrefix,
            declared.NamespaceUri ?? ServiceNamespaceUri(servicePrefix),
            snapshot)
        {
            Declared = declared
        };
    }

    private static string ServiceNamespaceUri(string servicePrefix)
        => $"{ServiceNamespaceUriPrefix}{Uri.EscapeDataString(servicePrefix)}";

    // Type names are unique across the WFS endpoint. A declared namespace keeps its prefix only while
    // the prefix and URI belong to no service and no other declaration, and the declared type name
    // names no other dataset; otherwise the type falls back to its service namespace. Claims are
    // settled over every WFS publication, so a caller's view never changes a name.
    private sealed class WfsTypeNaming
    {
        private readonly MetadataV2GraphSnapshot _snapshot;
        private readonly IReadOnlyDictionary<string, string> _servicePrefixes;
        private readonly Dictionary<string, IReadOnlyDictionary<string, OgcLayerName>> _layerNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _uriByDeclaredPrefix = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string ServiceId, string DatasetId)> _ownerByDeclaredTypeName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _layersKeepingDeclaredNamespace = new(StringComparer.Ordinal);

        public WfsTypeNaming(MetadataV2GraphSnapshot snapshot)
        {
            _snapshot = snapshot;
            _servicePrefixes = OgcLayerName.UniqueServicePrefixes(snapshot.Graph.Services.Where(IsWfsService));
            SettleDeclaredNamespaces();
        }

        public bool KeepsDeclaredNamespace(MetadataV2Layer publication)
            => _layersKeepingDeclaredNamespace.Contains(publication.Metadata.Id);

        public string ServicePrefixOf(MetadataV2Service service)
            => _servicePrefixes.TryGetValue(service.Metadata.Id, out var prefix) ? prefix : OgcLayerName.ServicePrefix(service);

        public string LayerNameOf(MetadataV2Service service, MetadataV2Layer publication)
        {
            if (!_layerNames.TryGetValue(service.Metadata.Id, out var names))
            {
                names = OgcLayerName.ForService(_snapshot, service);
                _layerNames.Add(service.Metadata.Id, names);
            }

            return names[publication.Metadata.Id].LayerPart;
        }

        private static bool IsWfsService(MetadataV2Service service)
            => MetadataV2ServiceProtocols.IsProtocolEnabled(service, MetadataV2ServiceProtocols.Wfs20);

        private void SettleDeclaredNamespaces()
        {
            foreach (var publication in _snapshot.Graph.Publications.OrderBy(static publication => publication.Metadata.Id, StringComparer.Ordinal))
            {
                if (!_snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) || !IsWfsService(service)
                    || _snapshot.ResolveResource(publication) is not { } dataset
                    || WfsDeclaredEncoding.Read(dataset) is not { NamespacePrefix: { } prefix, NamespaceUri: { } uri })
                {
                    continue;
                }

                if (TryClaimDeclaredTypeName((prefix, uri), LayerNameOf(service, publication), (service.Metadata.Id, dataset.Metadata.Id)))
                {
                    _layersKeepingDeclaredNamespace.Add(publication.Metadata.Id);
                }
            }
        }

        private bool TryClaimDeclaredTypeName(
            (string Prefix, string Uri) declaredNamespace,
            string localName,
            (string ServiceId, string DatasetId) owner)
        {
            var (prefix, uri) = declaredNamespace;
            if (!IsDeclarable(prefix, uri) || !TryClaimNamespace(prefix, uri))
            {
                return false;
            }

            var typeName = $"{prefix}:{localName}";
            return _ownerByDeclaredTypeName.TryAdd(typeName, owner) || _ownerByDeclaredTypeName[typeName] == owner;
        }

        private bool IsDeclarable(string prefix, string uri)
            => !string.Equals(prefix, FeatureNamespacePrefix, StringComparison.Ordinal)
                && !_servicePrefixes.Values.Contains(prefix, StringComparer.Ordinal)
                && !string.Equals(uri, FeatureNamespaceUri, StringComparison.Ordinal)
                && !uri.StartsWith(ServiceNamespaceUriPrefix, StringComparison.Ordinal);

        private bool TryClaimNamespace(string prefix, string uri)
        {
            if (_uriByDeclaredPrefix.TryGetValue(prefix, out var claimedUri))
            {
                return string.Equals(claimedUri, uri, StringComparison.Ordinal);
            }

            if (_uriByDeclaredPrefix.ContainsValue(uri))
            {
                return false;
            }

            _uriByDeclaredPrefix.Add(prefix, uri);
            return true;
        }
    }

    // DescribeFeatureType without TYPENAMES describes the advertised types.
    private static ImmutableArray<WfsFeatureTypeDescriptor> SelectDescribedFeatureTypes(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        string[] requestedTypes)
        => requestedTypes.Length == 0
            ? SelectAdvertisedFeatureTypes(publishedTypes)
            : ResolveRequestedFeatureTypes(publishedTypes, requestedTypes);

    // The caller's masked fields are hidden in the types an operation reads, so no schema or feature encoding names them.
    // Masks are resolved only for those types, once per resource.
    private static async Task<ImmutableArray<WfsFeatureTypeDescriptor>> WithCallerMasksAsync(
        HttpContext context,
        ImmutableArray<WfsFeatureTypeDescriptor> featureTypes,
        CancellationToken cancellationToken)
    {
        var visibleByResource = new Dictionary<string, MetadataV2Object>(StringComparer.Ordinal);
        var masked = ImmutableArray.CreateBuilder<WfsFeatureTypeDescriptor>(featureTypes.Length);
        foreach (var featureType in featureTypes)
        {
            var resourceId = featureType.Resource.Metadata.Id;
            if (!visibleByResource.TryGetValue(resourceId, out var visible))
            {
                visible = await CallerVisibleSchema.HideMaskedFieldsAsync(context, featureType.Resource, cancellationToken)
                    .ConfigureAwait(false);
                visibleByResource[resourceId] = visible;
            }

            masked.Add(ReferenceEquals(visible, featureType.Resource)
                ? featureType
                : featureType with { Resource = visible, Declared = featureType.Declared.WithoutWfs10Schema() });
        }

        return masked.MoveToImmutable();
    }

    // A request without type names whose every resource id names a published type reads only those
    // types. The other types would match no id, so the result is unchanged and each skipped type saves a
    // count. Callers pass no ids when a filter is present: its ids are merged later.
    private static ImmutableArray<WfsFeatureTypeDescriptor> SelectRequestedFeatureTypes(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        string[] requestedTypes,
        string? typeSelectingResourceId)
    {
        var selected = ResolveRequestedFeatureTypes(publishedTypes, requestedTypes);
        if (requestedTypes.Length > 0 || typeSelectingResourceId is not { } resourceId || string.IsNullOrWhiteSpace(resourceId))
        {
            return selected;
        }

        var namedLayerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in resourceId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (FindFeatureIdOwner(selected, id) is not { } owner)
            {
                return selected;
            }

            namedLayerIds.Add(owner.Publication.Metadata.Id);
        }

        // A list with no ids (such as ",") is no id filter, so every type stays selected.
        return namedLayerIds.Count == 0
            ? selected
            : selected.Where(featureType => namedLayerIds.Contains(featureType.Publication.Metadata.Id)).ToImmutableArray();
    }

    // A feature id is "<service>.<layer>.<id>". Names may hold dots, so the longest type prefix owns the id.
    private static WfsFeatureTypeDescriptor? FindFeatureIdOwner(
        IEnumerable<WfsFeatureTypeDescriptor> featureTypes,
        string featureId)
        => featureTypes
            .Where(featureType => featureId.Length > featureType.FeatureIdPrefix.Length
                && featureId.StartsWith(featureType.FeatureIdPrefix, StringComparison.Ordinal))
            .MaxBy(static featureType => featureType.FeatureIdPrefix.Length);

    private static string? ResourceIdSelectingTypes(string? resourceId, string? filter)
        => string.IsNullOrWhiteSpace(filter) ? resourceId : null;

    private static ImmutableArray<WfsFeatureTypeDescriptor> ResolveRequestedFeatureTypes(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        string[] requestedTypes)
    {
        if (requestedTypes.Length == 0)
        {
            return publishedTypes;
        }

        var matches = ImmutableArray.CreateBuilder<WfsFeatureTypeDescriptor>();
        var selectedLayerIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var requestedType in requestedTypes)
        {
            foreach (var featureType in MatchRequestedType(publishedTypes, requestedType))
            {
                if (selectedLayerIds.Add(featureType.Publication.Metadata.Id))
                {
                    matches.Add(featureType);
                }
            }
        }

        return matches.ToImmutable();
    }

    // "<service>:<layer>" names one type. A client that binds the type's namespace to a prefix of
    // its own still resolves by layer name, unless that layer name is published by several services.
    private static WfsFeatureTypeDescriptor[] MatchRequestedType(
        IReadOnlyCollection<WfsFeatureTypeDescriptor> publishedTypes,
        string requestedType)
    {
        var matches = FindRequestedTypeMatches(publishedTypes, requestedType);
        if (matches.Length > 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"Feature type '{requestedType.Trim()}' is ambiguous; use one of: {string.Join(", ", matches.Select(static match => match.QualifiedName))}.",
                "typeNames");
        }

        return matches;
    }

    private static WfsFeatureTypeDescriptor[] FindRequestedTypeMatches(
        IReadOnlyCollection<WfsFeatureTypeDescriptor> publishedTypes,
        string requestedType)
    {
        var requested = requestedType.Trim();
        var exact = publishedTypes
            .Where(featureType => string.Equals(featureType.QualifiedName, requested, StringComparison.Ordinal))
            .ToArray();
        if (exact.Length > 0 || NamesPublishedPrefix(publishedTypes, requested))
        {
            return exact;
        }

        var localName = FilterExpressionHelpers.NormalizeIdentifier(requested);
        return publishedTypes
            .Where(featureType => string.Equals(featureType.LocalName, localName, StringComparison.Ordinal))
            .ToArray();
    }

    private static bool NamesPublishedPrefix(IEnumerable<WfsFeatureTypeDescriptor> publishedTypes, string requestedType)
    {
        var separatorIndex = requestedType.IndexOf(':', StringComparison.Ordinal);
        return separatorIndex > 0 && publishedTypes.Any(featureType =>
            string.Equals(featureType.NamespacePrefix, requestedType[..separatorIndex], StringComparison.Ordinal));
    }


    private static string[] GetUnknownRequestedFeatureTypes(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        string[] requestedTypes)
    {
        if (requestedTypes.Length == 0)
        {
            return [];
        }

        return requestedTypes
            .Where(requestedType => FindRequestedTypeMatches(publishedTypes, requestedType).Length == 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }


    private async Task<bool> RequiresAuthenticationForWithheldTypesAsync(
        HttpContext context,
        string[] unknownTypes,
        CancellationToken cancellationToken)
    {
        var allPublishedTypes = await GetAllPublishedFeatureTypesAsync(
            context,
            cancellationToken).ConfigureAwait(false);
        return unknownTypes.Any(name => GetUnknownRequestedFeatureTypes(allPublishedTypes, [name]).Length == 0)
            && context.User.Identity?.IsAuthenticated != true;
    }


    private async Task<FeatureType> BuildFeatureTypeAsync(
        WfsFeatureTypeDescriptor featureType,
        CancellationToken cancellationToken)
    {
        var resource = featureType.Resource;
        var srid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var otherCrs = BuildOtherCrsIdentifiers(srid, _dataSourceProvider);
        var descriptive = DescriptiveMetadataResolver.ForDataset(
            featureType.Snapshot.Graph, new(resource, featureType.Service, featureType.Publication));

        return new FeatureType
        {
            Name = featureType.QualifiedName,
            Title = descriptive.Title,
            Abstract = descriptive.Description,
            Keywords = BuildKeywords(resource, descriptive.Keywords),
            DefaultCRS = FormatCrs(srid),
            OtherCRS = otherCrs.Length == 0 ? null : otherCrs,
            OutputFormats = new OutputFormats
            {
                Formats = Wfs20Utilities.OutputFormats.All.ToArray()
            },
            WGS84BoundingBox = await BuildWgs84BoundingBoxAsync(resource, cancellationToken).ConfigureAwait(false)
        };
    }

    internal static string[] BuildOtherCrsIdentifiers(int srid, string? dataSourceProvider)
    {
        var supportsOutputTransformation = !string.Equals(dataSourceProvider, "mysql", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(dataSourceProvider, "mariadb", StringComparison.OrdinalIgnoreCase);
        return (supportsOutputTransformation ? Wfs20Utilities.Crs84Identifiers : [])
            .Where(identifier => !string.Equals(identifier, FormatCrs(srid), StringComparison.OrdinalIgnoreCase))
            .Concat(supportsOutputTransformation ? [FormatCrs(3857)] : [])
            .Where(identifier => !string.Equals(identifier, FormatCrs(srid), StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<FeatureType[]> BuildFeatureTypesAsync(
        IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes,
        CancellationToken cancellationToken)
    {
        var built = await RequestFanOut.SelectAsync(
            featureTypes,
            (featureType, typeCancellation) => CapabilitiesLayerBuilder.TryBuildAsync(
                () => BuildFeatureTypeAsync(featureType, typeCancellation),
                featureType.Publication.Metadata.Id,
                _logger),
            cancellationToken).ConfigureAwait(false);
        return built.OfType<FeatureType>().ToArray();
    }


    private static string[] BuildKeywords(MetadataV2Object resource, IReadOnlyList<string> describedKeywords)
    {
        var keywords = new List<string>
        {
            "wfs",
            "feature"
        };

        keywords.AddRange(describedKeywords);

        if (!string.IsNullOrWhiteSpace(resource.Metadata.Name))
        {
            keywords.AddRange(resource.Metadata.Name
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(word => word.ToLowerInvariant()));
        }

        var geometryType = resource.ReadGeometryType();
        if (geometryType != MetadataV2GeometryType.None)
        {
            keywords.Add(geometryType.ToString().ToLowerInvariant());
        }

        return keywords
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }


    private async Task<WGS84BoundingBox?> BuildWgs84BoundingBoxAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        var bbox = resource.ReadBbox();
        if (bbox is null)
        {
            return null;
        }

        var srid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var transformedExtent = await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                bbox.West,
                bbox.South,
                bbox.East,
                bbox.North,
                srid,
                _coordinateTransformService,
                cancellationToken)
            .ConfigureAwait(false);
        if (transformedExtent is null)
        {
            return null;
        }

        return new WGS84BoundingBox
        {
            LowerCorner = $"{FormatCoordinate(transformedExtent.Value.MinLon)} {FormatCoordinate(transformedExtent.Value.MinLat)}",
            UpperCorner = $"{FormatCoordinate(transformedExtent.Value.MaxLon)} {FormatCoordinate(transformedExtent.Value.MaxLat)}"
        };
    }


    private static string FormatCoordinate(double value) => value.ToString("0.###############", CultureInfo.InvariantCulture);

    private static string FormatCrs(int srid) => $"urn:ogc:def:crs:EPSG::{srid}";

    private const string Crs84Urn = "urn:ogc:def:crs:OGC:1.3:CRS84";

    // A CRS84 response is labelled with the CRS84 URN, because the EPSG:4326 URN declares latitude first and a conforming reader would swap the axes.
    private static string FormatCrs(int srid, AxisOrder axisOrder)
        => srid == SpatialReference.WGS84.Wkid && axisOrder == AxisOrder.EastNorth
            ? Crs84Urn
            : FormatCrs(srid);

    private readonly record struct WfsFeatureCountLimits(int DefaultCount, int MaxCount);

    private static OperationsMetadata BuildOperationsMetadata(string wfsUrl, WfsFeatureCountLimits countLimits)
    {
        return new OperationsMetadata
        {
            Operations =
            [
                CreateOperation(Wfs20Utilities.Operations.GetCapabilities, wfsUrl,
                [
                    CreateParameter("AcceptVersions", Wfs20Utilities.Version),
                    CreateParameter("Sections", "ServiceIdentification", "ServiceProvider", "OperationsMetadata", "FeatureTypeList", "Filter_Capabilities"),
                    CreateParameter("AcceptFormats", "application/xml")
                ]),
                CreateOperation(Wfs20Utilities.Operations.DescribeFeatureType, wfsUrl,
                [
                    CreateParameter("outputFormat", "application/xml"),
                    CreateParameter("typeNames", allowAnyValue: true)
                ]),
                CreateOperation(Wfs20Utilities.Operations.GetFeature, wfsUrl,
                [
                    CreateParameter("outputFormat", Wfs20Utilities.OutputFormats.All.ToArray()),
                    CreateParameter("typeNames", allowAnyValue: true),
                    CreateParameter("count", allowAnyValue: true),
                    CreateParameter("startIndex", allowAnyValue: true),
                    CreateParameter("sortBy", allowAnyValue: true),
                    CreateParameter("filter", allowAnyValue: true),
                    CreateParameter("bbox", allowAnyValue: true),
                    CreateParameter("resourceId", allowAnyValue: true),
                    CreateParameter("propertyName", allowAnyValue: true),
                    CreateParameter("srsName", allowAnyValue: true),
                    CreateParameter("resolve", "none", "local")
                ]),
                CreateOperation(Wfs20Utilities.Operations.GetPropertyValue, wfsUrl,
                [
                    CreateParameter(
                        "outputFormat",
                        Wfs20Utilities.OutputFormats.Gml32,
                        Wfs20Utilities.OutputFormats.GeoJson,
                        Wfs20Utilities.OutputFormats.Json),
                    CreateParameter("typeNames", allowAnyValue: true),
                    CreateParameter("valueReference", allowAnyValue: true),
                    CreateParameter("count", allowAnyValue: true),
                    CreateParameter("startIndex", allowAnyValue: true),
                    CreateParameter("filter", allowAnyValue: true),
                    CreateParameter("bbox", allowAnyValue: true),
                    CreateParameter("resourceId", allowAnyValue: true),
                    CreateParameter("srsName", allowAnyValue: true),
                    CreateParameter("resolve", "none", "local")
                ]),
                CreateOperation(Wfs20Utilities.Operations.Transaction, wfsUrl,
                [
                    CreateParameter("typeName", allowAnyValue: true),
                    CreateParameter("typeNames", allowAnyValue: true)
                ]),
                CreateOperation(Wfs20Utilities.Operations.ListStoredQueries, wfsUrl),
                CreateOperation(Wfs20Utilities.Operations.DescribeStoredQueries, wfsUrl,
                [
                    CreateParameter("storedquery_id", allowAnyValue: true)
                ]),
                CreateOperation(Wfs20Utilities.Operations.CreateStoredQuery, wfsUrl,
                [
                    CreateParameter("language", WfsQueryExpressionLanguage)
                ]),
                CreateOperation(Wfs20Utilities.Operations.DropStoredQuery, wfsUrl,
                [
                    CreateParameter("storedquery_id", allowAnyValue: true)
                ])
            ],
            Parameters =
            [
                CreateParameter("version", Wfs20Utilities.Version),
                CreateParameter("service", Wfs20Utilities.ServiceType)
            ],
            Constraints =
            [
                CreateBooleanConstraint("ImplementsBasicWFS", true),
                CreateBooleanConstraint("ImplementsTransactionalWFS", true),
                CreateBooleanConstraint("ImplementsLockingWFS", false),
                CreateBooleanConstraint("ImplementsInheritance", false),
                CreateBooleanConstraint("ImplementsRemoteResolve", false),
                CreateBooleanConstraint("ImplementsResultPaging", true),
                CreateBooleanConstraint("ImplementsStandardJoins", false),
                CreateBooleanConstraint("ImplementsSpatialJoins", false),
                CreateBooleanConstraint("ImplementsTemporalJoins", false),
                CreateBooleanConstraint("ImplementsFeatureVersioning", false),
                CreateBooleanConstraint("ManageStoredQueries", true),
                CreateBooleanConstraint("KVPEncoding", true),
                CreateBooleanConstraint("XMLEncoding", true),
                CreateBooleanConstraint("SOAPEncoding", false),
                CreateOpenConstraint("DefaultMaxFeatures", countLimits.DefaultCount.ToString(CultureInfo.InvariantCulture)),
                CreateOpenConstraint("CountDefault", countLimits.DefaultCount.ToString(CultureInfo.InvariantCulture)),
                CreateOpenConstraint("CountMax", countLimits.MaxCount.ToString(CultureInfo.InvariantCulture))
            ]
        };
    }


    private static Operation CreateOperation(string name, string url, Parameter[]? parameters = null)
    {
        return new Operation
        {
            Name = name,
            DCP =
            [
                new DCP
                {
                    Http = new Http
                    {
                        Get = [new Models.HttpMethod { Href = url }],
                        Post = [new Models.HttpMethod { Href = url }]
                    }
                }
            ],
            Parameters = parameters
        };
    }


    private static Parameter CreateParameter(string name, params string[] allowedValues)
    {
        return new Parameter
        {
            Name = name,
            AllowedValues = allowedValues.Length > 0 ? new AllowedValues { Values = allowedValues } : null,
            AnyValue = allowedValues.Length == 0 ? new object() : null
        };
    }


    private static Constraint CreateBooleanConstraint(string name, bool defaultValue)
    {
        return new Constraint
        {
            Name = name,
            AllowedValues = new AllowedValues
            {
                Values = defaultValue ? ["TRUE", "FALSE"] : ["FALSE"]
            },
            DefaultValue = defaultValue ? "TRUE" : "FALSE"
        };
    }


    private static Constraint CreateOpenConstraint(string name, string defaultValue)
    {
        return new Constraint
        {
            Name = name,
            AnyValue = new object(),
            DefaultValue = defaultValue
        };
    }


    internal static FilterCapabilities BuildFilterCapabilities()
    {
        return new FilterCapabilities
        {
            Conformance = new FesConformance
            {
                Constraints =
                [
                    // Core query capabilities
                    CreateBooleanFesConstraint("ImplementsQuery", true),
                    CreateBooleanFesConstraint("ImplementsAdHocQuery", true),
                    CreateBooleanFesConstraint("ImplementsResourceId", true),

                    // Filter encoding capabilities per OGC Filter Encoding 2.0
                    CreateBooleanFesConstraint("ImplementsMinStandardFilter", true),
                    CreateBooleanFesConstraint("ImplementsStandardFilter", true),
                    CreateBooleanFesConstraint("ImplementsMinimumXPath", true),
                    CreateBooleanFesConstraint("ImplementsSchemaElementFunc", false),

                    // Spatial filter capabilities
                    CreateBooleanFesConstraint("ImplementsMinSpatialFilter", true),
                    CreateBooleanFesConstraint("ImplementsSpatialFilter", true),

                    // Temporal filter capabilities
                    CreateBooleanFesConstraint("ImplementsMinTemporalFilter", true),
                    CreateBooleanFesConstraint("ImplementsTemporalFilter", false),

                    // Additional FES 2.0 conformance classes (OGC 09-026r2 Table 13)
                    CreateBooleanFesConstraint("ImplementsVersionNav", false),
                    CreateBooleanFesConstraint("ImplementsSorting", true),
                    CreateBooleanFesConstraint("ImplementsExtendedOperators", false),
                    CreateBooleanFesConstraint("ImplementsFunctions", false)
                ]
            },
            IdCapabilities = new IdCapabilities
            {
                ResourceIdentifiers =
                [
                    new ResourceIdentifier { Name = "id" },
                    new ResourceIdentifier { Name = "objectid" },
                    new ResourceIdentifier { Name = "fid" },
                    new ResourceIdentifier { Name = "gml:id" }
                ]
            },
            ScalarCapabilities = new ScalarCapabilities
            {
                LogicalOperators = new object(),
                ComparisonOperators = new ComparisonOperators
                {
                    Operators =
                    [
                        // Basic comparison operators
                        new ComparisonOperator { Name = "PropertyIsEqualTo" },
                        new ComparisonOperator { Name = "PropertyIsNotEqualTo" },
                        new ComparisonOperator { Name = "PropertyIsLessThan" },
                        new ComparisonOperator { Name = "PropertyIsGreaterThan" },
                        new ComparisonOperator { Name = "PropertyIsLessThanOrEqualTo" },
                        new ComparisonOperator { Name = "PropertyIsGreaterThanOrEqualTo" },

                        // Pattern matching operators
                        new ComparisonOperator { Name = "PropertyIsLike" },

                        // Null checks
                        new ComparisonOperator { Name = "PropertyIsNil" },
                        new ComparisonOperator { Name = "PropertyIsNull" },

                        // Range operators
                        new ComparisonOperator { Name = "PropertyIsBetween" },

                        // Runtime supports the FES XML operators listed above.
                    ]
                }
            },
            SpatialCapabilities = new SpatialCapabilities
            {
                GeometryOperands = new GeometryOperands
                {
                    Operands =
                    [
                        // Basic geometry types
                        new GeometryOperand { Name = new XmlQualifiedName("Envelope", Wfs20Utilities.GmlNamespace) },
                        new GeometryOperand { Name = new XmlQualifiedName("Point", Wfs20Utilities.GmlNamespace) },
                        new GeometryOperand { Name = new XmlQualifiedName("LineString", Wfs20Utilities.GmlNamespace) },
                        new GeometryOperand { Name = new XmlQualifiedName("Curve", Wfs20Utilities.GmlNamespace) },
                        new GeometryOperand { Name = new XmlQualifiedName("Polygon", Wfs20Utilities.GmlNamespace) },
                        new GeometryOperand { Name = new XmlQualifiedName("Surface", Wfs20Utilities.GmlNamespace) }
                    ]
                },
                SpatialOperators = new SpatialOperators
                {
                    Operators =
                    [
                        // Topological operators (DE-9IM based)
                        new Models.SpatialOperator { Name = "BBOX" },
                        new Models.SpatialOperator { Name = "Intersects" },
                        new Models.SpatialOperator { Name = "Contains" },
                        new Models.SpatialOperator { Name = "Within" },
                        new Models.SpatialOperator { Name = "Crosses" },
                        new Models.SpatialOperator { Name = "Touches" },
                        new Models.SpatialOperator { Name = "Overlaps" },
                        new Models.SpatialOperator { Name = "Disjoint" },
                        new Models.SpatialOperator { Name = "Equals" },

                        // Distance operators
                        new Models.SpatialOperator { Name = "DWithin" },
                        new Models.SpatialOperator { Name = "Beyond" }
                    ]
                }
            },
            TemporalCapabilities = new TemporalCapabilities
            {
                TemporalOperands = new TemporalOperands
                {
                    Operands =
                    [
                        new TemporalOperand { Name = new XmlQualifiedName("TimeInstant", Wfs20Utilities.GmlNamespace) },
                        new TemporalOperand { Name = new XmlQualifiedName("TimePeriod", Wfs20Utilities.GmlNamespace) }
                    ]
                },
                TemporalOperators = new TemporalOperators
                {
                    Operators =
                    [
                        new Models.TemporalOperator { Name = "After" },
                        new Models.TemporalOperator { Name = "Before" },
                        new Models.TemporalOperator { Name = "During" },
                        new Models.TemporalOperator { Name = "TEquals" }
                    ]
                }
            }
        };
    }

    private static FesConstraint CreateBooleanFesConstraint(string name, bool defaultValue)
    {
        return new FesConstraint
        {
            Name = name,
            AllowedValues = new AllowedValues
            {
                Values = defaultValue ? ["TRUE", "FALSE"] : ["FALSE"]
            },
            DefaultValue = defaultValue ? "TRUE" : "FALSE"
        };
    }


    private static bool ShouldIncludeCapabilitiesSection(
        IReadOnlySet<string>? requestedSections,
        string sectionName)
    {
        return requestedSections is null ||
               requestedSections.Count == 0 ||
               requestedSections.Contains(sectionName);
    }


}
