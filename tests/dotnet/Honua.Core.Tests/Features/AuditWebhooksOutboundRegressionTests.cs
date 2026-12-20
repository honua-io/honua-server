// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Reporting.Domain;
using Honua.Core.Features.Reporting.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features;

public sealed class AuditWebhooksOutboundRegressionTests
{
    [UnitTheory]
    [InlineData("localhost.")]
    [InlineData("LOCALHOST.")]
    [InlineData("sub.localhost.")]
    [InlineData("localhost..")]
    public void IsLocalhostHostName_TrailingDotLocalhost_ReturnsTrue(string host)
    {
        OutboundHttpUrlValidator.IsLocalhostHostName(host).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("https://localhost./hook")]
    [InlineData("https://sub.localhost./hook")]
    public async Task ValidateAsync_TrailingDotLocalhost_RejectsAsDisallowedAddress(string url)
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(
            url,
            static (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") }),
            CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.DisallowedAddress);
    }

    [UnitTheory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    public void HtmlRenderer_MapEmbedWithUnsafeScheme_OmitsHrefAttribute(string mapUri)
    {
        var renderer = new HtmlReportRenderer();
        var report = BuildReportWithMap(mapUri);

        var html = renderer.Render(report);

        html.Should().NotContain("href=");
        html.Should().Contain("Unsafe map");
    }

    [UnitTheory]
    [InlineData("https://example.test/map")]
    [InlineData("http://example.test/map")]
    [InlineData("/maps/123")]
    public void HtmlRenderer_MapEmbedWithSafeUri_EmitsHrefAttribute(string mapUri)
    {
        var renderer = new HtmlReportRenderer();
        var report = BuildReportWithMap(mapUri);

        var html = renderer.Render(report);

        html.Should().Contain($"href=\"{mapUri}\"");
    }

    [UnitTest]
    public async Task AuditExportDispatcher_SinkThrowsException_DoesNotLeakExceptionMessage()
    {
        const string secretMessage = "postgres://admin:supersecret@internal-db:5432/honua";
        var deadLetters = new InMemoryAuditDeadLetterStore();
        var dispatcher = new AuditExportDispatcher(
            new AuditExportDispatcherOptions { MaxRetries = 0, BaseDelay = TimeSpan.FromMilliseconds(1) },
            deadLetters,
            NullLogger<AuditExportDispatcher>.Instance);
        var sink = new ThrowingAuditSink(new InvalidOperationException(secretMessage));
        var events = new[] { SampleAuditEvent() };

        var result = await dispatcher.DispatchAsync(sink, events, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().NotContain("supersecret");
        result.Error.Should().NotContain("internal-db");
        var stored = await deadLetters.ListAsync(CancellationToken.None);
        stored.Should().ContainSingle();
        stored[0].Error.Should().NotContain("supersecret");
    }

    [UnitTest]
    public void AuditChainVerificationCursor_ValidAndAlteredKeyedMac_VerifiesCorrectly()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var ts = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);
        var mac = AuditEntryHasher.ComputeEntryMac(
            key,
            previousHash: null,
            ts,
            AuditEventType.AdminAction,
            "admin",
            AuditActorType.UserId,
            "alert_rule",
            "1",
            "alert_rule.create",
            AuditOutcome.Success,
            "corr-1",
            "127.0.0.1",
            "tests",
            "{}");
        var link = CreateAuditLink(ts, mac);

        var okCursor = new AuditChainVerificationCursor();
        okCursor.Observe(in link, key).Should().BeNull();
        okCursor.Complete(key).Verified.Should().BeTrue();

        var badLink = link with { EntryHash = mac[..^1] + (mac[^1] == '0' ? '1' : '0') };
        var badCursor = new AuditChainVerificationCursor();
        badCursor.Observe(in badLink, key).Should().NotBeNull();
    }

    private static AuditChainLink CreateAuditLink(DateTimeOffset ts, string entryHash) => new()
    {
        AuditId = 1,
        Timestamp = ts,
        EventType = AuditEventType.AdminAction,
        Actor = "admin",
        ActorType = AuditActorType.UserId,
        ResourceType = "alert_rule",
        ResourceId = "1",
        Action = "alert_rule.create",
        Outcome = AuditOutcome.Success,
        CorrelationId = "corr-1",
        RemoteIp = "127.0.0.1",
        UserAgent = "tests",
        Details = "{}",
        ActorAgent = null,
        PreviousHash = null,
        EntryHash = entryHash
    };

    private static AnalysisReport BuildReportWithMap(string mapUri) => new()
    {
        ReportId = "rpt-1",
        ReportContractVersion = ReportingConstants.ContractVersionV1,
        JobId = "job-1",
        ResultPackageId = "pkg-1",
        TemplateId = "tpl-1",
        TemplateVersion = "1",
        ProcessId = "proc-1",
        ProcessFamily = "analytics",
        Summary = new ResultSummary { Title = "Map report" },
        Sections = [new MapEmbedSection { Caption = "Unsafe map", MapUri = mapUri }],
        NarrativeMode = NarrativeMode.Deterministic,
        Provenance = new ProvenanceRecord
        {
            Sources = [],
            ProcessDefinitions = ["proc-1"]
        },
        GeneratedAt = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero),
    };

    private static AuditEvent SampleAuditEvent() => new()
    {
        Timestamp = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero),
        EventType = AuditEventType.AdminAction,
        Actor = "admin",
        ActorType = AuditActorType.UserId,
        ResourceType = "layer",
        ResourceId = "roads",
        Action = "layer.update",
        Outcome = AuditOutcome.Success,
        CorrelationId = "corr-1",
    };

    private sealed class ThrowingAuditSink(Exception exception) : IAuditSink
    {
        public string SinkType => "throwing";

        public string? Region => null;

        public Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
            => throw exception;
    }
}
