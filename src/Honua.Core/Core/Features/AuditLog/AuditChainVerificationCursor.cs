// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog;

internal readonly struct AuditChainLink
{
    public AuditChainLink()
    {
    }

    public long AuditId { get; init; }

    public DateTimeOffset Timestamp { get; init; }

    public AuditEventType EventType { get; init; }

    public string Actor { get; init; } = string.Empty;

    public AuditActorType ActorType { get; init; }

    // Agent identity is independent of the credential type stored in ActorType.
    public string? ActorAgent { get; init; }

    public string ResourceType { get; init; } = string.Empty;

    public string? ResourceId { get; init; }

    public string Action { get; init; } = string.Empty;

    public AuditOutcome Outcome { get; init; }

    public string CorrelationId { get; init; } = string.Empty;

    public string? RemoteIp { get; init; }

    public string? UserAgent { get; init; }

    public string Details { get; init; } = string.Empty;

    public string? PreviousHash { get; init; }

    public string? EntryHash { get; init; }
}

internal sealed class AuditChainVerificationCursor
{
    private readonly IReadOnlyList<AuditChainGapAttestation> _attestations;
    private readonly HashSet<long> _attestationsToConfirm = [];
    private bool _chainStarted;
    private bool _seenKeyed;
    private string? _expectedPreviousHash;
    private long _lastHashedAuditId;
    private long _rowsChecked;
    private long _unhashedRows;
    private long? _firstUnhashedAuditId;
    private long _attestedGapRows;
    private AuditChainGapAttestation? _openGap;
    private long _openGapRows;

    public AuditChainVerificationCursor()
        : this([])
    {
    }

    // An unhashed gap is accepted only when a declaration names the exact anchor, count, and resume row, and that declaration verifies as a keyed MAC.
    public AuditChainVerificationCursor(IReadOnlyList<AuditChainGapAttestation> attestations)
    {
        _attestations = attestations ?? [];
    }

    public AuditIntegrityReport? Observe(in AuditChainLink link, ReadOnlyMemory<byte> chainKey)
    {
        var key = chainKey.Span;
        _rowsChecked++;

        var entryHash = NormalizeHash(link.EntryHash);
        var previousHash = NormalizeHash(link.PreviousHash);

        if (entryHash is null)
        {
            if (_chainStarted)
            {
                return ObserveGapRow(link.AuditId);
            }

            _firstUnhashedAuditId ??= link.AuditId;
            _unhashedRows++;
            return null;
        }

        if (_openGap is { } gap)
        {
            var resumeFailure = CloseGap(gap, link.AuditId, previousHash);
            if (resumeFailure is not null)
            {
                return resumeFailure;
            }
        }
        else if (_chainStarted)
        {
            if (!string.Equals(previousHash, _expectedPreviousHash, StringComparison.Ordinal))
            {
                return Failed(
                    link.AuditId,
                    $"prev_hash mismatch at audit_id {link.AuditId}: chain link broken (row deleted or reordered).");
            }
        }
        else if (_unhashedRows > 0 && previousHash is not null)
        {
            return Failed(
                link.AuditId,
                $"prev_hash mismatch at audit_id {link.AuditId}: first hashed row references an unverified predecessor after leading unhashed rows (leading chain prefix stripped).");
        }

        _chainStarted = true;

        var keyConfigured = key.Length >= AuditChainKeyMaterial.MinimumLength;
        var matchedKeyed = keyConfigured && HashesMatch(Mac(key, previousHash, link), entryHash);
        if (_attestationsToConfirm.Contains(link.AuditId) && !matchedKeyed)
        {
            return Failed(
                link.AuditId,
                $"gap attestation at audit_id {link.AuditId} is not a keyed row: only the chain key holder can attest a gap.");
        }

        if (matchedKeyed)
        {
            _seenKeyed = true;
            _attestationsToConfirm.Remove(link.AuditId);
        }
        else if (!keyConfigured)
        {
            if (!HashesMatch(Legacy(previousHash, link), entryHash))
            {
                return HashMismatch(link.AuditId);
            }
        }
        else if (_seenKeyed || !HashesMatch(Legacy(previousHash, link), entryHash))
        {
            return HashMismatch(link.AuditId);
        }

        _expectedPreviousHash = entryHash;
        _lastHashedAuditId = link.AuditId;
        return null;
    }

    public AuditIntegrityReport Complete(ReadOnlyMemory<byte> chainKey)
    {
        if (_openGap is { } openGap)
        {
            return Failed(
                openGap.GapFirstAuditId,
                $"entry_hash is missing at audit_id {openGap.GapFirstAuditId}: the attested gap never resumes.");
        }

        if (_attestationsToConfirm.Count > 0)
        {
            var missing = _attestationsToConfirm.Min();
            return Failed(missing, $"gap attestation at audit_id {missing} was not found in the chain.");
        }

        if (_chainStarted && chainKey.Length < AuditChainKeyMaterial.MinimumLength)
        {
            return new AuditIntegrityReport
            {
                Verified = false,
                RowsChecked = _rowsChecked,
                UnhashedRows = _unhashedRows,
                AttestedGapRows = _attestedGapRows,
                FailureReason = "audit chain key is not configured.",
            };
        }

        if (_chainStarted && !_seenKeyed)
        {
            return new AuditIntegrityReport
            {
                Verified = false,
                RowsChecked = _rowsChecked,
                UnhashedRows = _unhashedRows,
                AttestedGapRows = _attestedGapRows,
                FailureReason = "audit chain has no keyed row.",
            };
        }

        if (_rowsChecked > 0 && !_chainStarted && chainKey.Length >= AuditChainKeyMaterial.MinimumLength)
        {
            return new AuditIntegrityReport
            {
                Verified = false,
                RowsChecked = _rowsChecked,
                UnhashedRows = _unhashedRows,
                AttestedGapRows = _attestedGapRows,
                FirstBrokenAuditId = _firstUnhashedAuditId,
                FailureReason = "audit log has no hashed rows while an audit chain key is configured.",
            };
        }

        return new AuditIntegrityReport
        {
            Verified = true,
            RowsChecked = _rowsChecked,
            UnhashedRows = _unhashedRows,
            AttestedGapRows = _attestedGapRows,
        };
    }

    private AuditIntegrityReport? ObserveGapRow(long auditId)
    {
        if (_openGap is { } gap && auditId <= gap.GapLastAuditId)
        {
            _openGapRows++;
            return null;
        }

        if (_openGap is null)
        {
            foreach (var candidate in _attestations)
            {
                if (candidate.GapFirstAuditId == auditId
                    && candidate.AnchorAuditId == _lastHashedAuditId
                    && string.Equals(candidate.AnchorEntryHash, _expectedPreviousHash, StringComparison.Ordinal))
                {
                    _openGap = candidate;
                    _openGapRows = 1;
                    return null;
                }
            }
        }

        return Failed(
            auditId,
            $"entry_hash is missing at audit_id {auditId}: an unhashed row follows a hashed row.");
    }

    private AuditIntegrityReport? CloseGap(AuditChainGapAttestation gap, long auditId, string? previousHash)
    {
        if (auditId <= gap.GapLastAuditId)
        {
            return Failed(
                auditId,
                $"hashed row at audit_id {auditId} lies inside the gap attested at audit_id {gap.AttestationAuditId}.");
        }

        if (auditId != gap.ResumeAuditId
            || _openGapRows != gap.GapRowCount
            || !string.Equals(previousHash, gap.ResumePreviousHash, StringComparison.Ordinal))
        {
            return Failed(
                auditId,
                $"audit_id {auditId} does not resume the chain as attested at audit_id {gap.AttestationAuditId}.");
        }

        _attestedGapRows += _openGapRows;
        _attestationsToConfirm.Add(gap.AttestationAuditId);
        _openGap = null;
        _openGapRows = 0;
        return null;
    }

    private AuditIntegrityReport HashMismatch(long auditId)
        => Failed(auditId, $"entry_hash mismatch at audit_id {auditId}: row contents were altered after write.");

    private AuditIntegrityReport Failed(long auditId, string reason)
        => new()
        {
            Verified = false,
            RowsChecked = _rowsChecked,
            UnhashedRows = _unhashedRows,
            AttestedGapRows = _attestedGapRows,
            FirstBrokenAuditId = auditId,
            FailureReason = reason,
        };

    private static string Mac(ReadOnlySpan<byte> chainKey, string? previousHash, in AuditChainLink link)
        => AuditEntryHasher.ComputeEntryMac(
            chainKey,
            new AuditEntryHashInput
            {
                PreviousHash = previousHash,
                Timestamp = link.Timestamp,
                EventType = link.EventType,
                Actor = link.Actor,
                ActorType = link.ActorType,
                ResourceType = link.ResourceType,
                ResourceId = link.ResourceId,
                Action = link.Action,
                Outcome = link.Outcome,
                CorrelationId = link.CorrelationId,
                RemoteIp = link.RemoteIp,
                UserAgent = link.UserAgent,
                Details = link.Details,
                ActorAgent = link.ActorAgent,
            });

    private static string Legacy(string? previousHash, in AuditChainLink link)
        => AuditEntryHasher.ComputeEntryHash(
            new AuditEntryHashInput
            {
                PreviousHash = previousHash,
                Timestamp = link.Timestamp,
                EventType = link.EventType,
                Actor = link.Actor,
                ActorType = link.ActorType,
                ResourceType = link.ResourceType,
                ResourceId = link.ResourceId,
                Action = link.Action,
                Outcome = link.Outcome,
                CorrelationId = link.CorrelationId,
                RemoteIp = link.RemoteIp,
                UserAgent = link.UserAgent,
                Details = link.Details,
                ActorAgent = link.ActorAgent,
            });

    private static bool HashesMatch(string computed, string stored)
        => string.Equals(computed, stored, StringComparison.Ordinal);

    private static string? NormalizeHash(string? hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return null;
        }

        var trimmed = hash.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
