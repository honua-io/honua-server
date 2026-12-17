// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Infrastructure.Monitoring;

// Share the canonical "Honua" meter name with HonuaTelemetry and HonuaCacheMetrics so one
// OpenTelemetry exporter selector collects the omitted-geometry counter without depending on
// Honua.ServiceDefaults. Omitting the OTel unit keeps the Prometheus series name stable.
public static partial class FeatureGeometryOmissionMetrics
{
    public const string MeterName = "Honua";

    public const string OmittedCounterName = "honua.features.geometry_omitted";

    public const string LayerIdTag = "honua.layer.id";

    private const string UnknownLayerId = "unknown";

    private static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> Omitted = Meter.CreateCounter<long>(
        OmittedCounterName,
        unit: null,
        "Total features served without geometry because stored ordinates were non-finite or could not be projected.");

    public static void RecordOmitted(ILogger logger, string? layerId, long omittedCount, int outputSrid)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (omittedCount <= 0)
        {
            return;
        }

        var normalizedLayerId = NormalizeLayerId(layerId);
        Omitted.Add(omittedCount, new KeyValuePair<string, object?>(LayerIdTag, normalizedLayerId));
        LogGeometriesOmitted(logger, omittedCount, normalizedLayerId, outputSrid);
    }

    private static string NormalizeLayerId(string? layerId)
        => string.IsNullOrWhiteSpace(layerId) ? UnknownLayerId : layerId.Trim();

    [LoggerMessage(
        EventId = 7146,
        Level = LogLevel.Warning,
        Message = "Served {OmittedGeometryCount} feature(s) without geometry for layer '{LayerId}' (output SRID {OutputSrid}) because stored geometry had non-finite ordinates or could not be projected.")]
    private static partial void LogGeometriesOmitted(
        ILogger logger,
        long omittedGeometryCount,
        string layerId,
        int outputSrid);
}
