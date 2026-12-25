// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.HealthCheck;

public sealed class AuditChainKeyRotationTests
{
    private const long AlteredRow = 1;

    private static readonly byte[] CurrentKey = KeyOf(0x2A);
    private static readonly byte[] PreviousKey = KeyOf(0x19);
    private static readonly byte[] OldestKey = KeyOf(0x0B);
    private static readonly DateTimeOffset RotatedAt = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [UnitTheory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(60)]
    public void KeyRotation_PreviousKeySignsWithinTheOverlap_Verifies(int minutesAfterRotation)
    {
        var report = Walk(
            (PreviousKey, -5), (CurrentKey, 0), (PreviousKey, minutesAfterRotation), (CurrentKey, minutesAfterRotation));

        report.Verified.Should().BeTrue(report.FailureReason);
        report.RowsChecked.Should().Be(4);
    }

    [UnitTest]
    public void KeyRotation_RevertingToPreviousKeyAfterCurrentKey_DoesNotVerify()
    {
        var report = Walk((PreviousKey, -5), (CurrentKey, 0), (PreviousKey, 61));

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(3);
        report.FailureReason.Should().Contain("retired");
    }

    [UnitTest]
    public void KeyRotation_PreviousKeyClaimsAnEarlierTimeAfterTheOverlapPassed_DoesNotVerify()
    {
        var report = Walk((PreviousKey, -5), (CurrentKey, 0), (CurrentKey, 61), (PreviousKey, 30));

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(4);
    }

    [UnitTest]
    public void KeyRotation_TwoRotations_VerifiesEveryRetiredKeyInItsOwnOverlap()
    {
        var report = Walk(
            (OldestKey, -600), (PreviousKey, -300), (OldestKey, -290), (PreviousKey, -10), (CurrentKey, 0), (PreviousKey, 20), (CurrentKey, 90));

        report.Verified.Should().BeTrue(report.FailureReason);
    }

    [UnitTest]
    public void KeyRotation_OldestKeySignsDuringALaterOverlap_DoesNotVerify()
    {
        var report = Walk((OldestKey, -600), (PreviousKey, -300), (CurrentKey, 0), (OldestKey, 10));

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(4);
    }

    [UnitTest]
    public void KeyRotation_AlteredRowWithinTheOverlap_IsReported()
    {
        var rows = Sign((PreviousKey, -5), (CurrentKey, 0), (PreviousKey, 10));
        rows[AlteredRow] = rows[AlteredRow] with { Timestamp = RotatedAt.AddMinutes(-1) };

        var report = Verify(rows, CurrentKey, PreviousKey);

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(AlteredRow + 1);
        report.FailureReason.Should().Contain("altered");
    }

    [UnitTest]
    public void PublishedHead_SignedWithPreviousKeyJustBeforeTheRotation_Verifies()
        => WalkWithHeadAt(row: 0, PreviousKey, (PreviousKey, -5), (CurrentKey, 0), (CurrentKey, 90))
            .Verified.Should().BeTrue();

    [UnitTest]
    public void PublishedHead_SignedWithPreviousKeyDuringTheOverlap_Verifies()
        => WalkWithHeadAt(row: 1, PreviousKey, (PreviousKey, -5), (CurrentKey, 30), (CurrentKey, 120))
            .Verified.Should().BeTrue();

    [UnitTest]
    public void PublishedHead_SignedWithPreviousKeyAfterTheOverlap_DoesNotVerify()
    {
        var report = WalkWithHeadAt(row: 2, PreviousKey, (PreviousKey, -5), (CurrentKey, 0), (CurrentKey, 61));

        report.Verified.Should().BeFalse();
        report.FirstBrokenAuditId.Should().Be(3);
        report.FailureReason.Should().Contain("published chain head").And.Contain("retired");
    }

    [UnitTest]
    public void PublishedHead_SignedWithOldestKeyJustBeforeItsRotation_Verifies()
        => WalkWithHeadAt(row: 0, OldestKey, (OldestKey, -600), (PreviousKey, -300), (CurrentKey, 0))
            .Verified.Should().BeTrue();

    [UnitTest]
    public void PublishedHead_SignedWithOldestKeyAfterItsOverlap_DoesNotVerify()
        => WalkWithHeadAt(row: 2, OldestKey, (OldestKey, -600), (PreviousKey, -300), (PreviousKey, -200), (CurrentKey, 0))
            .FirstBrokenAuditId.Should().Be(3);

    [UnitTest]
    public void PublishedHead_SignedWithCurrentKey_VerifiesAnywhereInTheChain()
        => WalkWithHeadAt(row: 2, CurrentKey, (PreviousKey, -5), (CurrentKey, 0), (CurrentKey, 90))
            .Verified.Should().BeTrue();

    [UnitTheory]
    [InlineData("{0},,{1}")]
    [InlineData("{0},")]
    [InlineData(",{0}")]
    [InlineData("{0}, ,{1}")]
    public void AuditChainKeySnapshot_EmptyEntryBetweenPreviousKeys_Throws(string setting)
    {
        var act = () => new AuditChainKeySnapshot(
            Convert.ToBase64String(CurrentKey),
            string.Format(CultureInfo.InvariantCulture, setting, Convert.ToBase64String(PreviousKey), Convert.ToBase64String(OldestKey)));

        act.Should().Throw<InvalidOperationException>().WithMessage("*PreviousKey*empty entry*");
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void AuditChainKeySnapshot_NoPreviousKey_IsAllowed(string? setting)
        => new AuditChainKeySnapshot(Convert.ToBase64String(CurrentKey), setting).RetiredKeys.Should().BeEmpty();

    [UnitTest]
    public void AuditChainKeySnapshot_SinglePreviousKey_IsReadAsOneRetiredKey()
    {
        var snapshot = new AuditChainKeySnapshot(Convert.ToBase64String(CurrentKey), Convert.ToBase64String(PreviousKey));

        snapshot.RetiredKeys.Should().ContainSingle().Which.ToArray().Should().Equal(PreviousKey);
    }

    [UnitTest]
    public void AuditChainKeySnapshot_SeveralPreviousKeys_KeepsTheirOrder()
    {
        var snapshot = new AuditChainKeySnapshot(
            Convert.ToBase64String(CurrentKey), $"{Convert.ToBase64String(PreviousKey)}, {Convert.ToBase64String(OldestKey)}");

        snapshot.RetiredKeys.Select(static key => key.ToArray()).Should().SatisfyRespectively(
            newest => newest.Should().Equal(PreviousKey),
            oldest => oldest.Should().Equal(OldestKey));
    }

    [UnitTest]
    public void AuditChainKeySnapshot_OneOfSeveralPreviousKeysIsTooShort_Throws()
    {
        var act = () => new AuditChainKeySnapshot(
            Convert.ToBase64String(CurrentKey), $"{Convert.ToBase64String(PreviousKey)},{Convert.ToBase64String(new byte[8])}");

        act.Should().Throw<InvalidOperationException>().WithMessage("*PreviousKey*");
    }

    private static AuditIntegrityReport Walk(params (byte[] Key, int MinutesAfterRotation)[] rows)
        => Verify(Sign(rows), CurrentKey, PreviousKey, OldestKey);

    private static AuditIntegrityReport WalkWithHeadAt(int row, byte[] headKey, params (byte[] Key, int MinutesAfterRotation)[] rows)
    {
        var links = Sign(rows);
        var keys = new AuditChainKeySet(CurrentKey, [PreviousKey, OldestKey]);
        var anchor = AuditChainAnchor.Sign(headKey, new AuditChainHead(row + 1, links[row].AuditId, links[row].EntryHash!), RotatedAt);
        var context = new AuditChainVerificationContext { Anchor = anchor, AnchorKeyAge = keys.FindSigningKeyAge(anchor)!.Value };
        return Verify(links, keys, new AuditChainVerificationCursor(context));
    }

    private static AuditIntegrityReport Verify(AuditChainLink[] rows, byte[] currentKey, params byte[][] retiredKeys)
        => Verify(rows, new AuditChainKeySet(currentKey, [.. retiredKeys]), new AuditChainVerificationCursor());

    private static AuditIntegrityReport Verify(AuditChainLink[] rows, AuditChainKeySet keys, AuditChainVerificationCursor cursor)
    {
        foreach (var row in rows)
        {
            if (cursor.Observe(row, keys) is { } failure)
            {
                return failure;
            }
        }

        return cursor.Complete(keys);
    }

    private static AuditChainLink[] Sign(params (byte[] Key, int MinutesAfterRotation)[] rows)
    {
        var links = new AuditChainLink[rows.Length];
        string? previousHash = null;
        for (var index = 0; index < rows.Length; index++)
        {
            var entry = new AuditEntryHashInput
            {
                PreviousHash = previousHash,
                Timestamp = RotatedAt.AddMinutes(rows[index].MinutesAfterRotation),
                EventType = AuditEventType.Authentication,
                Actor = "user-1",
                ActorType = AuditActorType.UserId,
                ResourceType = "session",
                Action = "auth.token.issue",
                Outcome = AuditOutcome.Success,
                CorrelationId = $"corr-{index}",
                Details = "{}",
            };
            previousHash = AuditEntryHasher.ComputeEntryMac(rows[index].Key, entry);
            links[index] = new AuditChainLink
            {
                AuditId = index + 1,
                PreviousHash = entry.PreviousHash,
                EntryHash = previousHash,
                Timestamp = entry.Timestamp,
                EventType = entry.EventType,
                Actor = entry.Actor,
                ActorType = entry.ActorType,
                ResourceType = entry.ResourceType,
                Action = entry.Action,
                Outcome = entry.Outcome,
                CorrelationId = entry.CorrelationId,
                Details = entry.Details,
            };
        }

        return links;
    }

    private static byte[] KeyOf(byte value) => [.. Enumerable.Repeat(value, AuditChainKeyMaterial.MinimumLength)];
}
