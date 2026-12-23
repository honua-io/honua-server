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
    public void KeyedUnnumberedRows_AmongNumberedRows_Verify()
    {
        var rows = ChainOf(1, 2, null, null, 3, null, 4);

        var report = Walk(new AuditChainVerificationContext(), rows);

        report.Verified.Should().BeTrue(report.FailureReason);
        report.Head.Should().Be(new AuditChainHead(4, 7, rows[6].EntryHash!));
    }

    [Fact]
    public void KeyedUnnumberedTail_IsPartOfTheReportedHead()
    {
        var rows = ChainOf(1, 2, null);

        var report = Walk(new AuditChainVerificationContext(), rows);

        report.Verified.Should().BeTrue(report.FailureReason);
        report.Head.Should().Be(new AuditChainHead(2, 3, rows[2].EntryHash!));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void MixedChain_WithoutOneRow_DoesNotVerify(long removedAuditId)
    {
        var rows = ChainOf(1, 2, null, null, 3, 4, null);
        var context = new AuditChainVerificationContext { Anchor = AnchorAt(rows[^1], sequence: 4) };
        Walk(context, rows).Verified.Should().BeTrue();

        var report = Walk(context, [.. rows.Where(row => row.AuditId != removedAuditId)]);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().MatchRegex("removed|deleted");
    }

    [Fact]
    public void UnnumberedTail_ReplacedByANumberedRow_DoesNotVerifyAgainstThePublishedHead()
    {
        var rows = ChainOf(1, 2, null);
        var replacement = Row(4, 3, Input(rows[1].EntryHash));

        var report = Walk(
            new AuditChainVerificationContext { Anchor = AnchorAt(rows[2], sequence: 2) }, rows[0], rows[1], replacement);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("rewritten");
        report.FirstBrokenAuditId.Should().Be(4);
    }

    [Fact]
    public void RestartedLog_WithPublishedHead_DoesNotVerify()
    {
        var anchor = AnchorAt(ChainOf(1, 2, null)[2], sequence: 2);
        var restarted = Row(9, sequence: null, Input(previous: null));

        var report = Walk(new AuditChainVerificationContext { Anchor = anchor }, restarted);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("rewritten");
    }

    [Fact]
    public void AlteredUnnumberedRow_AfterNumberedRows_DoesNotVerify()
    {
        var rows = ChainOf(1, 2, null, 3);
        rows[2] = rows[2] with { Actor = "someone-else" };

        var report = Walk(new AuditChainVerificationContext(), rows);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(3);
        report.FailureReason.Should().Contain("entry_hash");
    }

    [Fact]
    public void ReorderedUnnumberedRows_DoNotVerify()
    {
        var rows = ChainOf(1, null, null, 2);

        var report = Walk(new AuditChainVerificationContext(), rows[0], rows[2], rows[1], rows[3]);

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("reordered");
    }

    [Fact]
    public void NumberedRow_WithItsNumberCleared_DoesNotVerify()
    {
        var rows = ChainOf(1, 2, 3);
        rows[1] = rows[1] with { ChainSequence = null };

        var report = Walk(new AuditChainVerificationContext(), rows);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(2);
        report.FailureReason.Should().Contain("entry_hash");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void NumberAfterUnnumberedRows_ThatDoesNotContinueTheCount_DoesNotVerify(long nextSequence)
    {
        var report = Walk(new AuditChainVerificationContext(), ChainOf(1, 2, null, nextSequence));

        report.Verified.Should().BeFalse();
        report.FailureReason.Should().Contain("does not follow");
    }

    [Fact]
    public void UnkeyedUnnumberedRow_AfterKeyedNumberedRows_DoesNotVerify()
    {
        var rows = ChainOf(1, 2);
        var unkeyed = ToLink(3, Input(rows[1].EntryHash), UnkeyedHash);

        var report = Walk(new AuditChainVerificationContext(), rows[0], rows[1], unkeyed);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(3);
        report.FailureReason.Should().Contain("entry_hash");
    }

    [Fact]
    public void UnkeyedUnnumberedRow_AfterUnkeyedNumberedRow_DoesNotVerify()
    {
        var numbered = ToLink(1, Input(previous: null) with { ChainSequence = 1 }, UnkeyedHash);
        var unnumbered = ToLink(2, Input(numbered.EntryHash), UnkeyedHash);

        var report = Walk(new AuditChainVerificationContext(), numbered, unnumbered);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(2);
        report.FailureReason.Should().Contain("no chain_seq");
        report.FailureReason.Should().Contain("AuditLog:ChainVerification:Key");
    }

    [Fact]
    public void KeyedUnnumberedRow_AfterKeyedNumberedRow_DuringRollingUpdate_Verifies()
    {
        var numbered = ToLink(1, Input(previous: null) with { ChainSequence = 1 }, KeyedHash);
        var unnumbered = ToLink(2, Input(numbered.EntryHash), KeyedHash);

        var report = Walk(new AuditChainVerificationContext(), numbered, unnumbered);

        report.Verified.Should().BeTrue(report.FailureReason);
        report.Head.Should().Be(new AuditChainHead(1, 2, unnumbered.EntryHash!));
    }

    [Fact]
    public void RetainedChain_StartingAtAnUnnumberedRowAfterNumberedRows_Verifies()
    {
        var rows = ChainOf(1, 2, null, 3);
        var (marker, markerRow) = RetentionRecord(resume: rows[2], after: rows[3], KeyedHash);
        var context = new AuditChainVerificationContext
        {
            RetentionMarkers = [marker],
            Anchor = AnchorAt(rows[1], sequence: 2),
        };

        var report = Walk(context, rows[2], rows[3], markerRow);

        report.Verified.Should().BeTrue(report.FailureReason);
        report.Head!.Sequence.Should().Be(4);
    }

    [Fact]
    public void RetainedChain_StartingAfterThePublishedHead_WithALowerNumber_DoesNotVerify()
    {
        var rows = ChainOf(1, 2, null, 3);
        var (marker, markerRow) = RetentionRecord(resume: rows[2], after: rows[3], KeyedHash);
        var context = new AuditChainVerificationContext
        {
            RetentionMarkers = [marker],
            Anchor = AnchorAt(rows[1], sequence: 9),
        };

        var report = Walk(context, rows[2], rows[3], markerRow);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(4);
    }

    [Fact]
    public void Anchor_AtAnUnnumberedRow_IsAheadOfTheNumberedRowBeforeIt()
    {
        var rows = ChainOf(1, 2, null);
        var numbered = AnchorAt(rows[1], sequence: 2);
        var unnumbered = AnchorAt(rows[2], sequence: 2);

        unnumbered.IsBehind(numbered).Should().BeFalse();
        numbered.IsBehind(unnumbered).Should().BeTrue();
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

    private static AuditChainLink[] ChainOf(params long?[] sequences)
    {
        var rows = new AuditChainLink[sequences.Length];
        string? previous = null;
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i] = Row(i + 1, sequences[i], Input(previous));
            previous = rows[i].EntryHash;
        }

        return rows;
    }

    private static AuditChainAnchor AnchorAt(AuditChainLink row) => AnchorAt(row, row.ChainSequence!.Value);

    private static AuditChainAnchor AnchorAt(AuditChainLink row, long sequence)
        => AuditChainAnchor.Sign(Key, new AuditChainHead(sequence, row.AuditId, row.EntryHash!), When);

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
