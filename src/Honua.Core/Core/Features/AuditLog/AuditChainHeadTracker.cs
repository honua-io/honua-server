// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.AuditLog;

internal sealed record AuditChainVerificationContext
{
    public IReadOnlyList<AuditChainGapAttestation> Attestations { get; init; } = [];

    public IReadOnlyList<AuditChainRetentionMarker> RetentionMarkers { get; init; } = [];

    // Already checked against the chain key by the caller.
    public AuditChainAnchor? Anchor { get; init; }
}

internal readonly record struct AuditChainBreak(long? AuditId, string Reason);

// CanRecordRetention is false for a row that anyone able to write the table could have appended.
internal readonly record struct AuditChainObservedRow(AuditChainLink Link, string EntryHash, string? PreviousHash)
{
    public bool CanRecordRetention { get; init; }

    // An open gap verifies only under a keyed attestation of its rows, so these may be unnumbered.
    public bool InOpenGap { get; init; }
}

// Row links prove that every row between two survivors is still present. Numbered rows, retention markers and the anchor
// extend that to the oldest rows, the newest rows and the table as a whole.
internal sealed class AuditChainHeadTracker
{
    private readonly IReadOnlyList<AuditChainRetentionMarker> _retentionMarkers;
    private readonly AuditChainAnchor? _anchor;
    private AuditChainRetentionMarker? _markerToConfirm;
    private AuditChainRetentionMarker? _pendingResume;
    private bool _started;

    public AuditChainHeadTracker(AuditChainVerificationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _retentionMarkers = context.RetentionMarkers;
        _anchor = context.Anchor;
    }

    public AuditChainHead? Head { get; private set; }

    public AuditChainBreak? Observe(in AuditChainObservedRow row)
    {
        var failure = (_started ? CheckNext(row) : CheckStart(row))
            ?? CheckPendingResume(row)
            ?? ConfirmMarker(row)
            ?? CheckAnchor(row);
        if (failure is not null)
        {
            return failure;
        }

        _started = true;
        if (row.Link.ChainSequence is { } sequence)
        {
            Head = new AuditChainHead(sequence, row.Link.AuditId, row.EntryHash);
        }

        return null;
    }

    public AuditChainBreak? Complete()
    {
        if (_pendingResume is { } pending)
        {
            return MissingResume(pending);
        }

        if (_markerToConfirm is { } marker)
        {
            return new AuditChainBreak(
                marker.MarkerAuditId, $"retention record at audit_id {marker.MarkerAuditId} was not found in the chain.");
        }

        var lastSequence = Head?.Sequence ?? 0;
        return _anchor is { } anchor && lastSequence < anchor.Sequence
            ? new AuditChainBreak(
                null,
                $"the chain ends at chain_seq {lastSequence}, before the published head at chain_seq {anchor.Sequence}: rows were removed from the end of the log.")
            : null;
    }

    private AuditChainBreak? CheckStart(in AuditChainObservedRow row)
    {
        var auditId = row.Link.AuditId;
        if (row.PreviousHash is null)
        {
            return row.Link.ChainSequence is null or 1
                ? null
                : new AuditChainBreak(auditId, $"chain_seq {row.Link.ChainSequence} at audit_id {auditId} does not start the chain.");
        }

        _pendingResume = FindCoveringMarker(auditId);
        _markerToConfirm = _pendingResume;
        return _pendingResume is not null
            ? null
            : new AuditChainBreak(
                auditId,
                $"audit_id {auditId} is not the first row of the chain and no retention record covers the rows before it: rows were removed from the start of the log.");
    }

    // Retention may stop part way and continue in a later sweep, so the chain may start anywhere up to the recorded
    // resume row.
    private AuditChainRetentionMarker? FindCoveringMarker(long firstAuditId)
        => _retentionMarkers.Where(marker => marker.ResumeAuditId >= firstAuditId).MinBy(static marker => marker.ResumeAuditId);

    private AuditChainBreak? CheckNext(in AuditChainObservedRow row)
    {
        var link = row.Link;
        if (link.ChainSequence is not { } sequence)
        {
            return Head is null || row.InOpenGap
                ? null
                : new AuditChainBreak(link.AuditId, $"audit_id {link.AuditId} has no chain_seq after numbered rows.");
        }

        var previous = Head?.Sequence ?? 0;
        return sequence == previous + 1
            ? null
            : new AuditChainBreak(
                link.AuditId,
                $"chain_seq {sequence} at audit_id {link.AuditId} does not follow chain_seq {previous}: rows were removed or reordered.");
    }

    private AuditChainBreak? CheckPendingResume(in AuditChainObservedRow row)
    {
        if (_pendingResume is not { } pending || row.Link.AuditId < pending.ResumeAuditId)
        {
            return null;
        }

        _pendingResume = null;
        if (row.Link.AuditId > pending.ResumeAuditId)
        {
            return MissingResume(pending);
        }

        return string.Equals(row.EntryHash, pending.ResumeEntryHash, StringComparison.Ordinal)
            ? null
            : new AuditChainBreak(
                row.Link.AuditId,
                $"audit_id {row.Link.AuditId} does not resume the chain as recorded by the retention record at audit_id {pending.MarkerAuditId}.");
    }

    private static AuditChainBreak MissingResume(AuditChainRetentionMarker pending)
        => new(
            pending.ResumeAuditId,
            $"audit_id {pending.ResumeAuditId}, recorded by the retention record at audit_id {pending.MarkerAuditId}, is missing from the chain.");

    private AuditChainBreak? ConfirmMarker(in AuditChainObservedRow row)
    {
        if (_markerToConfirm?.MarkerAuditId != row.Link.AuditId)
        {
            return null;
        }

        _markerToConfirm = null;
        return row.CanRecordRetention
            ? null
            : new AuditChainBreak(row.Link.AuditId, $"retention record at audit_id {row.Link.AuditId} is not a keyed row.");
    }

    private AuditChainBreak? CheckAnchor(in AuditChainObservedRow row)
    {
        if (_anchor is not { } anchor || row.Link.ChainSequence != anchor.Sequence)
        {
            return null;
        }

        return row.Link.AuditId == anchor.AuditId && string.Equals(row.EntryHash, anchor.EntryHash, StringComparison.Ordinal)
            ? null
            : new AuditChainBreak(
                row.Link.AuditId,
                $"the row at chain_seq {anchor.Sequence} differs from the published chain head: the log was rewritten.");
    }
}
