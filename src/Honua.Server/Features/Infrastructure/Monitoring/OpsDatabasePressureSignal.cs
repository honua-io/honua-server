// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Observability.Abstractions;

namespace Honua.Infrastructure.Monitoring;

internal interface IOpsDatabasePressureSignal
{
    DatabasePressureSnapshot GetSnapshot();
}

internal enum DatabasePressureBasis
{
    ConnectionPool,
    AdmissionLimit,
}

internal readonly record struct DatabasePressureSnapshot
{
    public bool HasConnectionPoolUtilization { get; init; }

    public double ConnectionPoolUtilization { get; init; }

    public long ConnectionAcquisitionTimeouts { get; init; }

    public long ConnectionAcquisitionFailures { get; init; }

    public int QueuedWaiters { get; init; }

    public DatabasePressureBasis Basis { get; init; }
}

internal sealed class ProductionMetricsDatabasePressureSignal(ProductionMetricsCollector metricsCollector)
    : IOpsDatabasePressureSignal
{
    public DatabasePressureSnapshot GetSnapshot()
    {
        var metrics = metricsCollector.GetHealthMetrics();
        return new DatabasePressureSnapshot
        {
            HasConnectionPoolUtilization = metrics.HasDatabaseConnectionPoolUtilization,
            ConnectionPoolUtilization = metrics.DatabaseConnectionPoolUtilization,
            ConnectionAcquisitionTimeouts = metrics.ConnectionAcquisitionTimeouts,
            ConnectionAcquisitionFailures = metrics.ConnectionAcquisitionFailures,
            Basis = DatabasePressureBasis.ConnectionPool,
        };
    }
}

// The pressure reading comes from the admission gate, which has the live in-flight count and the windowed timeout count.
internal sealed class AdmissionGateDatabasePressureSignal(IRuntimeTunableAdmissionGate admissionGate)
    : IOpsDatabasePressureSignal
{
    public DatabasePressureSnapshot GetSnapshot()
    {
        var pressure = admissionGate.GetPressure();
        return new DatabasePressureSnapshot
        {
            HasConnectionPoolUtilization = pressure.HasUtilization,
            ConnectionPoolUtilization = pressure.Utilization,
            ConnectionAcquisitionTimeouts = pressure.WindowedAcquisitionTimeouts,
            QueuedWaiters = pressure.QueuedWaiters,
            Basis = DatabasePressureBasis.AdmissionLimit,
        };
    }
}

internal sealed class OpsFindingsExtendedSignals
{
    public OpsSelfChecks? SelfChecks { get; init; }

    public IManagedComposeObserver? ManagedComposeObserver { get; init; }

    public ICdnPurgeBudget? CdnPurgeBudget { get; init; }

    public IOpsCacheObservabilitySignal? CacheObservability { get; init; }

    public IOpsDatabasePressureSignal? DatabasePressureSignal { get; init; }

    public IRuntimeTunableAdmissionGate? AdmissionGate { get; init; }

    public Honua.Core.Features.Metadata.Abstractions.ICatalogActivationWatchStore? CatalogActivationWatches { get; init; }

    public IOpsHealthRollupStore? RollupStore { get; init; }

    public IOpsExternalEventStore? ExternalEventStore { get; init; }

    public ILayerSourceDriftProbe? LayerSourceDriftProbe { get; init; }

    public IUniversalProgressStore? JobProgress { get; init; }

    public OpsFindingsCollectionLedger? CollectionLedger { get; init; }

    public ServingResourceErrorTracker? ResourceErrors { get; init; }

    public OpsNotificationCheckHealth? NotificationCheckHealth { get; init; }

    public TimeProvider? TimeProvider { get; init; }
}
