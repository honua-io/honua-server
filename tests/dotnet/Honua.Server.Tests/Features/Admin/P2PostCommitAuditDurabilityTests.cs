// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.EmbedGovernance.Abstractions;
using Honua.Core.Features.EmbedGovernance.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.EmbedGovernance;
using Honua.Server.Features.Admin.EmbedGovernance.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class P2PostCommitAuditDurabilityTests
{
    [UnitTest]
    public async Task FormPackageAudit_WhenRequestAborted_RecordsWithNonCanceledToken()
    {
        var (auditLog, captured) = CreateCapturingAuditLog();
        var context = CreateAbortedHttpContext();

        await FormPackageAudit.RecordAsync(auditLog, context, new FormPackageAuditEntry
        {
            Action = "forms.package.publish",
            FormId = "form-1",
            Outcome = AuditOutcome.Success,
            Details = "{}"
        });

        captured.Tokens.Should().ContainSingle()
            .Which.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task EmbedGovernanceCreateKey_WhenRequestAborted_AuditsWithNonCanceledToken()
    {
        var (auditLog, captured) = CreateCapturingAuditLog();
        var store = Substitute.For<IEmbedKeyStore>();
        store.CreateAsync(Arg.Any<string>(), Arg.Any<EmbedKeyScope>(), Arg.Any<DateTimeOffset?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new EmbedKeyCreateResult(CreateEmbedKeyRecord(), "embk_test"));

        var method = typeof(EmbedGovernanceEndpoints).GetMethod("HandleCreateKey", BindingFlags.Static | BindingFlags.NonPublic)!;
        var request = new CreateEmbedKeyRequest
        {
            Name = "embed-1",
            Scope = new EmbedKeyScopeDto { AllowedEmbedOrigins = ["https://app.example.com"] }
        };

        await (Task)method.Invoke(null, [request, store, auditLog, NullLogger<EmbedGovernanceEndpoints.EmbedGovernanceEndpointsLog>.Instance, CreateAbortedHttpContext()])!;

        captured.Tokens.Should().ContainSingle()
            .Which.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task EmbedPolicyDeny_WhenRequestAborted_AuditsWithNonCanceledToken()
    {
        var (auditLog, captured) = CreateCapturingAuditLog();
        var key = CreateEmbedKeyRecord();
        var store = Substitute.For<IEmbedKeyStore>();
        store.ValidateAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new EmbedKeyValidationResult(key));
        store.RecordRequestAsync(key.Id, key.Scope.RateLimitWindow, Arg.Any<CancellationToken>()).Returns(2);

        var analytics = Substitute.For<IEmbedAnalyticsStore>();
        var context = CreateAbortedHttpContext();
        context.Request.Headers["X-Honua-Embed-Key"] = "embk_test";
        // Disallowed origins are rejected before quota/audit writes; trigger a post-quota rate-limit denial instead.
        context.Request.Headers.Origin = "https://app.example.com";

        var method = typeof(EmbedPolicyEndpoints).GetMethod("HandlePolicy", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(null, [store, analytics, auditLog, NullLogger<EmbedPolicyEndpoints.EmbedPolicyEndpointsLog>.Instance, null, null, null, context])!;

        captured.Tokens.Should().ContainSingle()
            .Which.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task AlertOpsRedrive_WhenRequestAborted_AuditsWithNonCanceledToken()
    {
        var (auditLog, captured) = CreateCapturingAuditLog();
        var store = Substitute.For<IAlertDispatchStore>();
        store.RedriveDeadLettersAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1);
        var context = CreateAbortedHttpContext();

        var method = typeof(AlertOpsAdminEndpoints).GetMethod("HandleRedriveDeadLetters", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(null, [null, store, auditLog, TimeProvider.System, context, context.RequestAborted])!;

        captured.Tokens.Should().ContainSingle()
            .Which.IsCancellationRequested.Should().BeFalse();
    }

    [UnitTest]
    public async Task InvestigationCreate_WhenRequestAborted_AuditsWithNonCanceledToken()
    {
        var (auditLog, captured) = CreateCapturingAuditLog();
        var store = Substitute.For<IInvestigationStore>();
        store.CreateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new InvestigationRecord
            {
                InvestigationId = "inv-1",
                Title = "incident",
                Status = InvestigationStatus.Open,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "admin",
                UpdatedAt = DateTimeOffset.UtcNow
            });
        var context = CreateAbortedHttpContext();

        var method = typeof(InvestigationEndpoints).GetMethod("HandleCreate", BindingFlags.Static | BindingFlags.NonPublic)!;
        var body = new CreateInvestigationRequest { Title = "incident" };
        await (Task)method.Invoke(null, [body, store, auditLog, context, context.RequestAborted])!;

        captured.Tokens.Should().ContainSingle()
            .Which.IsCancellationRequested.Should().BeFalse();
    }

    private static (IAuditLog AuditLog, TokenCapture Captured) CreateCapturingAuditLog()
    {
        var capture = new TokenCapture();
        var auditLog = Substitute.For<IAuditLog>();
        auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capture.Tokens.Add(call.ArgAt<CancellationToken>(1));
                return Task.FromResult<string?>("audit-1");
            });
        return (auditLog, capture);
    }

    private static DefaultHttpContext CreateAbortedHttpContext()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "Test");
        return new DefaultHttpContext
        {
            RequestAborted = cts.Token,
            User = new ClaimsPrincipal(identity)
        };
    }

    private static EmbedKeyRecord CreateEmbedKeyRecord() => new()
    {
        Id = Guid.NewGuid(),
        Name = "embed-1",
        KeyPrefix = "embk_test",
        KeyHash = [1, 2, 3],
        Scope = new EmbedKeyScope { AllowedEmbedOrigins = ["https://app.example.com"], RateLimitRequestsPerWindow = 1 },
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        CreatedBy = "admin"
    };

    private sealed class TokenCapture
    {
        public List<CancellationToken> Tokens { get; } = [];
    }
}
