// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog;

internal sealed class AuditChainVerificationCursor
{
    private readonly IReadOnlyList<AuditChainGapAttestation> _attestations;
    private readonly AuditChainHeadTracker _head;
    private readonly AuditChainKeyRotation _keyRotation = new();
    private readonly int _anchorKeyAge;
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
        : this(new AuditChainVerificationContext())
    {
    }

    // An unhashed or unkeyed gap is accepted only when a declaration names the exact anchor, count, and resume row, and that declaration verifies as a keyed MAC.
    public AuditChainVerificationCursor(IReadOnlyList<AuditChainGapAttestation> attestations)
        : this(new AuditChainVerificationContext { Attestations = attestations ?? [] })
    {
    }

    public AuditChainVerificationCursor(AuditChainVerificationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _attestations = context.Attestations;
        _head = new AuditChainHeadTracker(context);
        _anchorKeyAge = context.AnchorKeyAge;
    }

    public AuditIntegrityReport? Observe(in AuditChainLink link, ReadOnlyMemory<byte> chainKey)
        => Observe(in link, new AuditChainKeySet(chainKey));

    public AuditIntegrityReport? Observe(in AuditChainLink link, AuditChainKeySet keys)
    {
        _rowsChecked++;
        var entryHash = NormalizeHash(link.EntryHash);
        var previousHash = NormalizeHash(link.PreviousHash);
        if (entryHash is null)
        {
            return ObserveNullEntryHash(link.AuditId);
        }

        if (_openGap is { GapLastEntryHash: not null } unkeyedGap && link.AuditId <= unkeyedGap.GapLastAuditId)
        {
            return ObserveOpenUnkeyedGapRow(in link, entryHash, previousHash);
        }

        var linkFailure = ValidateChainLink(link.AuditId, previousHash);
        if (linkFailure is not null)
        {
            return linkFailure;
        }

        _chainStarted = true;
        return VerifyHashedRow(in link, new HashedRowContext(entryHash, previousHash, keys));
    }

    public AuditIntegrityReport Complete(ReadOnlyMemory<byte> chainKey)
        => Complete(new AuditChainKeySet(chainKey));

    public AuditIntegrityReport Complete(AuditChainKeySet keys)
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

        if (_head.Complete() is { } headBreak)
        {
            return Incomplete(headBreak.Reason, headBreak.AuditId);
        }

        return CheckChainKeys(keys) ?? new AuditIntegrityReport
        {
            Verified = true,
            RowsChecked = _rowsChecked,
            UnhashedRows = _unhashedRows,
            AttestedGapRows = _attestedGapRows,
            Head = _head.Head,
        };
    }

    private AuditIntegrityReport? CheckChainKeys(AuditChainKeySet keys)
    {
        if (_chainStarted && !keys.HasCurrent)
        {
            return Incomplete("audit chain key is not configured.");
        }

        if (_chainStarted && !_seenKeyed)
        {
            return Incomplete("audit chain has no keyed row.");
        }

        return _rowsChecked > 0 && !_chainStarted && keys.HasCurrent
            ? Incomplete("audit log has no hashed rows while an audit chain key is configured.", _firstUnhashedAuditId)
            : null;
    }

    private AuditIntegrityReport? ObserveNullEntryHash(long auditId)
    {
        if (_chainStarted)
        {
            return ObserveUnhashedGapRow(auditId);
        }

        _firstUnhashedAuditId ??= auditId;
        _unhashedRows++;
        return null;
    }

    private AuditIntegrityReport? ValidateChainLink(long auditId, string? previousHash)
    {
        if (_openGap is { } gap)
        {
            return CloseGap(gap, auditId, previousHash);
        }

        if (_chainStarted)
        {
            if (string.Equals(previousHash, _expectedPreviousHash, StringComparison.Ordinal))
            {
                return null;
            }

            if (previousHash is null && FindUnkeyedGapCandidate(auditId) is not null)
            {
                return null;
            }

            return Failed(
                auditId,
                $"prev_hash mismatch at audit_id {auditId}: chain link broken (row deleted or reordered).");
        }

        if (_unhashedRows > 0 && previousHash is not null)
        {
            return Failed(
                auditId,
                $"prev_hash mismatch at audit_id {auditId}: first hashed row references an unverified predecessor after leading unhashed rows (leading chain prefix stripped).");
        }

        return null;
    }

    private AuditIntegrityReport? VerifyHashedRow(in AuditChainLink link, HashedRowContext context)
    {
        var signingKeyAge = FindSigningKeyAge(in link, context);
        if (signingKeyAge is { } keyAge && !_keyRotation.TryAccept(keyAge, link.Timestamp, context.Keys.Count))
        {
            return Failed(
                link.AuditId,
                $"audit_id {link.AuditId} is signed with a retired audit chain key after the overlap for that key ended.");
        }

        var matchedKeyed = signingKeyAge is not null;

        if (_attestationsToConfirm.Contains(link.AuditId) && !matchedKeyed)
        {
            return Failed(
                link.AuditId,
                $"gap attestation at audit_id {link.AuditId} is not a keyed row: only the chain key holder can attest a gap.");
        }

        // A later keyed row links to every row accepted before the first keyed one, so those rows count as recorded too.
        var canRecordRetention = matchedKeyed || !_seenKeyed;
        if (matchedKeyed)
        {
            _seenKeyed = true;
            _attestationsToConfirm.Remove(link.AuditId);
        }
        else if (!TryAcceptUnkeyedRow(in link, context))
        {
            return HashMismatch(link.AuditId);
        }

        return AdvanceTo(new AuditChainObservedRow(link, context.EntryHash, context.PreviousHash)
        {
            CanRecordRetention = canRecordRetention,
            CoveredByKey = matchedKeyed || _openGap is not null,
        });
    }

    private static int? FindSigningKeyAge(in AuditChainLink link, HashedRowContext context)
    {
        var keys = context.Keys;
        if (keys.HasCurrent && HashesMatch(Mac(keys.Current.Span, context.PreviousHash, link), context.EntryHash))
        {
            return 0;
        }

        for (var index = 0; index < keys.Retired.Count; index++)
        {
            if (HashesMatch(Mac(keys.Retired[index].Span, context.PreviousHash, link), context.EntryHash))
            {
                return index + 1;
            }
        }

        return null;
    }

    private bool TryAcceptUnkeyedRow(in AuditChainLink link, HashedRowContext context)
    {
        if (!HashesMatch(Legacy(context.PreviousHash, link), context.EntryHash))
        {
            return false;
        }

        if (!context.Keys.HasCurrent || !_seenKeyed)
        {
            return true;
        }

        var candidate = FindUnkeyedGapCandidate(link.AuditId);
        if (candidate is null)
        {
            return false;
        }

        if (link.AuditId == candidate.GapLastAuditId
            && !string.Equals(context.EntryHash, candidate.GapLastEntryHash, StringComparison.Ordinal))
        {
            return false;
        }

        _openGap = candidate;
        _openGapRows = 1;
        return true;
    }

    private AuditIntegrityReport? ObserveOpenUnkeyedGapRow(
        in AuditChainLink link, string entryHash, string? previousHash)
    {
        var gap = _openGap!;
        if (!string.Equals(previousHash, _expectedPreviousHash, StringComparison.Ordinal))
        {
            return Failed(
                link.AuditId,
                $"prev_hash mismatch at audit_id {link.AuditId}: chain link broken inside attested unkeyed gap.");
        }

        if (!HashesMatch(Legacy(previousHash, link), entryHash))
        {
            return HashMismatch(link.AuditId);
        }

        if (link.AuditId == gap.GapLastAuditId
            && !string.Equals(entryHash, gap.GapLastEntryHash, StringComparison.Ordinal))
        {
            return Failed(
                link.AuditId,
                $"audit_id {link.AuditId} does not match the attested gap tail hash from audit_id {gap.AttestationAuditId}.");
        }

        _openGapRows++;
        return AdvanceTo(new AuditChainObservedRow(link, entryHash, previousHash) { CoveredByKey = true });
    }

    private AuditIntegrityReport? AdvanceTo(in AuditChainObservedRow row)
    {
        var observed = row with { AnchorKeyClosed = _keyRotation.IsClosed(_anchorKeyAge, row.Link.Timestamp) };
        if (_head.Observe(in observed) is { } headBreak)
        {
            return Incomplete(headBreak.Reason, headBreak.AuditId);
        }

        _expectedPreviousHash = row.EntryHash;
        _lastHashedAuditId = row.Link.AuditId;
        return null;
    }

    private AuditIntegrityReport? ObserveUnhashedGapRow(long auditId)
    {
        if (_openGap is { GapLastEntryHash: null } gap && auditId <= gap.GapLastAuditId)
        {
            _openGapRows++;
            return null;
        }

        if (_openGap is null)
        {
            foreach (var candidate in _attestations)
            {
                if (candidate.GapLastEntryHash is null && MatchesGapAnchor(candidate, auditId))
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

    private AuditChainGapAttestation? FindUnkeyedGapCandidate(long auditId)
    {
        foreach (var candidate in _attestations)
        {
            if (candidate.GapLastEntryHash is not null && MatchesGapAnchor(candidate, auditId))
            {
                return candidate;
            }
        }

        return null;
    }

    private bool MatchesGapAnchor(AuditChainGapAttestation candidate, long auditId)
        => candidate.GapFirstAuditId == auditId
           && candidate.AnchorAuditId == _lastHashedAuditId
           && string.Equals(candidate.AnchorEntryHash, _expectedPreviousHash, StringComparison.Ordinal);

    private AuditIntegrityReport? CloseGap(AuditChainGapAttestation gap, long auditId, string? previousHash)
    {
        if (auditId <= gap.GapLastAuditId)
        {
            return Failed(
                auditId,
                $"hashed row at audit_id {auditId} lies inside the gap attested at audit_id {gap.AttestationAuditId}.");
        }

        var unkeyedTailMatches = gap.GapLastEntryHash is null
            || string.Equals(_expectedPreviousHash, gap.GapLastEntryHash, StringComparison.Ordinal);
        if (auditId != gap.ResumeAuditId
            || _openGapRows != gap.GapRowCount
            || !unkeyedTailMatches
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
        => Incomplete(reason, auditId);

    private AuditIntegrityReport Incomplete(string reason, long? firstBrokenAuditId = null)
        => new()
        {
            Verified = false,
            RowsChecked = _rowsChecked,
            UnhashedRows = _unhashedRows,
            AttestedGapRows = _attestedGapRows,
            FirstBrokenAuditId = firstBrokenAuditId,
            FailureReason = reason,
        };

    private static string Mac(ReadOnlySpan<byte> chainKey, string? previousHash, in AuditChainLink link)
        => AuditEntryHasher.ComputeEntryMac(chainKey, ToHashInput(previousHash, link));

    private static string Legacy(string? previousHash, in AuditChainLink link)
        => AuditEntryHasher.ComputeEntryHash(ToHashInput(previousHash, link));

    private static AuditEntryHashInput ToHashInput(string? previousHash, in AuditChainLink link)
        => new()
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
            ChainSequence = link.ChainSequence,
        };

    private static bool HashesMatch(string computed, string stored)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(computed), Encoding.UTF8.GetBytes(stored));

    private static string? NormalizeHash(string? hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return null;
        }

        var trimmed = hash.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private readonly record struct HashedRowContext(string EntryHash, string? PreviousHash, AuditChainKeySet Keys);
}
