// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.AuditLog.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Honua.Server.Features.Infrastructure.AuditLog;

// A broken chain pages and does not remove the node from service, and the check reads the cached snapshot.
internal sealed class AuditChainIntegrityHealthCheck : IHealthCheck
{
    private readonly IAuditChainIntegritySignal _signal;
    private readonly AuditChainHeadPublication _publication;

    public AuditChainIntegrityHealthCheck(IAuditChainIntegritySignal signal, AuditChainHeadPublication publication)
    {
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _publication = publication ?? throw new ArgumentNullException(nameof(publication));
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!_signal.HasVerified)
        {
            return Task.FromResult(Describe("Audit hash-chain has not yet been verified this run."));
        }

        var data = new Dictionary<string, object>(StringComparer.Ordinal);
        if (_signal.LastVerifiedAt is { } verifiedAt)
        {
            data["last_verified_at"] = verifiedAt.ToString("o", CultureInfo.InvariantCulture);
        }

        var report = _signal.LastReport;
        if (report is not null)
        {
            data["rows_checked"] = report.RowsChecked;
            data["unhashed_rows"] = report.UnhashedRows;
            data["anchor_status"] = report.AnchorStatus.ToString();
        }

        if (_signal.IsChainBroken)
        {
            if (report?.FirstBrokenAuditId is { } brokenId)
            {
                data["first_broken_audit_id"] = brokenId;
            }

            return Task.FromResult(HealthCheckResult.Unhealthy(
                report?.FailureReason is { Length: > 0 } reason
                    ? $"Audit hash-chain integrity failed: {reason}. The append-only audit trail may have been tampered with."
                    : "Audit hash-chain integrity failed; the append-only audit trail may have been tampered with.",
                data: data));
        }

        return Task.FromResult(Describe(DescribeVerified(report), data));
    }

    private HealthCheckResult Describe(string verification, IReadOnlyDictionary<string, object>? data = null)
    {
        if (_publication.DescribeProblem() is { } problem)
        {
            return HealthCheckResult.Degraded(
                $"{verification} {problem} Check that the server can read and write the audit chain folder in its file storage; see the server log.",
                data: data);
        }

        if (DescribeVerificationStaleness(data) is { } degraded)
        {
            return degraded;
        }

        return HealthCheckResult.Healthy(verification, data);
    }

    private HealthCheckResult? DescribeVerificationStaleness(IReadOnlyDictionary<string, object>? data)
    {
        if (_signal is not AuditChainVerificationBackgroundService service)
        {
            return null;
        }

        var failures = service.ConsecutiveFailures;
        if (failures > 0)
        {
            var enriched = CopyData(data);
            enriched["consecutive_failures"] = failures;
            return HealthCheckResult.Degraded(
                $"Scheduled audit hash-chain verification has failed {failures} consecutive time(s); retaining the previous result.",
                data: enriched);
        }

        if (service.LastVerifiedAt is { } lastVerified
            && service.VerificationInterval > TimeSpan.Zero
            && service.Clock.GetUtcNow() - lastVerified > service.VerificationInterval * 2)
        {
            return HealthCheckResult.Degraded(
                "Scheduled audit hash-chain verification is stale.",
                data: data);
        }

        return null;
    }

    private static Dictionary<string, object> CopyData(IReadOnlyDictionary<string, object>? data)
        => data is null
            ? new Dictionary<string, object>(StringComparer.Ordinal)
            : new Dictionary<string, object>(data, StringComparer.Ordinal);

    private static string DescribeVerified(AuditIntegrityReport? report) => report?.AnchorStatus switch
    {
        AuditChainAnchorStatus.Checked => "Audit hash-chain verified intact against the published head.",
        AuditChainAnchorStatus.NotPublished => "Audit hash-chain verified intact; no head was published before this pass.",
        AuditChainAnchorStatus.Unavailable => "Audit hash-chain verified intact in the database; the published head could not be read.",
        _ => "Audit hash-chain verified intact in the database; no external anchor is configured.",
    };
}
