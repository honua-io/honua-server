// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

// After consecutive dead-letters the channel is skipped and claimed rows are rescheduled instead of
// dead-lettered again. The streak and the open period are shared by every dispatcher task.
internal sealed class AlertChannelCircuitBreaker
{
    private readonly IAlertChannelDeliveryStateStore _store;
    private readonly AlertDispatchOptions _dispatch;
    private readonly TimeProvider _time;

    public AlertChannelCircuitBreaker(
        IAlertChannelDeliveryStateStore store,
        IOptions<AlertOptions> options,
        TimeProvider time)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatch = options?.Value.Dispatch ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    private bool IsDisabled => _dispatch.CircuitBreakerThreshold <= 0;

    // After the open period one probe is admitted fleet-wide by pushing the next probe window out.
    public Task<AlertCircuitAdmission> AdmitDeliveryAsync(AlertChannelType channel, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return Task.FromResult(AlertCircuitAdmission.Closed);
        }

        var now = _time.GetUtcNow();
        var probe = new AlertCircuitProbe(channel, now, now + _dispatch.CircuitBreakerCooldown);
        return _store.TryAdmitDeliveryAsync(probe, cancellationToken);
    }

    public async Task<bool> IsOpenAsync(AlertChannelType channel, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return false;
        }

        var openUntil = await _store.GetCircuitOpenUntilAsync(channel, cancellationToken).ConfigureAwait(false);
        return openUntil > _time.GetUtcNow();
    }

    public async Task<DateTimeOffset> NextProbeAtAsync(AlertChannelType channel, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var openUntil = await _store.GetCircuitOpenUntilAsync(channel, cancellationToken).ConfigureAwait(false);
        return openUntil > now ? openUntil.Value : now + _dispatch.CircuitBreakerCooldown;
    }

    public Task RecordSuccessAsync(AlertChannelType channel, AlertCircuitAdmission admission, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return Task.CompletedTask;
        }

        return admission == AlertCircuitAdmission.Probe
            ? _store.CloseCircuitAsync(channel, cancellationToken)
            : _store.ResetDeadLetterStreakAsync(channel, cancellationToken);
    }

    // The streak restarts when the circuit opens, so a failed probe needs a fresh run of failures to re-trip.
    public Task<bool> RecordDeadLetterAsync(AlertChannelType channel, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return Task.FromResult(false);
        }

        var openUntil = _time.GetUtcNow() + _dispatch.CircuitBreakerCooldown;
        var trip = new AlertCircuitTrip(channel, _dispatch.CircuitBreakerThreshold, openUntil);
        return _store.RecordDeadLetterAsync(trip, cancellationToken);
    }
}
