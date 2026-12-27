// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.ImageServer.Services;

// Work allowed for the area or centroid of one request.
internal sealed class MensurationBudget(
    CancellationToken cancellationToken,
    long geodesicSteps = MensurationBudget.MaxGeodesicSteps)
{
    // An edge takes one step for every 10 km, and at least one, so this is about 5,000,000 km of boundary.
    internal const int MaxGeodesicSteps = 500_000;

    // Every ring after the first is compared with each vertex of the first ring.
    internal const int MaxRingVertexChecks = 100_000_000;

    private static readonly string TooManyStepsMessage = FormattableString.Invariant(
        $"The polygon boundary is too long: a geodesic area is measured in at most {MaxGeodesicSteps} steps of up to 10 km. Send fewer vertices or a shorter boundary.");

    private static readonly string TooManyRingsMessage = FormattableString.Invariant(
        $"The polygon has too many rings for its first ring: rings times vertices of the first ring may be at most {MaxRingVertexChecks}. Send fewer rings or a simpler first ring.");

    private long _remainingSteps = geodesicSteps;
    private long _remainingRingChecks = MaxRingVertexChecks;

    public void CheckCancellation()
        => cancellationToken.ThrowIfCancellationRequested();

    public void TakeGeodesicSteps(long steps)
    {
        _remainingSteps -= steps;
        ContinueWith(_remainingSteps, TooManyStepsMessage);
    }

    public void TakeRingVertexChecks(long checks)
    {
        _remainingRingChecks -= checks;
        ContinueWith(_remainingRingChecks, TooManyRingsMessage);
    }

    private void ContinueWith(long remaining, string refusal)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (remaining < 0)
        {
            throw new MensurationLimitException(refusal);
        }
    }
}

internal sealed class MensurationLimitException(string message) : InvalidOperationException(message);
