// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Routing.Features.Routing.Providers;

internal static partial class PgRoutingProviderLog
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Routing stop {StopIndex} is unlocated: no routing vertex lies within the snap tolerance.")]
    public static partial void StopNotSnapped(this ILogger logger, int stopIndex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "No route found between vertices {Source} and {Target}.")]
    public static partial void NoRouteBetweenVertices(this ILogger logger, long source, long target);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Service-area facility {FacilityIndex} is unlocated: no routing vertex lies within the snap tolerance.")]
    public static partial void FacilityNotSnapped(this ILogger logger, int facilityIndex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "The routing network of dataset {DatasetId} is not solvable; travel-time areas are reported unavailable.")]
    public static partial void NetworkProbeFailed(this ILogger logger, string datasetId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The routing network of dataset {DatasetId} cannot be read at the moment; the request is answered as retryable.")]
    public static partial void NetworkReadFailed(this ILogger logger, string datasetId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "No geography index on table {NetworkTable} of network dataset {DatasetId}; nearest-vertex and nearest-edge searches scan the whole table.")]
    public static partial void NetworkGeographyIndexNotCreated(this ILogger logger, string networkTable, string datasetId, Exception exception);
}
