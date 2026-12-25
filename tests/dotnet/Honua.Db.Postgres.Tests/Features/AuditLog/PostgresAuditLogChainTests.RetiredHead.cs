// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.AuditLog;

public sealed partial class PostgresAuditLogChainTests
{
    private static readonly byte[] NewerKey = [.. Enumerable.Repeat((byte)0x5A, 32)];

    [IntegrationTest]
    public async Task Verify_PublishedHeadSignedWithARetiredKey_IsAcceptedOnlyWhileThatKeyIsOpen()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogChainTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var anchors = new InMemoryAnchorStore();
            var verifier = new PostgresAuditLogIntegrityVerifier(Provider(schema), schema, new AuditChainKeySet(NewerKey, ChainKey)) { AnchorStore = anchors };
            var rotatedAt = DateTimeOffset.UtcNow.AddHours(-3);

            await KeyedSink(schema).RecordAsync(Event("corr-old", "auth.success") with { Timestamp = rotatedAt.AddMinutes(-5) });
            await PublishHeadWithRetiredKeyAsync(verifier, anchors);
            await RecordWithNewerKeyAsync(schema, rotatedAt);
            await RecordWithNewerKeyAsync(schema, rotatedAt.AddHours(2));

            var beforeRotation = await verifier.VerifyAsync();
            beforeRotation.Verified.Should().BeTrue(beforeRotation.FailureReason);

            await PublishHeadWithRetiredKeyAsync(verifier, anchors);
            var afterOverlap = await verifier.VerifyAsync();
            afterOverlap.Verified.Should().BeFalse();
            afterOverlap.FailureReason.Should().Contain("published chain head");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private Task<string?> RecordWithNewerKeyAsync(string schema, DateTimeOffset at)
        => new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema, NewerKey)
            .RecordAsync(Event("corr-new", "auth.success") with { Timestamp = at });

    private static async Task PublishHeadWithRetiredKeyAsync(PostgresAuditLogIntegrityVerifier verifier, InMemoryAnchorStore anchors)
    {
        var report = await verifier.VerifyAsync();
        await anchors.WriteAsync(AuditChainAnchor.Sign(ChainKey, report.Head!, DateTimeOffset.UtcNow));
    }
}
