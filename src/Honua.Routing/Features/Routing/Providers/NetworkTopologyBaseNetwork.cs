// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

// The network a draft edits. Edges of a rebuilt topology keep the ids they were staged with. Edges of a
// registered source table have no staged ids, so their gid and vertex keys are the ids that edits refer to.
internal sealed class NetworkTopologyBaseNetwork
{
    private readonly bool _isRebuiltTopology;

    public NetworkTopologyBaseNetwork(string? edgeTable, string? vertexTable)
    {
        EdgeTable = RequireTableIdentifier(edgeTable);
        VertexTable = RequireTableIdentifier(vertexTable);
        _isRebuiltTopology = NetworkTopologyShadowTopologyBuilder.IsShadowTable(EdgeTable);
    }

    public string EdgeTable { get; }

    public string VertexTable { get; }

    public string EdgeId => _isRebuiltTopology ? "e.edge_ref" : "e.gid::text";

    public string SourceVertexId => _isRebuiltTopology ? "sv.vertex_ref" : "e.source::text";

    public string TargetVertexId => _isRebuiltTopology ? "tv.vertex_ref" : "e.target::text";

    public string VertexId => _isRebuiltTopology ? "v.vertex_ref" : "v.id::text";

    public string EdgesWithVertices => _isRebuiltTopology
        ? $"{EdgeTable} e JOIN {VertexTable} sv ON sv.id = e.source JOIN {VertexTable} tv ON tv.id = e.target"
        : $"{EdgeTable} e";

    // Compares the key column itself rather than its text form, so the lookup can use the key's index.
    public (string Predicate, object Keys) MatchEdgeIds(IReadOnlyCollection<string> edgeIds)
        => _isRebuiltTopology
            ? ("e.edge_ref = ANY(@edge_keys)", edgeIds.ToArray())
            : ("e.gid = ANY(@edge_keys)", edgeIds.Select(ParseGid).OfType<long>().ToArray());

    private static long? ParseGid(string edgeId)
        => long.TryParse(edgeId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var gid)
            && string.Equals(gid.ToString(CultureInfo.InvariantCulture), edgeId, StringComparison.Ordinal)
                ? gid
                : null;

    private static string RequireTableIdentifier(string? identifier)
        => NetworkDatasetValidation.IsValidTableIdentifier(identifier)
            ? identifier!
            : throw new InvalidOperationException("The topology generation names an invalid table identifier.");
}
