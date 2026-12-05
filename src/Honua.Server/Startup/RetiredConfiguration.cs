// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Configuration;

namespace Honua.Server.Startup;

internal static class RetiredConfiguration
{
    private static readonly (string Retired, string Current)[] RenamedSections = [("ArcGisRest", "GeoServicesRest")];

    private static readonly (string Key, string Guidance)[] RemovedSettings =
    [
        ("HONUA_OBSERVABILITY",
            "Metrics are always collected and served at Observability:Prometheus:Path (Observability__Prometheus__Path) to administrators."),
        ("HONUA_OPENTELEMETRY", "Use Tracing:Enabled (Tracing__Enabled) to turn distributed tracing on or off."),
        ("Limits:Imports:BatchSize", "Use Import:Limits:BatchSize (Import__Limits__BatchSize)."),
        ("Limits:Imports:MaxPreviewFeatures", "Use Import:Limits:MaxPreviewFeatures (Import__Limits__MaxPreviewFeatures)."),
        ("Limits:Imports:MaxPreviewCountScan", "Use Import:Limits:MaxPreviewCountScan (Import__Limits__MaxPreviewCountScan)."),
        ("Limits:Imports:MaxPreviewSize", "Use Import:Limits:MaxPreviewSizeBytes (Import__Limits__MaxPreviewSizeBytes)."),
    ];

    public static void ThrowIfRetiredSettingPresent(IConfiguration configuration)
    {
        foreach (var (retired, current) in RenamedSections)
        {
            if (configuration.GetSection(retired).Exists())
            {
                throw new InvalidOperationException(
                    $"The '{retired}' configuration section was renamed to '{current}'. Rename every '{retired}:*' "
                    + $"setting (environment variables '{retired}__*') to '{current}' and restart.");
            }
        }

        foreach (var (key, guidance) in RemovedSettings)
        {
            if (configuration[key] is not null)
            {
                throw new InvalidOperationException(
                    $"The '{key}' setting was removed and has no effect. {guidance} Remove '{key}' and restart.");
            }
        }
    }
}
