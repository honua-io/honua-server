// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Xunit;

namespace Honua.Server.Tests.Features.HealthCheck;

[Trait("Tier", "Fast")]
public sealed class AuditChainHeadTests
{
    private static readonly byte[] Key = Enumerable.Repeat((byte)0x21, 32).ToArray();
    private static readonly DateTimeOffset When = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NumberedChain_Verifies_AndReportsItsHead()
    {
        var rows = Chain(3);

        var report = Walk(new AuditChainVerificationContext(), rows);

        report.Verified.Should().BeTrue();
        report.Head.Should().Be(new AuditChainHead(3, 3, rows[2].EntryHash!));
    }

    [Fact]
    public void TailRemoved_BehindPublishedHead_DoesNotVerify()
    {
        var rows = Chain(3);
        var anchor = AnchorAt(rows[2]);

        var report = Walk(new AuditChainVerificationContext { Anchor = anchor }, rows[0], rows[1]);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("removed from the end");
    }

    [Fact]
    public void EmptyLog_WithPublishedHead_DoesNotVerify()
    {
        var anchor = AnchorAt(Chain(2)[1]);

        var report = Walk(new AuditChainVerificationContext { Anchor = anchor });

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("removed from the end");
    }

    [Fact]
    public void RewrittenChain_AtPublishedHead_DoesNotVerify()
    {
        var anchor = AnchorAt(Chain(2)[1]);
        var rewritten = Chain(3, action: "auth.success");

        var report = Walk(new AuditChainVerificationContext { Anchor = anchor }, rewritten);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("rewritten");
        report.FirstBrokenAuditId.Should().Be(2);
    }

    [Fact]
    public void ChainLongerThanPublishedHead_Verifies()
    {
        var rows = Chain(4);

        var report = Walk(new AuditChainVerificationContext { Anchor = AnchorAt(rows[1]) }, rows);

        report.Verified.Should().BeTrue();
    }

    [Fact]
    public void HeadRemoved_WithoutRetentionRecord_DoesNotVerify()
    {
        var rows = Chain(3);

        var report = Walk(new AuditChainVerificationContext(), rows[1], rows[2]);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("removed from the start");
        report.FirstBrokenAuditId.Should().Be(2);
    }

    [Fact]
    public void HeadRemoved_CoveredByKeyedRetentionRecord_Verifies()
    {
        var rows = Chain(3);
        var (marker, markerRow) = RetentionRecord(resume: rows[1], after: rows[2], KeyedHash);

        var report = Walk(new AuditChainVerificationContext { RetentionMarkers = [marker] }, rows[1], rows[2], markerRow);

        report.Verified.Should().BeTrue();
        report.Head!.Sequence.Should().Be(4);
    }

    [Fact]
    public void RetentionStoppedPartWay_BeforeTheRecordedRow_Verifies()
    {
        var rows = Chain(4);
        var (marker, markerRow) = RetentionRecord(resume: rows[2], after: rows[3], KeyedHash);

        var report = Walk(new AuditChainVerificationContext { RetentionMarkers = [marker] }, rows[1], rows[2], rows[3], markerRow);

        report.Verified.Should().BeTrue();
    }

    [Fact]
    public void RowsRemovedPastTheRecordedRow_DoNotVerify()
    {
        var rows = Chain(4);
        var (marker, markerRow) = RetentionRecord(resume: rows[1], after: rows[3], KeyedHash);

        var report = Walk(new AuditChainVerificationContext { RetentionMarkers = [marker] }, rows[2], rows[3], markerRow);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("removed from the start");
    }

    [Fact]
    public void RetentionRecord_WithLegacyDigest_DoesNotCoverRemovedRows()
    {
        var rows = Chain(3);
        var (marker, markerRow) = RetentionRecord(resume: rows[1], after: rows[2], UnkeyedHash);

        var report = Walk(new AuditChainVerificationContext { RetentionMarkers = [marker] }, rows[1], rows[2], markerRow);

        report.Verified.Should().BeFalse();
    }

    [Fact]
    public void RecordedRow_WithAnotherDigest_DoesNotVerify()
    {
        var rows = Chain(3);
        var (marker, markerRow) = RetentionRecord(resume: rows[1], after: rows[2], KeyedHash);
        var misnamed = marker with { ResumeEntryHash = new string('f', 64) };

        var report = Walk(new AuditChainVerificationContext { RetentionMarkers = [misnamed] }, rows[1], rows[2], markerRow);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("does not resume");
    }

    [Fact]
    public void UnnumberedChain_WithoutItsFirstRow_DoesNotVerify()
    {
        var first = Row(1, sequence: null, Input(previous: null));
        var second = Row(2, sequence: null, Input(first.EntryHash));

        var report = Walk(new AuditChainVerificationContext(), second);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("removed from the start");
    }

    [Fact]
    public void RelinkedChain_WithSequenceGap_DoesNotVerify()
    {
        var first = Row(1, 1, Input(previous: null));
        var second = Row(2, 2, Input(first.EntryHash));
        var relinked = Row(3, 4, Input(second.EntryHash));

        var report = Walk(new AuditChainVerificationContext(), first, second, relinked);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("does not follow");
    }

    [Fact]
    public void GenesisRow_NotNumberedOne_DoesNotVerify()
    {
        var report = Walk(new AuditChainVerificationContext(), Row(5, 5, Input(previous: null)));

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("does not start the chain");
    }

    [Fact]
    public void UnnumberedRow_AfterNumberedRows_DoesNotVerify()
    {
        var first = Row(1, 1, Input(previous: null));
        var unnumbered = Row(2, sequence: null, Input(first.EntryHash));

        var report = Walk(new AuditChainVerificationContext(), first, unnumbered);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("no chain_seq");
    }

    [Fact]
    public void Anchor_RoundTrips_AndRejectsAnyChangedField()
    {
        var anchor = AuditChainAnchor.Sign(Key, new AuditChainHead(9, 42, new string('a', 64)), When);

        var parsed = AuditChainAnchor.TryParse(anchor.ToJsonUtf8());

        parsed.Should().Be(anchor);
        parsed!.Verifies(Key).Should().BeTrue();
        (parsed with { Sequence = 8 }).Verifies(Key).Should().BeFalse();
        (parsed with { EntryHash = new string('b', 64) }).Verifies(Key).Should().BeFalse();
        parsed.Verifies(Enumerable.Repeat((byte)0x22, 32).ToArray()).Should().BeFalse();
        AuditChainAnchor.TryParse("{\"schema\":\"other\"}"u8).Should().BeNull();
    }

    [Fact]
    public void NumberedDigest_DiffersFromUnnumberedDigest()
    {
        var bare = Input(previous: null);

        AuditEntryHasher.ComputeEntryMac(Key, bare with { ChainSequence = 1 })
            .Should().NotBe(AuditEntryHasher.ComputeEntryMac(Key, bare));
        AuditEntryHasher.ComputeEntryMac(Key, bare with { ChainSequence = 1 })
            .Should().NotBe(AuditEntryHasher.ComputeEntryMac(Key, bare with { ChainSequence = 2 }));
    }

    private static AuditIntegrityReport Walk(AuditChainVerificationContext context, params AuditChainLink[] rows)
    {
        var cursor = new AuditChainVerificationCursor(context);
        foreach (var row in rows)
        {
            if (cursor.Observe(row, Key) is { } failure)
            {
                return failure;
            }
        }

        return cursor.Complete(Key);
    }

    private static AuditChainLink[] Chain(int count, string action = "auth.failure")
    {
        var rows = new AuditChainLink[count];
        string? previous = null;
        for (var i = 0; i < count; i++)
        {
            rows[i] = Row(i + 1, i + 1, Input(previous, action));
            previous = rows[i].EntryHash;
        }

        return rows;
    }

    private static AuditChainAnchor AnchorAt(AuditChainLink row)
        => AuditChainAnchor.Sign(Key, new AuditChainHead(row.ChainSequence!.Value, row.AuditId, row.EntryHash!), When);

    private static (AuditChainRetentionMarker Marker, AuditChainLink Row) RetentionRecord(
        AuditChainLink resume, AuditChainLink after, Func<AuditEntryHashInput, string> hash)
    {
        var markerAuditId = after.AuditId + 1;
        var marker = new AuditChainRetentionMarker
        {
            MarkerAuditId = markerAuditId,
            ResumeAuditId = resume.AuditId,
            ResumeEntryHash = resume.EntryHash!,
        };
        var input = Input(after.EntryHash) with
        {
            EventType = AuditEventType.DataDelete,
            Actor = "audit-retention",
            ActorType = AuditActorType.System,
            ResourceType = AuditChainRetentionMarker.ResourceType,
            ResourceId = marker.ResourceId,
            Action = AuditChainRetentionMarker.Action,
            Outcome = AuditOutcome.Success,
            Details = marker.ToDetails(),
            ChainSequence = after.ChainSequence + 1,
        };
        return (marker, ToLink(markerAuditId, input, hash));
    }

    private static AuditChainLink Row(long id, long? sequence, AuditEntryHashInput input)
        => ToLink(id, input with
        {
            ChainSequence = sequence,
            CorrelationId = "corr-" + id.ToString(CultureInfo.InvariantCulture),
        }, KeyedHash);

    private static string KeyedHash(AuditEntryHashInput input) => AuditEntryHasher.ComputeEntryMac(Key, input);

    private static string UnkeyedHash(AuditEntryHashInput input) => AuditEntryHasher.ComputeEntryHash(input);

    private static AuditEntryHashInput Input(string? previous, string action = "auth.failure") => new()
    {
        PreviousHash = previous,
        Timestamp = When,
        EventType = AuditEventType.Authentication,
        Actor = "user-1",
        ActorType = AuditActorType.UserId,
        ResourceType = "session",
        ResourceId = "/sharing/rest/generateToken",
        Action = action,
        Outcome = AuditOutcome.Failure,
        CorrelationId = "corr",
        RemoteIp = "10.0.0.1",
        UserAgent = "agent/1.0",
        Details = "{}",
    };

    private static AuditChainLink ToLink(long id, AuditEntryHashInput input, Func<AuditEntryHashInput, string> hash) => new()
    {
        AuditId = id,
        Timestamp = input.Timestamp,
        EventType = input.EventType,
        Actor = input.Actor,
        ActorType = input.ActorType,
        ResourceType = input.ResourceType,
        ResourceId = input.ResourceId,
        Action = input.Action,
        Outcome = input.Outcome,
        CorrelationId = input.CorrelationId,
        RemoteIp = input.RemoteIp,
        UserAgent = input.UserAgent,
        Details = input.Details,
        PreviousHash = input.PreviousHash,
        ChainSequence = input.ChainSequence,
        EntryHash = hash(input),
    };
}
