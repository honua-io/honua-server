// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.ControlPlane.Remediation;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.ControlPlane;

internal static class AutoRemediationTestSupport
{
    public static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);

    public static (AutoRemediationCandidateOptions Options, OpsAutonomyOptions Autonomy) BuildSwitchConfig(
        AutoRemediationCandidateOptions options,
        string mode,
        Action<AutoRemediationCandidateOptions> disableCandidate)
    {
        var autonomy = new OpsAutonomyOptions();
        if (mode == "global-off")
        {
            options.Enabled = false;
        }
        else if (mode == "candidate-off")
        {
            disableCandidate(options);
        }
        else if (mode == "kill-switch")
        {
            autonomy.KillSwitchEnabled = true;
        }

        return (options, autonomy);
    }

    internal sealed record GuardConfig
    {
        public IAuditLog? AuditLog { get; init; }
        public OpsAutonomyOptions? AutonomyOptions { get; init; }
        public TimeProvider? Clock { get; init; }
    }

    public static AutoRemediationGuard CreateGuard(
        AutoRemediationCandidateOptions options,
        GuardConfig? config = null)
        => new(
            new StaticOptionsMonitor<AutoRemediationCandidateOptions>(options),
            new StaticOptionsMonitor<OpsAutonomyOptions>(config?.AutonomyOptions ?? new OpsAutonomyOptions()),
            config?.Clock ?? new MutableTimeProvider(BaseTime))
        {
            AuditLog = config?.AuditLog,
        };

    public sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
