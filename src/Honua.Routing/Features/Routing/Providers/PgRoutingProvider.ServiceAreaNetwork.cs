// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal sealed partial class PgRoutingProvider
{
    private const int WgsSrid = 4326;
    private const int NetworkReadRetryAfterSeconds = 5;

    public async Task<bool> IsNetworkAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Origins snap through a geography cast, so only a WGS 84 network can be solved.
            var dataset = await _datasetResolver.ResolveAsync(_networkDatasetId, cancellationToken).ConfigureAwait(false);
            if (dataset is not { Srid: WgsSrid })
            {
                return false;
            }

            if (!NetworkDatasetValidation.IsValidTableIdentifier(dataset.EdgeTable)
                || !NetworkDatasetValidation.IsValidTableIdentifier(dataset.VertexTable))
            {
                return false;
            }

            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await HasNetworkSchemaAsync(session, dataset, cancellationToken).ConfigureAwait(false)
                && await HasNetworkRowsAsync(session, dataset, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (MayPassSoon(exception))
        {
            _logger.NetworkReadFailed(_networkDatasetId, exception);
            throw new ServiceUnavailableException("The road network cannot be read at the moment.", NetworkReadRetryAfterSeconds);
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException)
        {
            _logger.NetworkProbeFailed(_networkDatasetId, exception);
            return false;
        }
    }

    private static bool MayPassSoon(Exception exception)
        => exception is ServiceUnavailableException or TimeoutException or DbException { IsTransient: true };

    private static Task<bool> HasNetworkSchemaAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        CancellationToken cancellationToken)
        => session.QuerySingleOrDefaultAsync(
            """
            SELECT EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'pgr_drivingdistance')
                AND to_regclass(@edge_table) IS NOT NULL
                AND to_regclass(@vertex_table) IS NOT NULL
            """,
            static row => row.GetFieldValue<bool>(0),
            new Dictionary<string, object?>
            {
                ["edge_table"] = dataset.EdgeTable,
                ["vertex_table"] = dataset.VertexTable,
            },
            cancellationToken);

    private static Task<bool> HasNetworkRowsAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        CancellationToken cancellationToken)
        => session.QuerySingleOrDefaultAsync(
            $"""
            SELECT EXISTS (SELECT 1 FROM {dataset.EdgeTable})
                AND EXISTS (SELECT 1 FROM {dataset.VertexTable})
            """,
            static row => row.GetFieldValue<bool>(0),
            parameters: null,
            cancellationToken);

    // A distance area weighs each edge by its geodesic length in meters and keeps the profile's
    // closed directions, which have a negative or null profile cost.
    private static string ServiceAreaEdgesSql(
        NetworkDataset dataset,
        RoutingTravelProfile profile,
        ServiceAreaSolveRequest request)
    {
        var weighted = request.Impedance == ServiceAreaImpedance.Distance
            ? profile with
            {
                ForwardCostColumn = EdgeLengthUnlessClosed(profile.ForwardCostColumn),
                ReverseCostColumn = EdgeLengthUnlessClosed(profile.ReverseCostColumn),
            }
            : profile;
        return request.TravelDirection == ServiceAreaTravelDirection.ToFacility
            ? ReversedEdgesSql(dataset, weighted)
            : OutboundEdgesSql(dataset, weighted);
    }

    private static string EdgeLengthUnlessClosed(string costColumn)
        => $"CASE WHEN {NetworkEdgeCost.ClosedWhenNull(costColumn)} < 0 THEN -1 ELSE ST_Length(the_geom::geography) END";

    private double ServiceAreaBreakCost(ServiceAreaSolveRequest request, double toBreak)
        => request.Impedance == ServiceAreaImpedance.Distance
            ? toBreak
            : RoutingCostUnitConverter.MinutesToCost(toBreak, _costUnit);
}
