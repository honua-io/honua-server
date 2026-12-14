// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

// Mirrors the shared Postgres row for unit tests that do not need a database.
internal sealed class InMemoryAlertChannelDeliveryStateStore : IAlertChannelDeliveryStateStore
{
    private static readonly TimeSpan SendWindowLength = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<AlertChannelType, ChannelRow> _rows = new();

    public Task<bool> TryCountSendAsync(AlertChannelSendWindow window, CancellationToken cancellationToken = default)
    {
        var row = Row(window.Channel);
        lock (row)
        {
            var current = row.WindowStartedAt is { } started
                && started > window.Now - SendWindowLength
                && started <= window.Now + SendWindowLength;
            if (!current)
            {
                row.WindowStartedAt = window.Now;
                row.WindowCount = 1;
                return Task.FromResult(true);
            }

            if (row.WindowCount >= window.MaxSends)
            {
                return Task.FromResult(false);
            }

            row.WindowCount++;
            return Task.FromResult(true);
        }
    }

    public Task<DateTimeOffset?> GetCircuitOpenUntilAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        var row = Row(channel);
        lock (row)
        {
            return Task.FromResult(row.OpenUntil);
        }
    }

    public Task<AlertCircuitAdmission> TryAdmitDeliveryAsync(AlertCircuitProbe probe, CancellationToken cancellationToken = default)
    {
        var row = Row(probe.Channel);
        lock (row)
        {
            if (row.OpenUntil is not { } openUntil)
            {
                return Task.FromResult(AlertCircuitAdmission.Closed);
            }

            if (probe.Now < openUntil)
            {
                return Task.FromResult(AlertCircuitAdmission.Denied);
            }

            row.OpenUntil = probe.ProbeUntil;
            return Task.FromResult(AlertCircuitAdmission.Probe);
        }
    }

    public Task CloseCircuitAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        var row = Row(channel);
        lock (row)
        {
            row.ConsecutiveDeadLetters = 0;
            row.OpenUntil = null;
        }

        return Task.CompletedTask;
    }

    public Task ResetDeadLetterStreakAsync(AlertChannelType channel, CancellationToken cancellationToken = default)
    {
        var row = Row(channel);
        lock (row)
        {
            if (row.OpenUntil is null)
            {
                row.ConsecutiveDeadLetters = 0;
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> RecordDeadLetterAsync(AlertCircuitTrip trip, CancellationToken cancellationToken = default)
    {
        var row = Row(trip.Channel);
        lock (row)
        {
            row.ConsecutiveDeadLetters++;
            if (row.ConsecutiveDeadLetters < trip.Threshold)
            {
                return Task.FromResult(false);
            }

            row.ConsecutiveDeadLetters = 0;
            row.OpenUntil = trip.OpenUntil;
            return Task.FromResult(true);
        }
    }

    private ChannelRow Row(AlertChannelType channel) => _rows.GetOrAdd(channel, static _ => new ChannelRow());

    private sealed class ChannelRow
    {
        public DateTimeOffset? WindowStartedAt { get; set; }

        public int WindowCount { get; set; }

        public int ConsecutiveDeadLetters { get; set; }

        public DateTimeOffset? OpenUntil { get; set; }
    }
}

internal static class AlertChannelGateTestServices
{
    public static IServiceCollection AddAlertChannelGate(
        this IServiceCollection services,
        IOptions<AlertOptions> options,
        IAlertChannelDeliveryStateStore? store = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);
        services.AddSingleton(store ?? new InMemoryAlertChannelDeliveryStateStore());
        services.AddScoped<AlertNotificationRateLimiter>();
        services.AddScoped<AlertChannelCircuitBreaker>();
        return services;
    }

    public static AlertChannelCircuitBreaker CreateBreaker(
        IOptions<AlertOptions> options,
        IAlertChannelDeliveryStateStore? store = null)
        => new(store ?? new InMemoryAlertChannelDeliveryStateStore(), options, TimeProvider.System);
}
