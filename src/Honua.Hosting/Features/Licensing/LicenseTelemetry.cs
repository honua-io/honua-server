// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Honua.Core.Features.Licensing.Domain;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Licensing;

internal static class LicenseTelemetry
{
    internal static class Metrics
    {
        public const string ExpiryWarnings = "honua.license.expiry_warnings_total";
        public const string GraceEntries = "honua.license.grace_entries_total";
        public const string GraceExpirations = "honua.license.grace_expirations_total";
        public const string GraceRecoveries = "honua.license.grace_recoveries_total";
        public const string GraceRequestsAdmitted = "honua.license.grace_requests_admitted_total";
        public const string RequestsDenied = "honua.license.requests_denied_total";
        public const string HotReloads = "honua.license.hot_reloads_total";
    }

    internal static class Tags
    {
        public const string Edition = "honua.license.edition";
        public const string Reason = "honua.license.reason";
        public const string ThresholdHours = "honua.license.threshold_hours";
        public const string Protocol = "honua.license.protocol";
        public const string Source = "honua.license.source";
        public const string Outcome = "honua.license.outcome";
    }

    private static readonly Counter<long> ExpiryWarningsCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.ExpiryWarnings,
        unit: null,
        "Proactive license expiration warnings emitted when crossing configured lead-time thresholds.");

    private static readonly Counter<long> GraceEntriesCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.GraceEntries,
        unit: null,
        "Transitions into bounded fail-soft license grace mode on transient validation faults or minor clock skew.");

    private static readonly Counter<long> GraceExpirationsCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.GraceExpirations,
        unit: null,
        "Fail-soft license grace periods that expired without recovery.");

    private static readonly Counter<long> GraceRecoveriesCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.GraceRecoveries,
        unit: null,
        "Successful recoveries from fail-soft license grace mode after re-verification.");

    private static readonly Counter<long> GraceRequestsAdmittedCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.GraceRequestsAdmitted,
        unit: null,
        "Requests admitted while operating under a bounded fail-soft license grace window.");

    private static readonly Counter<long> RequestsDeniedCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.RequestsDenied,
        unit: null,
        "Requests denied due to an expired, invalid, revoked, or grace-exhausted paid license.");

    private static readonly Counter<long> HotReloadsCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        Metrics.HotReloads,
        unit: null,
        "License hot-reload executions triggered by file watcher or configuration changes.");

    public static void RecordExpiryWarning(HonuaEdition edition, int thresholdHours)
        => ExpiryWarningsCounter.Add(1, new TagList
        {
            { Tags.Edition, edition.ToString() },
            { Tags.ThresholdHours, thresholdHours },
        });

    public static void RecordGraceEntered(HonuaEdition edition, string reason)
        => GraceEntriesCounter.Add(1, new TagList
        {
            { Tags.Edition, edition.ToString() },
            { Tags.Reason, reason },
        });

    public static void RecordGraceExpired(HonuaEdition edition)
        => GraceExpirationsCounter.Add(1, new TagList
        {
            { Tags.Edition, edition.ToString() },
        });

    public static void RecordGraceRecovered(HonuaEdition edition)
        => GraceRecoveriesCounter.Add(1, new TagList
        {
            { Tags.Edition, edition.ToString() },
        });

    public static void RecordGraceRequestAdmitted(string protocol)
        => GraceRequestsAdmittedCounter.Add(1, new TagList
        {
            { Tags.Protocol, protocol },
        });

    public static void RecordRequestDenied(string protocol)
        => RequestsDeniedCounter.Add(1, new TagList
        {
            { Tags.Protocol, protocol },
        });

    public static void RecordHotReload(string source, string outcome)
        => HotReloadsCounter.Add(1, new TagList
        {
            { Tags.Source, source },
            { Tags.Outcome, outcome },
        });
}
