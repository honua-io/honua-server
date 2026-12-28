// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Mcp.Provenance;

namespace Honua.Ai.Protocols.Mcp.Provenance;

internal sealed class McpProvenanceScope : IDisposable
{
    internal const string HttpContextItemKey = "honua.mcp.provenance.scope";

    private readonly HttpContext _httpContext;
    private readonly object? _previous;
    private readonly List<McpProvenanceLayerReference> _layers = [];
    private readonly HashSet<(string LayerId, string Version)> _seenLayers = [];
    private readonly List<McpReplayableRequest> _requests = [];
    private bool _disposed;

    private McpProvenanceScope(HttpContext httpContext, object? previous)
    {
        _httpContext = httpContext;
        _previous = previous;
    }

    public IReadOnlyList<McpProvenanceLayerReference> Layers => _layers;

    public IReadOnlyList<McpReplayableRequest> ExecutedRequests => _requests;

    public McpGeoprocessingProvenance? Geoprocessing { get; private set; }

    public string? LegacyProvenanceUri { get; private set; }

    public bool HasData => _layers.Count > 0 && _requests.Count > 0;

    public static McpProvenanceScope Begin(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Items.TryGetValue(HttpContextItemKey, out var previous);
        var scope = new McpProvenanceScope(httpContext, previous);
        httpContext.Items[HttpContextItemKey] = scope;
        return scope;
    }

    public static McpProvenanceScope? TryGet(HttpContext httpContext)
        => httpContext.Items.TryGetValue(HttpContextItemKey, out var value)
            ? value as McpProvenanceScope
            : null;

    public void RecordLayer(McpProvenanceLayerReference layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (_seenLayers.Add((layer.LayerId, layer.Version)))
        {
            _layers.Add(layer);
        }
    }

    public void RecordRequest(McpReplayableRequestInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        _requests.Add(McpReplayableRequestSanitizer.CreateRequest(input));
    }

    public void RecordGeoprocessing(McpGeoprocessingProvenance geoprocessing, string? legacyProvenanceUri = null)
    {
        ArgumentNullException.ThrowIfNull(geoprocessing);
        Geoprocessing = geoprocessing;
        LegacyProvenanceUri = legacyProvenanceUri;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_previous is not null)
        {
            _httpContext.Items[HttpContextItemKey] = _previous;
        }
        else
        {
            _httpContext.Items.Remove(HttpContextItemKey);
        }
    }
}
