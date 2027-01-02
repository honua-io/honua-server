// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Honua.Server.Features.HealthCheck;

// Says which published layers users cannot use, so that a healthy server never hides a layer that answers nobody.
// The health service reports a failure inside a check, but a check that cannot be built fails the whole answer, so the signals are resolved inside.
internal sealed class PublishedLayersHealthCheck(IServiceProvider services) : IHealthCheck
{
    internal const string CheckName = "published-layers";
    private const int NamedLayers = 10;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (services.GetRequiredService<OpsFindingsExtendedSignals>().LayerSourceDriftProbe is not { } probe)
        {
            return HealthCheckResult.Healthy("Published layers are not checked on this server.");
        }

        var scan = await probe.ReadRecentAsync(cancellationToken).ConfigureAwait(false);
        var notChecked = scan.UncheckedLayerIds.Count == 0 ? "" : $" {scan.UncheckedLayerIds.Count} layers were not checked.";
        if (scan.DriftedLayers.Count > 0)
        {
            return HealthCheckResult.Degraded($"{string.Join("; ", scan.DriftedLayers.Take(NamedLayers).Select(Describe))}.{notChecked}");
        }

        return scan.FailedLayerChecks > scan.UnsupportedLayers
            ? HealthCheckResult.Degraded(notChecked.TrimStart())
            : HealthCheckResult.Healthy($"No problem found in the published layers.{notChecked}");
    }

    private static string Describe(LayerSourceDriftEntry layer)
    {
        var problem = layer switch
        {
            { SourceMissing: true } => "its table is missing",
            { ReadFailure: { } failure } => failure,
            { LostItsFeatures: true } => "it had features and now has none",
            _ => $"columns changed in its table: {string.Join(", ", layer.ChangedColumns)}",
        };
        return $"Layer '{layer.LayerName}': {problem}";
    }
}
