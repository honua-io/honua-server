// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Federation.Abstractions;
using Honua.Core.Features.Federation.Domain;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.Federation.Services;

internal sealed class FederationQueryPlanner : IFederationQueryPlanner
{
    public FederatedSourceCapabilities ResolveCapabilities(FederatedSourceKind kind) => kind switch
    {
        // Honua-to-Honua over gRPC shares the canonical filter model end to end, so every
        // predicate family pushes down.
        FederatedSourceKind.HonuaGrpc => new FederatedSourceCapabilities
        {
            SupportsAttributeFilterPushdown = true,
            SupportsSpatialFilterPushdown = true,
            SupportsExactSpatialRelationshipPushdown = true,
            SupportsTemporalFilterPushdown = true,
            SupportsOrderByPushdown = true,
            SupportsPagingPushdown = true,
        },

        // GSR GeoServices REST query accepts a SQL-like WHERE, an envelope, ORDER BY, and
        // result paging, but only envelope-grade spatial relationships and no first-class
        // temporal-interval predicate, so exact spatial relationships and temporal filters
        // are refined locally.
        FederatedSourceKind.EsriRest => new FederatedSourceCapabilities
        {
            SupportsAttributeFilterPushdown = true,
            SupportsSpatialFilterPushdown = true,
            SupportsExactSpatialRelationshipPushdown = false,
            SupportsTemporalFilterPushdown = false,
            SupportsOrderByPushdown = true,
            SupportsPagingPushdown = true,
        },

        // OGC API - Features / WFS accept CQL2 attribute predicates and a bbox, but the
        // baseline conformance classes do not guarantee exact spatial relationships,
        // temporal filtering, or ordering, so those are refined locally.
        FederatedSourceKind.OgcWfs => new FederatedSourceCapabilities
        {
            SupportsAttributeFilterPushdown = true,
            SupportsSpatialFilterPushdown = true,
            SupportsExactSpatialRelationshipPushdown = false,
            SupportsTemporalFilterPushdown = false,
            SupportsOrderByPushdown = false,
            SupportsPagingPushdown = true,
        },

        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown federated source kind."),
    };

    public FederationQueryPlan Plan(FederatedSourceDescriptor source, in FeatureQuery query, bool joinsLocalLayer)
    {
        ArgumentNullException.ThrowIfNull(source);

        var capabilities = ResolveCapabilities(source.Kind);
        var decisions = ImmutableArray.CreateBuilder<FederationPredicateDecision>();

        if (HasAttributeFilter(query))
        {
            decisions.Add(Decide(
                FederationPredicateKind.AttributeFilter,
                capabilities.SupportsAttributeFilterPushdown,
                "attribute (WHERE / object-id) predicate"));
        }

        if (query.SpatialFilter is { } spatial)
        {
            var exact = RequiresExactSpatialRelationship(spatial);
            var pushed = capabilities.SupportsSpatialFilterPushdown &&
                (!exact || capabilities.SupportsExactSpatialRelationshipPushdown);

            var reason = !capabilities.SupportsSpatialFilterPushdown
                ? "spatial predicate unsupported remotely"
                : exact && !capabilities.SupportsExactSpatialRelationshipPushdown
                    ? "exact spatial relationship refined locally over a pushed-down envelope superset"
                    : "spatial (envelope) predicate";

            decisions.Add(new FederationPredicateDecision(FederationPredicateKind.SpatialFilter, pushed, reason));
        }

        if (query.TemporalFilter is not null)
        {
            decisions.Add(Decide(
                FederationPredicateKind.TemporalFilter,
                capabilities.SupportsTemporalFilterPushdown,
                "temporal interval predicate"));
        }

        if (query.OrderBy is { IsDefaultOrEmpty: false })
        {
            decisions.Add(Decide(
                FederationPredicateKind.OrderBy,
                capabilities.SupportsOrderByPushdown,
                "result ordering"));
        }

        if (query.Limit is not null || query.Offset is not null)
        {
            // Paging can only push down when ordering and every filter predicate also push down
            // and no local join is required; otherwise remote OFFSET/LIMIT would truncate candidate
            // rows before local refinement runs.
            var orderPushedDown = !(query.OrderBy is { IsDefaultOrEmpty: false }) || capabilities.SupportsOrderByPushdown;
            var allFiltersPushedDown = decisions.All(static d =>
                d.Predicate is not (FederationPredicateKind.AttributeFilter
                    or FederationPredicateKind.SpatialFilter
                    or FederationPredicateKind.TemporalFilter)
                || d.PushedDown);
            var pushed = capabilities.SupportsPagingPushdown
                && orderPushedDown
                && allFiltersPushedDown
                && !joinsLocalLayer;
            var reason = !capabilities.SupportsPagingPushdown
                ? "paging unsupported remotely; over-fetch and page locally"
                : !orderPushedDown
                    ? "ordering refined locally, so paging is applied locally after the sort"
                    : !allFiltersPushedDown
                        ? "filter predicates refined locally, so paging is applied locally after filtering"
                        : joinsLocalLayer
                            ? "local join required, so paging is applied locally after the join"
                            : "offset/limit paging";

            decisions.Add(new FederationPredicateDecision(FederationPredicateKind.Paging, pushed, reason));
        }

        return new FederationQueryPlan
        {
            SourceId = source.Id,
            Capabilities = capabilities,
            Decisions = decisions.ToImmutable(),
            RequiresLocalJoin = joinsLocalLayer,
        };
    }

    private static FederationPredicateDecision Decide(FederationPredicateKind kind, bool supported, string label) =>
        new(kind, supported, supported ? $"{label} pushed to remote source" : $"{label} refined locally");

    private static bool HasAttributeFilter(in FeatureQuery query) =>
        !string.IsNullOrWhiteSpace(query.Where) ||
        query.SqlFilter is not null ||
        query.AfterFeatureId is not null ||
        (query.ObjectIds is { IsDefaultOrEmpty: false });

    private static bool RequiresExactSpatialRelationship(in SpatialFilter spatial) =>
        spatial.SpatialRelationship switch
        {
            SpatialRelationship.Intersects => false,
            SpatialRelationship.EnvelopeIntersects => false,
            _ => true,
        };
}
