// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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

    private static AuditIntegrityReport Verify(AuditChainLink[] rows, byte[] currentKey, params byte[][] retiredKeys)
    {
        var keys = new AuditChainKeySet(currentKey, [.. retiredKeys]);
        var cursor = new AuditChainVerificationCursor();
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
