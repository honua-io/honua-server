// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Capabilities;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Classic;

internal readonly record struct CapabilitiesLayerOmissionContext
{
    public required string PublicationId { get; init; }
    public required string ResourceId { get; init; }
    public required string Protocol { get; init; }
    public required string Scope { get; init; }
    public required ILogger Logger { get; init; }
    public ICapabilitiesOmissionStore? Store { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

internal readonly record struct CapabilitiesOmissionRecorder(
    ICapabilitiesOmissionStore? Store,
    TimeProvider? TimeProvider = null);

internal readonly record struct CapabilitiesLayerBuildTarget(string PublicationId, ILogger Logger);

internal static class CapabilitiesLayerBuilder
{
    private static readonly Counter<long> OmittedLayers =
        HonuaTelemetry.Meter.CreateCounter<long>("honua.ogc.capabilities.omitted_layers");

    internal static Task<T?> TryBuildAsync<T>(Func<Task<T>> build, string publicationId, ILogger logger)
        where T : class
        => TryBuildAsync(build, new CapabilitiesLayerBuildTarget(publicationId, logger), omission: null);

    internal static Task<T?> TryBuildAsync<T>(Func<Task<T>> build, CapabilitiesLayerOmissionContext context)
        where T : class
        => TryBuildAsync(build, new CapabilitiesLayerBuildTarget(context.PublicationId, context.Logger), omission: context);

    private static async Task<T?> TryBuildAsync<T>(
        Func<Task<T>> build,
        CapabilitiesLayerBuildTarget target,
        CapabilitiesLayerOmissionContext? omission)
        where T : class
    {
        try
        {
            return await build().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            var errorClass = CapabilitiesOmissionSanitizer.SanitizeErrorClass(exception);
            OmittedLayers.Add(1, new(HonuaTelemetry.Tags.LayerId, target.PublicationId), new("error.type", errorClass));
            OgcClassicLog.LayerOmitted(target.Logger, target.PublicationId, errorClass);
            CapabilitiesBuildDegradation.Mark();
            await RecordOmissionBestEffortAsync(omission, errorClass, target.Logger).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task RecordOmissionBestEffortAsync(
        CapabilitiesLayerOmissionContext? omission,
        string errorClass,
        ILogger logger)
    {
        if (omission is not { Store: { } store } context)
        {
            return;
        }

        try
        {
            var observedAt = (context.TimeProvider ?? TimeProvider.System).GetUtcNow();
            var record = new CapabilitiesOmissionRecord
            {
                ResourceId = context.ResourceId,
                Protocol = context.Protocol,
                Scope = context.Scope,
                ErrorClass = errorClass,
                ObservedAt = observedAt,
            };
            await store.RecordAsync(record, context.CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception recordException) when (recordException is not OutOfMemoryException)
        {
            OgcClassicLog.LayerOmissionRecordFailed(
                logger,
                context.Protocol,
                CapabilitiesOmissionSanitizer.SanitizeErrorClass(recordException));
        }
    }
}

// A capabilities document that dropped a layer, TIME dimension or legend after a transient error is
// served to its own request but must not be cached for every other caller.
internal static class CapabilitiesBuildDegradation
{
    private static readonly AsyncLocal<StrongBox<bool>?> Current = new();

    internal static Scope Begin()
    {
        var previous = Current.Value;
        var degraded = new StrongBox<bool>();
        Current.Value = degraded;
        return new Scope(previous, degraded);
    }

    internal static void Mark()
    {
        if (Current.Value is { } degraded)
        {
            degraded.Value = true;
        }
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly StrongBox<bool>? _previous;
        private readonly StrongBox<bool> _degraded;

        internal Scope(StrongBox<bool>? previous, StrongBox<bool> degraded)
        {
            _previous = previous;
            _degraded = degraded;
        }

        internal bool IsDegraded => _degraded.Value;

        public void Dispose() => Current.Value = _previous;
    }
}
