// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;
using NetTopologySuite.Index.Strtree;

namespace Honua.Geoprocessing.Execution;

internal sealed class SpatialCandidateBudget
{
    private readonly long _limit;
    private readonly string _operation;
    private long _evaluated;

    internal SpatialCandidateBudget(string operation, long limit = SpatialJoinSupport.MatchBudget.DefaultCandidateEvaluations)
    {
        _operation = operation;
        _limit = limit;
    }

    internal void ChargeCandidate()
    {
        _evaluated++;
        if (_evaluated > _limit)
        {
            throw new TransformInputException(
                $"{_operation} exceeded the cumulative candidate budget of {_limit} spatial comparisons; "
                + "narrow the selection (where/bbox) or reduce the search radius.");
        }
    }

    internal void ChargeCandidates(long count)
    {
        if (count <= 0)
        {
            return;
        }

        if (count > _limit - _evaluated)
        {
            _evaluated = _limit + 1;
            throw new TransformInputException(
                $"{_operation} exceeded the cumulative candidate budget of {_limit} spatial comparisons; "
                + "narrow the selection (where/bbox) or reduce the search radius.");
        }

        _evaluated += count;
    }

    internal static STRtree<int> BuildIndexedOrdinals(
        IReadOnlyList<IFeature> features,
        CancellationToken cancellationToken)
    {
        var index = new STRtree<int>();
        for (var i = 0; i < features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var geometry = features[i].Geometry;
            if (geometry is not null && !geometry.IsEmpty)
            {
                index.Insert(geometry.EnvelopeInternal, i);
            }
        }

        index.Build();
        return index;
    }
}
