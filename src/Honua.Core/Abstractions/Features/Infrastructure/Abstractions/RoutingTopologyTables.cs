// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Abstractions;

// The routing network the server builds in its own database: the road edges and the vertices pgRouting derives.
public static class RoutingTopologyTables
{
    public const string Schema = "public";

    public const string Edges = "ways";

    public const string Vertices = "ways_vertices_pgr";

    public const string QualifiedEdges = $"{Schema}.{Edges}";

    public const string QualifiedVertices = $"{Schema}.{Vertices}";
}
