// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit.Attributes;

namespace Honua.Routing.UnitTests;

public sealed class AuditFixPlatform_RoutingTests
{
    [UnitTest]
    public void JOB01_ReversedEdgesSql_SwapsCostsWithoutDoubleInvertingSourceAndTarget()
    {
        var profile = new RoutingTravelProfile("driving", "cost_min", "reverse_cost_min");
        var dataset = new NetworkDataset(
            "city-roads",
            "City Roads",
            "honua.network_edges",
            "honua.network_vertices",
            4326)
        {
            TravelProfiles = [profile],
        };

        var sql = PgRoutingProvider.ReversedEdgesSql(dataset, profile);

        Assert.Contains("SELECT gid AS id, source, target, COALESCE(reverse_cost_min, -1) AS cost, COALESCE(cost_min, -1) AS reverse_cost FROM honua.network_edges", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("target AS source", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("source AS target", sql, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void JOB02_ComputeShadowTableNames_AvoidsSanitizationCollisionsAndEnforcesPostgresIdentifierLimit()
    {
        var (hyphenEdges, hyphenVertices) = NetworkTopologyShadowTopologyBuilder.ComputeShadowTableNames("city-roads", 1, 1);
        var (underscoreEdges, underscoreVertices) = NetworkTopologyShadowTopologyBuilder.ComputeShadowTableNames("city_roads", 1, 1);

        Assert.NotEqual(hyphenEdges, underscoreEdges);
        Assert.NotEqual(hyphenVertices, underscoreVertices);

        var longId = new string('a', 256);
        var (longEdges1, longVertices1) = NetworkTopologyShadowTopologyBuilder.ComputeShadowTableNames(longId, 1, 1);
        var (longEdges2, longVertices2) = NetworkTopologyShadowTopologyBuilder.ComputeShadowTableNames(longId, 2, 1);

        Assert.NotEqual(longEdges1, longEdges2);
        Assert.NotEqual(longVertices1, longVertices2);
        Assert.NotEqual(longEdges1, longVertices1);

        static string Unqualified(string fqName) => fqName.Split('.', 2)[1];
        foreach (var table in new[] { hyphenEdges, hyphenVertices, longEdges1, longVertices1, longEdges2, longVertices2 })
        {
            Assert.True(Encoding.UTF8.GetByteCount(Unqualified(table)) <= 63, $"Identifier '{table}' exceeds PostgreSQL 63-byte limit.");
        }
    }
}
