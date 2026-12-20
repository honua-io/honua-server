// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Services;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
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
    // Type names are unique across the WFS endpoint. A declared namespace keeps its prefix only while
    // the prefix and URI belong to no service and no other declaration, and the declared type name
    // names no other dataset; otherwise the type falls back to its service namespace. Claims are
    // settled over every WFS publication, so a caller's view never changes a name.
    private sealed class WfsTypeNaming
    {
        // Only names are global. The snapshot identity separates catalogs even when revision
        // and ETag match. A weak key lets superseded snapshots and their names expire together.
        private static readonly ConditionalWeakTable<MetadataV2GraphSnapshot, WfsTypeNaming> BySnapshot = new();

        private readonly MetadataV2GraphSnapshot _snapshot;
        private readonly IReadOnlyDictionary<string, string> _servicePrefixes;
        private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, OgcLayerName>> _layerNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _uriByDeclaredPrefix = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string ServiceId, string DatasetId)> _ownerByDeclaredTypeName = new(StringComparer.Ordinal);
        private readonly HashSet<string> _layersKeepingDeclaredNamespace = new(StringComparer.Ordinal);

        public static WfsTypeNaming For(MetadataV2GraphSnapshot snapshot)
            => BySnapshot.GetValue(snapshot, static graph => new WfsTypeNaming(graph));

        private WfsTypeNaming(MetadataV2GraphSnapshot snapshot)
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
            var names = _layerNames.GetOrAdd(
                service.Metadata.Id,
                static (_, state) => OgcLayerName.ForService(state.Snapshot, state.Service),
                (Snapshot: _snapshot, Service: service));
            return names[publication.Metadata.Id].LayerPart;
        }

        private static bool IsWfsService(MetadataV2Service service)
            => MetadataV2ServiceProtocols.IsProtocolEnabled(service, MetadataV2ServiceProtocols.Wfs20);

        private void SettleDeclaredNamespaces()
        {
            foreach (var publication in _snapshot.Graph.Publications.OrderBy(static publication => publication.Metadata.Id, StringComparer.Ordinal))
            {
                if (!_snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                    || !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, MetadataV2ServiceProtocols.Wfs20)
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
}
