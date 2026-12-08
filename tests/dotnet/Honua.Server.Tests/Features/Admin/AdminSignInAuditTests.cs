// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminSignInAuditTests
{
    private readonly CapturingAuditLog _audit = new();

    [UnitTest]
    public async Task RecordAsync_SuccessfulCallback_RecordsSubjectProviderAndSource()
    {
        var context = CallbackContext();
        AdminSignInAudit.RememberSubject(context, [new Claim("sub", "auth0|65f0c1"), new Claim("name", "Leilani Kahale")]);

        await AdminSignInAudit.RecordAsync(context, AdminSignInOutcome.Success("oidc"));

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.EventType.Should().Be(AuditEventType.Authentication);
        evt.Action.Should().Be("auth.login");
        evt.Outcome.Should().Be(AuditOutcome.Success);
        evt.Actor.Should().Be("auth0|65f0c1");
        evt.ActorType.Should().Be(AuditActorType.UserId);
        evt.ResourceId.Should().Be("oidc");
        evt.RemoteIp.Should().Be("203.0.113.7");
        evt.UserAgent.Should().Be("Browser/1.0");
        using var details = JsonDocument.Parse(evt.Details);
        details.RootElement.GetProperty("actorSubject").GetString().Should().Be("auth0|65f0c1");
        details.RootElement.GetProperty("provider").GetString().Should().Be("oidc");
    }

    [UnitTest]
    public async Task RecordAsync_FailedCallback_RecordsAnonymousFailureWithReasonAndSource()
    {
        var context = CallbackContext();

        await AdminSignInAudit.RecordAsync(context, AdminSignInOutcome.Failure("oidc", "The identity provider returned access_denied."));

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Outcome.Should().Be(AuditOutcome.Failure);
        evt.Actor.Should().Be(AuditEvent.AnonymousActor);
        evt.ActorType.Should().Be(AuditActorType.Anonymous);
        evt.RemoteIp.Should().Be("203.0.113.7");
        using var details = JsonDocument.Parse(evt.Details);
        details.RootElement.GetProperty("reason").GetString().Should().Be("The identity provider returned access_denied.");
    }

    [UnitTest]
    public async Task RecordAsync_WhenTheSinkFails_DoesNotFailTheSignIn()
    {
        var context = CallbackContext(new ThrowingAuditLog());

        var record = () => AdminSignInAudit.RecordAsync(context, AdminSignInOutcome.Success("oidc"));

        await record.Should().NotThrowAsync();
    }

    private DefaultHttpContext CallbackContext(IAuditLog? auditLog = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditLog>(auditLog ?? _audit);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        context.Request.Headers.UserAgent = "Browser/1.0";
        return context;
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }

    private sealed class ThrowingAuditLog : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("sink unavailable");
    }
}
