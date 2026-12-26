// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Infrastructure.Observability;

internal sealed record LayerUsageObservation(
    string Protocol,
    string Operation,
    IReadOnlyList<string> LayerIds)
{
    public string? Service { get; init; }
    public string? Bbox { get; init; }
}

// Per-request holder enabled only when LayerUsageSamplingMiddleware decides to sample the request.
// Protocols call Record/RecordPublication after resolving layers so usage matches what was actually served.
internal static class LayerUsageContext
{
    private static readonly object HolderKey = new();

    internal static void Enable(HttpContext context)
    {
        if (!context.Items.ContainsKey(HolderKey))
        {
            context.Items[HolderKey] = new ObservationHolder();
        }
    }

    internal static void Record(HttpContext context, LayerUsageObservation observation)
    {
        if (context.Items.TryGetValue(HolderKey, out var value)
            && value is ObservationHolder holder)
        {
            holder.Merge(observation);
        }
    }

    internal static void RecordPublication(
        HttpContext context,
        MetadataV2Service? service,
        MetadataV2Layer publication)
    {
        if (!context.Items.TryGetValue(HolderKey, out var value)
            || value is not ObservationHolder holder)
        {
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var protocol = InferProtocol(path, context.Request.Query);
        var layerId = ResolveLayerId(protocol, publication);
        if (string.IsNullOrWhiteSpace(layerId))
        {
            return;
        }

        holder.Merge(new LayerUsageObservation(protocol, InferOperation(context.Request), [layerId])
        {
            Service = service?.EffectivePublicName,
            Bbox = FirstQueryValue(context.Request.Query, "bbox", "BBOX", "geometry")
        });
    }

    internal static void RecordPublications(
        HttpContext context,
        MetadataV2Service? service,
        IReadOnlyList<MetadataV2Layer> publications)
    {
        if (publications.Count == 0
            || !context.Items.TryGetValue(HolderKey, out var value)
            || value is not ObservationHolder holder)
        {
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var protocol = InferProtocol(path, context.Request.Query);
        var layerIds = publications
            .Select(publication => ResolveLayerId(protocol, publication))
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (layerIds.Length == 0)
        {
            return;
        }

        holder.Merge(new LayerUsageObservation(protocol, InferOperation(context.Request), layerIds)
        {
            Service = service?.EffectivePublicName,
            Bbox = FirstQueryValue(context.Request.Query, "bbox", "BBOX", "geometry")
        });
    }

    internal static LayerUsageObservation? GetObservation(HttpContext context)
        => context.Items.TryGetValue(HolderKey, out var value)
           && value is ObservationHolder holder
            ? holder.ToObservation()
            : null;

    private static string? ResolveLayerId(string protocol, MetadataV2Layer publication)
    {
        if (string.Equals(protocol, "geoservices", StringComparison.Ordinal))
        {
            return publication.LayerIndex?.ToString(CultureInfo.InvariantCulture)
                ?? publication.ServiceLocalId
                ?? publication.Metadata.Id;
        }

        return !string.IsNullOrWhiteSpace(publication.ServiceLocalId)
            ? publication.ServiceLocalId
            : publication.LayerIndex?.ToString(CultureInfo.InvariantCulture)
                ?? publication.Metadata.Id;
    }

    private static string InferProtocol(string path, IQueryCollection query)
    {
        var queryService = FirstQueryValue(query, "SERVICE", "service");
        if (queryService is not null)
        {
            var normalized = queryService.ToLowerInvariant();
            if (normalized is "wms" or "wfs" or "wcs" or "wmts")
            {
                return normalized;
            }
        }

        if (path.Contains("FeatureServer", StringComparison.OrdinalIgnoreCase)
            || path.Contains("MapServer", StringComparison.OrdinalIgnoreCase)
            || path.Contains("ImageServer", StringComparison.OrdinalIgnoreCase)
            || path.Contains("VectorTileServer", StringComparison.OrdinalIgnoreCase))
        {
            return "geoservices";
        }

        if (path.Contains("/wmts", StringComparison.OrdinalIgnoreCase))
        {
            return "wmts";
        }

        if (path.Contains("/wms", StringComparison.OrdinalIgnoreCase))
        {
            return "wms";
        }

        if (path.Contains("/wfs", StringComparison.OrdinalIgnoreCase))
        {
            return "wfs";
        }

        if (path.Contains("/wcs", StringComparison.OrdinalIgnoreCase))
        {
            return "wcs";
        }

        if (path.Contains("/collections/", StringComparison.OrdinalIgnoreCase))
        {
            return "ogc-api";
        }

        return path.Contains("/odata", StringComparison.OrdinalIgnoreCase) ? "odata" : "unknown";
    }

    private static string InferOperation(HttpRequest request)
    {
        var queryOp = FirstQueryValue(request.Query, "REQUEST", "request");
        if (!string.IsNullOrWhiteSpace(queryOp))
        {
            return queryOp;
        }

        var path = request.Path.Value ?? string.Empty;
        if (path.Contains("/services/", StringComparison.OrdinalIgnoreCase))
        {
            var lastSlash = path.LastIndexOf('/');
            if (lastSlash >= 0 && lastSlash + 1 < path.Length)
            {
                return path[(lastSlash + 1)..];
            }
        }

        return request.Method;
    }

    private static string? FirstQueryValue(IQueryCollection query, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (query.TryGetValue(key, out var values) && !string.IsNullOrWhiteSpace(values.ToString()))
            {
                return values.ToString().Trim();
            }
        }

        return null;
    }

    private sealed class ObservationHolder
    {
        private string? _protocol;
        private string? _operation;
        private string? _service;
        private string? _bbox;
        private readonly HashSet<string> _layerIds = new(StringComparer.OrdinalIgnoreCase);

        public void Merge(LayerUsageObservation observation)
        {
            _protocol ??= observation.Protocol;
            _operation ??= observation.Operation;
            _service ??= observation.Service;
            _bbox ??= observation.Bbox;
            foreach (var layerId in observation.LayerIds)
            {
                if (!string.IsNullOrWhiteSpace(layerId))
                {
                    _layerIds.Add(layerId);
                }
            }
        }

        public LayerUsageObservation? ToObservation()
            => _layerIds.Count == 0 || _protocol is null || _operation is null
                ? null
                : new LayerUsageObservation(_protocol, _operation, _layerIds.ToArray())
                {
                    Service = _service,
                    Bbox = _bbox
                };
    }
}
