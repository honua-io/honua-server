// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.AuditLog;

internal readonly record struct AuditChainGapAttestorDependencies(
    IAdoNetDatabaseConnectionProvider ConnectionProvider,
    IAuditLog AuditLog,
    IAuditLogIntegrityVerifier Verifier);

internal sealed class PostgresAuditChainGapAttestor : IAuditChainGapAttestor
{
    private const int MaxReasonLength = 512;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly IAuditLog _auditLog;
    private readonly IAuditLogIntegrityVerifier _verifier;
    private readonly string _table;
    private readonly AuditChainKeySet _keys;

    public PostgresAuditChainGapAttestor(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        IAuditLog auditLog,
        IAuditLogIntegrityVerifier verifier,
        string? schemaName,
        ReadOnlyMemory<byte> chainKey)
        : this(
            new AuditChainGapAttestorDependencies(connectionProvider, auditLog, verifier),
            schemaName,
            new AuditChainKeySet(chainKey, ReadOnlyMemory<byte>.Empty))
    {
    }

    public PostgresAuditChainGapAttestor(
        AuditChainGapAttestorDependencies dependencies,
        string? schemaName,
        AuditChainKeySet keys)
    {
        _connectionProvider = dependencies.ConnectionProvider ?? throw new ArgumentNullException(nameof(dependencies));
        _auditLog = dependencies.AuditLog ?? throw new ArgumentNullException(nameof(dependencies));
        _verifier = dependencies.Verifier ?? throw new ArgumentNullException(nameof(dependencies));
        _table = SchemaSearchPath.QualifyTable("audit_log", schemaName);
        _keys = new AuditChainKeySet(keys.Current.ToArray(), keys.Previous.ToArray());
    }

    public async Task<AuditChainGapAttestationOutcome> AttestAsync(
        AuditChainGapAttestationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var reason = request.Reason.Trim();
        if (reason.Length == 0 || reason.Length > MaxReasonLength)
        {
            return Refused($"reason is required and must be at most {MaxReasonLength} characters.", report: null);
        }

        // Only a keyed row proves who attested the gap; without a key the verifier
        // could not accept the attestation anyway.
        if (!_keys.HasCurrent)
        {
            return new AuditChainGapAttestationOutcome
            {
                Status = AuditChainGapAttestationStatus.KeyNotConfigured,
                Detail = "AuditLog:ChainVerification:Key is not configured; configure the chain key before rolling updates and activate it before attesting a gap.",
            };
        }

        var before = await _verifier.VerifyAsync(cancellationToken).ConfigureAwait(false);
        if (before.FirstBrokenAuditId != request.GapFirstAuditId)
        {
            var actual = before.FirstBrokenAuditId is { } broken
                ? string.Create(CultureInfo.InvariantCulture, $"the first verification failure is at audit_id {broken}")
                : "the chain has no row-level failure";
            return Refused($"gapFirstAuditId must be the first failing row; {actual}.", before);
        }

        var shape = await ReadGapShapeAsync(request.GapFirstAuditId, cancellationToken).ConfigureAwait(false);
        if (shape.Refusal is not null)
        {
            return Refused(shape.Refusal, before);
        }

        return await RecordAttestationAsync(
            new AttestationWriteContext(request, shape.Attestation! with { Reason = reason }, before),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<AuditChainGapAttestationOutcome> RecordAttestationAsync(
        AttestationWriteContext write,
        CancellationToken cancellationToken)
    {
        var receipt = await _auditLog.RecordAsync(
            new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = AuditEventType.AdminAction,
                Actor = write.Request.Actor,
                ActorType = AuditActorType.UserId,
                ResourceType = AuditChainGapAttestation.ResourceType,
                ResourceId = write.Attestation.ResourceId,
                Action = AuditChainGapAttestation.Action,
                Outcome = AuditOutcome.Success,
                CorrelationId = write.Request.CorrelationId,
                RemoteIp = write.Request.RemoteIp,
                UserAgent = write.Request.UserAgent,
                Details = write.Attestation.ToDetails(),
            },
            cancellationToken).ConfigureAwait(false);

        if (receipt is null || !long.TryParse(receipt, NumberStyles.None, CultureInfo.InvariantCulture, out var auditId))
        {
            return new AuditChainGapAttestationOutcome
            {
                Status = AuditChainGapAttestationStatus.WriteFailed,
                Detail = "the audit store did not accept the attestation row.",
                Report = write.Before,
            };
        }

        var after = await _verifier.VerifyAsync(cancellationToken).ConfigureAwait(false);
        return new AuditChainGapAttestationOutcome
        {
            Status = AuditChainGapAttestationStatus.Attested,
            Attestation = write.Attestation with { AttestationAuditId = auditId },
            Report = after,
        };
    }

    private async Task<GapShape> ReadGapShapeAsync(long gapFirst, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider
            .OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        var first = await ReadLinkAsync(
            new RowQuery(connection, $"SELECT {PostgresAuditLinkReader.LinkSelectColumns} FROM {_table} WHERE audit_id = @id", gapFirst),
            cancellationToken).ConfigureAwait(false);
        if (first is null)
        {
            return GapShape.Refuse("gapFirstAuditId must name an existing unhashed or unkeyed row.");
        }

        var anchor = await ReadLinkAsync(
            new RowQuery(connection, $"SELECT {PostgresAuditLinkReader.LinkSelectColumns} FROM {_table} WHERE audit_id < @id ORDER BY audit_id DESC LIMIT 1", gapFirst),
            cancellationToken).ConfigureAwait(false);
        if (anchor?.EntryHash is null)
        {
            return GapShape.Refuse("the row before gapFirstAuditId is not hashed, so this is not a downgrade gap.");
        }

        var gapStart = new GapStartContext(connection, anchor.Value, first.Value);
        return first.Value.EntryHash is null
            ? await ReadUnhashedGapShapeAsync(gapStart, cancellationToken).ConfigureAwait(false)
            : await ReadUnkeyedGapShapeAsync(gapStart, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GapShape> ReadUnhashedGapShapeAsync(
        GapStartContext start,
        CancellationToken cancellationToken)
    {
        var anchorHash = start.Anchor.EntryHash!;
        var gapFirst = start.First.AuditId;
        var resume = await ReadLinkAsync(
            new RowQuery(start.Connection, $"SELECT {PostgresAuditLinkReader.LinkSelectColumns} FROM {_table} WHERE audit_id > @id AND entry_hash IS NOT NULL ORDER BY audit_id ASC LIMIT 1", gapFirst),
            cancellationToken).ConfigureAwait(false);
        if (resume is null)
        {
            return GapShape.Refuse("no hashed row follows the gap; deploy a hash-chaining release before attesting it.");
        }

        if (resume.Value.PreviousHash is { } resumePrevious
            && !string.Equals(resumePrevious, anchorHash, StringComparison.Ordinal))
        {
            return GapShape.Refuse(string.Create(
                CultureInfo.InvariantCulture,
                $"audit_id {resume.Value.AuditId} links to neither the anchor nor a new chain; that is not a downgrade gap."));
        }

        await using var command = new NpgsqlCommand(
            $"SELECT MAX(audit_id), COUNT(*) FROM {_table} WHERE audit_id >= @first AND audit_id < @resume",
            start.Connection);
        command.Parameters.AddWithValue("@first", gapFirst);
        command.Parameters.AddWithValue("@resume", resume.Value.AuditId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);

        return new GapShape(
            new AuditChainGapAttestation
            {
                AnchorAuditId = start.Anchor.AuditId,
                AnchorEntryHash = anchorHash,
                GapFirstAuditId = gapFirst,
                GapLastAuditId = reader.GetInt64(0),
                GapRowCount = reader.GetInt64(1),
                ResumeAuditId = resume.Value.AuditId,
                ResumePreviousHash = resume.Value.PreviousHash,
                Reason = string.Empty,
            },
            Refusal: null);
    }

    private async Task<GapShape> ReadUnkeyedGapShapeAsync(
        GapStartContext start,
        CancellationToken cancellationToken)
    {
        var anchor = start.Anchor;
        var first = start.First;
        if (!PostgresAuditLinkReader.IsKeyedMac(in anchor, _keys))
        {
            return GapShape.Refuse("the row before gapFirstAuditId is not a keyed row, so this is not an unkeyed downgrade gap.");
        }

        if (PostgresAuditLinkReader.IsKeyedMac(in first, _keys) || !PostgresAuditLinkReader.IsLegacyDigest(in first))
        {
            return GapShape.Refuse("gapFirstAuditId must name an existing unhashed row or an unkeyed SHA-256 downgrade row.");
        }

        var anchorHash = anchor.EntryHash!;
        if (first.PreviousHash is not null && !string.Equals(first.PreviousHash, anchorHash, StringComparison.Ordinal))
        {
            return GapShape.Refuse("gapFirstAuditId does not link to the keyed anchor or start a fresh unkeyed run.");
        }

        return await ScanUnkeyedRunAsync(start, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GapShape> ScanUnkeyedRunAsync(GapStartContext start, CancellationToken cancellationToken)
    {
        var gapLastId = start.First.AuditId;
        var gapLastHash = start.First.EntryHash!;
        long gapRows = 1;

        await using var command = new NpgsqlCommand(
            $"SELECT {PostgresAuditLinkReader.LinkSelectColumns} FROM {_table} WHERE audit_id > @first ORDER BY audit_id ASC",
            start.Connection);
        command.Parameters.AddWithValue("@first", start.First.AuditId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var current = PostgresAuditLinkReader.ReadLink(reader);
            if (PostgresAuditLinkReader.IsKeyedMac(in current, _keys))
            {
                return BuildUnkeyedAttestation(start.Anchor, start.First.AuditId, new UnkeyedRunSummary
                {
                    GapLastId = gapLastId,
                    GapLastHash = gapLastHash,
                    GapRows = gapRows,
                    Resume = current,
                });
            }

            if (!ContinuesUnkeyedRun(in current, gapLastHash))
            {
                return RefuseBrokenUnkeyedRun(current.AuditId);
            }

            gapLastId = current.AuditId;
            gapLastHash = current.EntryHash!;
            gapRows++;
        }

        return GapShape.Refuse("no keyed row follows the unkeyed run; restore the chain key and record a keyed row before attesting it.");
    }

    private static GapShape RefuseBrokenUnkeyedRun(long auditId)
        => GapShape.Refuse(string.Create(
            CultureInfo.InvariantCulture,
            $"audit_id {auditId} breaks the unkeyed run before a keyed row resumes the chain."));

    private static bool ContinuesUnkeyedRun(in AuditChainLink current, string expectedPreviousHash)
        => current.EntryHash is not null
           && string.Equals(current.PreviousHash, expectedPreviousHash, StringComparison.Ordinal)
           && PostgresAuditLinkReader.IsLegacyDigest(in current);

    private static GapShape BuildUnkeyedAttestation(
        AuditChainLink anchor,
        long gapFirst,
        UnkeyedRunSummary run)
    {
        var anchorHash = anchor.EntryHash!;
        var resumePrev = run.Resume.PreviousHash;
        if (resumePrev is not null
            && !string.Equals(resumePrev, anchorHash, StringComparison.Ordinal)
            && !string.Equals(resumePrev, run.GapLastHash, StringComparison.Ordinal))
        {
            return GapShape.Refuse(string.Create(
                CultureInfo.InvariantCulture,
                $"audit_id {run.Resume.AuditId} links to neither the anchor, the unkeyed run tail, nor a new chain."));
        }

        return new GapShape(
            new AuditChainGapAttestation
            {
                AnchorAuditId = anchor.AuditId,
                AnchorEntryHash = anchorHash,
                GapFirstAuditId = gapFirst,
                GapLastAuditId = run.GapLastId,
                GapRowCount = run.GapRows,
                GapLastEntryHash = run.GapLastHash,
                ResumeAuditId = run.Resume.AuditId,
                ResumePreviousHash = resumePrev,
                Reason = string.Empty,
            },
            Refusal: null);
    }

    private static async Task<AuditChainLink?> ReadLinkAsync(
        RowQuery query,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(query.Sql, query.Connection);
        command.Parameters.AddWithValue("@id", query.AuditId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? PostgresAuditLinkReader.ReadLink(reader)
            : null;
    }

    private static AuditChainGapAttestationOutcome Refused(string detail, AuditIntegrityReport? report)
        => new()
        {
            Status = AuditChainGapAttestationStatus.Refused,
            Detail = detail,
            Report = report,
        };

    private readonly record struct AttestationWriteContext(
        AuditChainGapAttestationRequest Request,
        AuditChainGapAttestation Attestation,
        AuditIntegrityReport Before);

    private readonly record struct RowQuery(NpgsqlConnection Connection, string Sql, long AuditId);

    private readonly record struct GapStartContext(
        NpgsqlConnection Connection,
        AuditChainLink Anchor,
        AuditChainLink First);

    private readonly record struct UnkeyedRunSummary
    {
        public required long GapLastId { get; init; }
        public required string GapLastHash { get; init; }
        public required long GapRows { get; init; }
        public required AuditChainLink Resume { get; init; }
    }

    private readonly record struct GapShape(AuditChainGapAttestation? Attestation, string? Refusal)
    {
        public static GapShape Refuse(string refusal) => new(null, refusal);
    }
}
