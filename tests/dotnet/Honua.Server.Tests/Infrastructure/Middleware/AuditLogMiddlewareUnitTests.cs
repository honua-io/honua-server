// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Middleware;

public sealed class AuditLogMiddlewareUnitTests
{
    private readonly CapturingAuditLog _audit = new();

    [Fact]
    public async Task GovernedRequest_AuditDetailsRetainCanonicalLineageVerbatim()
    {
        var context = BuildContext(
            "DELETE",
            "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);
        context.Request.Headers["X-Honua-Operation-Instance-Id"] = "opinst-exact";
        context.Request.Headers["X-Honua-Audit-Id"] = "audit-exact";
        context.Request.Headers["X-Honua-Proposal-Id"] = "proposal-exact";

        await InvokeAsync(context, StatusCodes.Status200OK);

        var audit = _audit.Events.Should().ContainSingle().Subject;
        using var details = JsonDocument.Parse(audit.Details!);
        details.RootElement.GetProperty("operationInstanceId").GetString().Should().Be("opinst-exact");
        details.RootElement.GetProperty("acceptedAuditId").GetString().Should().Be("audit-exact");
        details.RootElement.GetProperty("proposalId").GetString().Should().Be("proposal-exact");
    }

    [Fact]
    public async Task FailedLogin_OnAnyRoute_EmitsAuthFailure()
    {
        var context = BuildContext(
            method: "GET",
            routePattern: "/api/v1/admin/config",
            authenticated: false);

        await InvokeAsync(context, finalStatus: StatusCodes.Status401Unauthorized);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.EventType.Should().Be(AuditEventType.Authentication);
        evt.Action.Should().Be("auth.failure");
        evt.Outcome.Should().Be(AuditOutcome.Failure);
        evt.ActorType.Should().Be(AuditActorType.Anonymous);
    }

    [Fact]
    public async Task PermissionDenied_OnAnyRoute_EmitsAuthorizationDenied()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        // The admin-action descriptor matches the route, but the 403 outcome wins.
        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Outcome.Should().Be(AuditOutcome.Denied);
        evt.ActorType.Should().Be(AuditActorType.UserId);
    }

    [Fact]
    public async Task PermissionDenied_WhenEndpointAlreadyAudited_EmitsNothing()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v1/admin/roles/{id}",
            authenticated: true);
        AuditContextResolver.MarkAuthorizationFailureAudited(context);

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        _audit.Events.Should().BeEmpty(
            "an endpoint-specific authorization event supersedes the generic auth.denied event");
    }

    [UnitTest]
    public async Task AnonymousRequest_WhenAuthorizationAlreadyRecordedTheAuthenticationFailure_EmitsNothing()
    {
        var context = BuildContext(
            method: "GET",
            routePattern: "/api/v{version:apiVersion}/admin/services",
            authenticated: false);
        AuditContextResolver.MarkAuthorizationFailureAudited(context);
        AuditContextResolver.MarkAuthenticationFailureAudited(context);

        await InvokeAsync(context, finalStatus: StatusCodes.Status401Unauthorized);

        _audit.Events.Should().BeEmpty("the authorization result handler already wrote the auth.failure row");
    }

    [Fact]
    public async Task EndpointAuthorizationMarker_WhenFinalStatusIsUnauthorized_DoesNotSuppressAuthenticationFailure()
    {
        var context = BuildContext(
            method: "GET",
            routePattern: "/healthz/live",
            authenticated: false);
        AuditContextResolver.MarkAuthorizationFailureAudited(context);

        await InvokeAsync(context, finalStatus: StatusCodes.Status401Unauthorized);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be("auth.failure");
        evt.EventType.Should().Be(AuditEventType.Authentication);
    }

    [Fact]
    public async Task EndpointAuthorizationMarker_WhenFinalStatusSucceeds_DoesNotSuppressMatrixEvent()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);
        AuditContextResolver.MarkAuthorizationFailureAudited(context);

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be("admin.delete");
        evt.Outcome.Should().Be(AuditOutcome.Success);
    }

    [Theory]
    [InlineData(ClaimTypes.NameIdentifier)]
    [InlineData("sub")]
    public async Task PermissionDenied_SubjectOnlyOidcPrincipal_UsesStableUserActor(string subjectClaimType)
    {
        const string subject = "oidc-subject-123";
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v1/admin/roles/{id}",
            authenticated: false);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(subjectClaimType, subject)],
            authenticationType: "Oidc"));

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Actor.Should().Be(subject);
        evt.ActorType.Should().Be(AuditActorType.UserId);
    }

    [Fact]
    public async Task PermissionDenied_ApiKeyIdOnlyPrincipal_UsesStableApiKeyActor()
    {
        const string apiKeyId = "api-key-id-123";
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v1/admin/roles/{id}",
            authenticated: false);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("api_key_id", apiKeyId)],
            authenticationType: "ApiKey"));

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Actor.Should().Be(apiKeyId);
        evt.ActorType.Should().Be(AuditActorType.ApiKey);
    }

    [Fact]
    public async Task PermissionDenied_StampedCanonicalActor_UsesIssuerQualifiedIdentity()
    {
        const string canonicalActor = "bearer:subject:https%3A%2F%2Fissuer.example:shared-subject";
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v1/admin/roles/{id}",
            authenticated: false);
        var stampedActor = new Claim("honua:canonical_actor", canonicalActor);
        stampedActor.Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "shared-subject"),
            stampedActor,
        ], authenticationType: "Bearer"));

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Actor.Should().Be(canonicalActor);
        evt.ActorType.Should().Be(AuditActorType.UserId);
    }

    [Fact]
    public async Task PermissionDenied_UnstampedCanonicalActor_IsIgnored()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v1/admin/roles/{id}",
            authenticated: false);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "validated-subject"),
            new Claim("honua:canonical_actor", "forged-actor"),
        ], authenticationType: "Bearer"));

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Actor.Should().Be("validated-subject");
        evt.ActorType.Should().Be(AuditActorType.UserId);
    }

    [Fact]
    public async Task SuccessfulLogin_OnTokenRoute_EmitsAuthLoginSuccess()
    {
        var context = BuildContext(
            method: "POST",
            routePattern: "/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token",
            authenticated: true);

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.EventType.Should().Be(AuditEventType.Authentication);
        evt.Action.Should().Be("auth.login");
        evt.Outcome.Should().Be(AuditOutcome.Success);
    }

    [Fact]
    public async Task FailedLogin_OnTokenRoute_EmitsAuthLoginFailure()
    {
        var context = BuildContext(
            method: "POST",
            routePattern: "/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token",
            authenticated: false);

        await InvokeAsync(context, finalStatus: StatusCodes.Status401Unauthorized);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be("auth.login");
        evt.Outcome.Should().Be(AuditOutcome.Failure);
    }

    [Fact]
    public async Task NonAuditedRoute_Success_EmitsNothing()
    {
        var context = BuildContext(
            method: "GET",
            routePattern: "/healthz/live",
            authenticated: false);

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        _audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task AdminWrite_FinishedAfterTheClientHasGone_IsStillRecorded()
    {
        var context = BuildContext("POST", "/api/v{version:apiVersion}/admin/services", authenticated: true);
        context.RequestAborted = new CancellationToken(canceled: true);

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        _audit.Events.Should().ContainSingle().Which.Outcome.Should().Be(AuditOutcome.Success);
    }

    [UnitTest]
    public async Task SuccessfulRead_WithReadAuditOn_RecordsAuthenticatedCallerOnly()
    {
        var signedIn = EnableReadAuditing(BuildContext("GET", "/ogc/features/collections/{id}/items", authenticated: true));
        var anonymous = EnableReadAuditing(BuildContext("GET", "/ogc/features/collections/{id}/items", authenticated: false));
        signedIn.Request.QueryString = new QueryString("?token=not-recorded");

        await InvokeAsync(signedIn, finalStatus: StatusCodes.Status200OK);
        await InvokeAsync(anonymous, finalStatus: StatusCodes.Status200OK);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.EventType.Should().Be(AuditEventType.DataExport);
        evt.Action.Should().Be("data.read");
        evt.Outcome.Should().Be(AuditOutcome.Success);
        evt.Actor.Should().Be("operator@example.com");
        evt.ResourceId.Should().Be("/ogc/features/collections/id/items");
        (evt.Details ?? string.Empty).Should().NotContain("not-recorded");
    }

    [UnitTest]
    public async Task ReadAudit_OffByDefault_AndNeverAppliesToWritesOrFailedReads()
    {
        var defaultPolicy = BuildContext("GET", "/ogc/features/collections/{id}/items", authenticated: true);
        var unmatchedWrite = EnableReadAuditing(BuildContext("POST", "/ogc/features/collections/{id}/items", authenticated: true));
        var missingRead = EnableReadAuditing(BuildContext("GET", "/ogc/features/collections/{id}/items", authenticated: true));

        await InvokeAsync(defaultPolicy, finalStatus: StatusCodes.Status200OK);
        await InvokeAsync(unmatchedWrite, finalStatus: StatusCodes.Status201Created);
        await InvokeAsync(missingRead, finalStatus: StatusCodes.Status404NotFound);

        _audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ReadAudit_WithPolicySectionAbsent_RecordsNothing()
    {
        var context = BuildContext("GET", "/ogc/features/collections/{id}/items", authenticated: true);
        var services = new ServiceCollection();
        services.AddSingleton<IAuditLog>(_audit);
        services.AddHonuaAuditPolicy(new ConfigurationBuilder().Build());
        context.RequestServices = services.BuildServiceProvider();

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        _audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ReadAudit_HeadRequestOnCredentialRoute_RecordsPathWithoutTheCredential()
    {
        var context = EnableReadAuditing(BuildContext("HEAD", "/api/v1/attachments/downloads/{token}", authenticated: true));
        context.Request.Path = "/api/v1/attachments/downloads/live-download-credential";
        context.Request.RouteValues["token"] = "live-download-credential";

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be("data.read");
        evt.ResourceId.Should().Be("/api/v1/attachments/downloads/{token}");
    }

    [UnitTest]
    public async Task Denial_OnCredentialRoute_RecordsPathWithoutTheCredential()
    {
        var context = BuildContext("GET", "/api/v1/console/share/link/{token}", authenticated: true);
        context.Request.Path = "/api/v1/console/share/link/live-share-credential";
        context.Request.RouteValues["token"] = "live-share-credential";

        await InvokeAsync(context, finalStatus: StatusCodes.Status403Forbidden);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be(HttpAuditEventFactory.AuthDeniedAction);
        evt.ResourceId.Should().Be("/api/v1/console/share/link/{token}");
    }

    [Fact]
    public async Task AuditedRoute_WhenPipelineThrows_RecordsFailureAndRethrows()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);
        var fault = new InvalidOperationException("operation failed");

        var thrown = await InvokeThrowingAsync(context, fault);

        thrown.Should().BeSameAs(fault, "the global exception handler must still shape the response");
        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.EventType.Should().Be(AuditEventType.AdminAction);
        evt.Action.Should().Be("admin.delete");
        evt.Outcome.Should().Be(AuditOutcome.Failure);
        using var details = JsonDocument.Parse(evt.Details);
        details.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(503)]
    [Trait("Tier", "Fast")]
    public async Task AuditedRoute_WhenMappedExceptionIsThrown_RecordsItsEffectiveStatus(int status)
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);
        Exception fault = status == 400
            ? new ArgumentException("invalid request")
            : new ServiceUnavailableException("temporarily unavailable");

        var thrown = await InvokeThrowingAsync(context, fault);

        thrown.Should().BeSameAs(fault);
        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Outcome.Should().Be(AuditOutcome.Failure);
        using var details = JsonDocument.Parse(evt.Details);
        details.RootElement.GetProperty("status").GetInt32().Should().Be(status);
    }

    [Fact]
    public async Task UnauditedRoute_WhenPipelineThrows_RecordsNothingAndRethrows()
    {
        var context = BuildContext(
            method: "GET",
            routePattern: "/healthz/live",
            authenticated: false);
        var fault = new InvalidOperationException("operation failed");

        var thrown = await InvokeThrowingAsync(context, fault);

        thrown.Should().BeSameAs(fault);
        _audit.Events.Should().BeEmpty(
            "routes outside the coverage matrix must not let unauthenticated traffic drive audit volume");
    }

    [Fact]
    public async Task AuditedRoute_WhenCallerDisconnects_RecordsNothing()
    {
        var context = BuildContext(
            method: "DELETE",
            routePattern: "/api/v{version:apiVersion}/admin/roles/{id}",
            authenticated: true);
        using var aborted = new CancellationTokenSource();
        context.RequestAborted = aborted.Token;
        await aborted.CancelAsync();

        var thrown = await InvokeThrowingAsync(context, new OperationCanceledException(aborted.Token));

        thrown.Should().BeOfType<OperationCanceledException>();
        _audit.Events.Should().BeEmpty("a caller that hung up is not an operation failure");
    }

    [UnitTheory]
    [InlineData("admin.import.upload", "import.started", "import")]
    [InlineData("admin.import.upload-object", "import.started", "import")]
    [InlineData("admin.connections.create", "connections.create", "connections")]
    public async Task CatalogAdminWrite_IsAuditedUnderItsOperationName(string operationId, string action, string resourceType)
    {
        var context = WithOperation(
            BuildContext("POST", "/api/v{version:apiVersion}/admin/import/upload", authenticated: true), operationId);

        await InvokeAsync(context, StatusCodes.Status200OK);

        var evt = _audit.Events.Should().ContainSingle().Subject;
        evt.Action.Should().Be(action);
        evt.ResourceType.Should().Be(resourceType);
    }

    [UnitTest]
    public async Task OidcAdminWrite_DetailsNameThePersonAndTheirSubjectAsIssued()
    {
        var context = BuildContext("POST", "/api/v{version:apiVersion}/admin/import/upload", authenticated: false);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "auth0|65f0c1"), new Claim("iss", "https://login.example.org/"), new Claim("name", "Leilani Kahale")],
            authenticationType: "Oidc"));

        await InvokeAsync(context, StatusCodes.Status200OK);

        using var details = JsonDocument.Parse(_audit.Events.Should().ContainSingle().Subject.Details);
        details.RootElement.GetProperty("actorName").GetString().Should().Be("Leilani Kahale");
        details.RootElement.GetProperty("actorSubject").GetString().Should().Be("auth0|65f0c1");
    }

    [UnitTest]
    public async Task GenericAdminWrite_WhenHandlerRecordedItsOwnEvent_EmitsOnlyTheHandlerEvent()
    {
        var context = WithRequestTracking(
            BuildContext("DELETE", "/api/v{version:apiVersion}/admin/services/{serviceName}", authenticated: true));

        await InvokeRecordingAsync(context, HandlerEvent("service.delete", AuditEventType.DataDelete));

        _audit.Events.Should().ContainSingle().Which.Action.Should().Be("service.delete");
    }

    [UnitTest]
    public async Task CatalogAdminWrite_WhenHandlerRecordedItsOwnEvent_EmitsOnlyTheHandlerEvent()
    {
        var context = WithOperation(
            WithRequestTracking(BuildContext(
                "DELETE", "/api/v{version:apiVersion}/admin/connections/{id}/tables/{schema}/{table}", authenticated: true)),
            "admin.connections.tables.delete");

        await InvokeRecordingAsync(context, HandlerEvent("table.delete", AuditEventType.DataDelete));

        _audit.Events.Should().ContainSingle().Which.Action.Should().Be("table.delete");
    }

    [UnitTest]
    public async Task CatalogAdminWrite_WhenHandlerRecordedNothing_EmitsTheOperationRow()
    {
        var context = WithOperation(
            WithRequestTracking(BuildContext(
                "DELETE", "/api/v{version:apiVersion}/admin/connections/{id}/tables/{schema}/{table}", authenticated: true)),
            "admin.connections.tables.delete");

        await InvokeAsync(context, finalStatus: StatusCodes.Status200OK);

        _audit.Events.Should().ContainSingle().Which.Action.Should().Be("connections.tables.delete");
    }

    [UnitTest]
    public async Task GenericAdminWrite_WhenHandlerRecordedOnlyAnAuthorizationDecision_StillEmitsTheAdminRow()
    {
        var context = WithRequestTracking(
            BuildContext("DELETE", "/api/v{version:apiVersion}/admin/roles/{id}", authenticated: true));

        await InvokeRecordingAsync(context, HandlerEvent("roles.elevated", AuditEventType.Authorization));

        _audit.Events.Select(static evt => evt.Action).Should().Equal("roles.elevated", "admin.delete");
    }

    [UnitTest]
    public async Task RequestTracking_WhenTheHandlerEventIsNotWritten_LeavesTheRequestUncovered()
    {
        var records = new RequestAuditRecords();
        var auditLog = new RequestTrackingAuditLog(new UnwrittenAuditLog(), records);

        await auditLog.RecordAsync(HandlerEvent("service.delete", AuditEventType.AdminAction));

        records.HasResourceEvent.Should().BeFalse();
    }

    [UnitTest]
    public async Task NamedWrite_WhenHandlerRecordedItsOwnEvent_StillEmitsTheNamedRow()
    {
        var context = WithOperation(
            WithRequestTracking(BuildContext("POST", "/api/v{version:apiVersion}/admin/import/upload", authenticated: true)),
            "admin.import.upload");

        await InvokeRecordingAsync(context, HandlerEvent("import.completed", AuditEventType.AdminAction));

        _audit.Events.Select(static evt => evt.Action).Should().Equal("import.completed", "import.started");
    }

    [UnitTest]
    public async Task AuditedWrite_IsStampedWhenRequestedNotWhenTheResponseEnds()
    {
        var context = WithOperation(
            BuildContext("POST", "/api/v{version:apiVersion}/admin/import/upload", authenticated: true),
            "admin.import.upload");

        await InvokeRecordingAsync(context, HandlerEvent("import.completed", AuditEventType.AdminAction));

        var started = _audit.Events.Single(static evt => evt.Action == "import.started");
        var completed = _audit.Events.Single(static evt => evt.Action == "import.completed");
        started.Timestamp.Should().BeOnOrBefore(completed.Timestamp);
    }

    private static AuditEvent HandlerEvent(string action, AuditEventType eventType) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = eventType,
        Actor = "operator@example.com",
        ActorType = AuditActorType.UserId,
        ResourceType = "test",
        Action = action,
        Outcome = AuditOutcome.Success,
        CorrelationId = "corr",
    };

    private DefaultHttpContext WithRequestTracking(DefaultHttpContext context)
    {
        var services = new ServiceCollection();
        services.AddScoped<RequestAuditRecords>();
        services.AddScoped<IAuditLog>(sp => new RequestTrackingAuditLog(_audit, sp.GetRequiredService<RequestAuditRecords>()));
        context.RequestServices = services.BuildServiceProvider();
        return context;
    }

    private static async Task InvokeRecordingAsync(HttpContext context, AuditEvent handlerEvent)
    {
        var middleware = new AuditLogMiddleware(
            next: async ctx =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5));
                await ctx.RequestServices.GetRequiredService<IAuditLog>()
                    .RecordAsync(handlerEvent with { Timestamp = DateTimeOffset.UtcNow });
                ctx.Response.StatusCode = StatusCodes.Status200OK;
            },
            actionResolver: new DefaultAuditActionResolver());

        await middleware.InvokeAsync(context);
    }

    private static DefaultHttpContext WithOperation(DefaultHttpContext context, string operationId)
    {
        var operation = Substitute.For<IAdminHttpOperationDefinition>();
        operation.OperationId.Returns(operationId);
        var routed = (RouteEndpoint)context.GetEndpoint()!;
        context.SetEndpoint(new RouteEndpoint(
            routed.RequestDelegate!, routed.RoutePattern, routed.Order, new EndpointMetadataCollection(operation), routed.DisplayName));
        return context;
    }

    private static async Task<Exception> InvokeThrowingAsync(HttpContext context, Exception fault)
    {
        var middleware = new AuditLogMiddleware(
            next: _ => Task.FromException(fault),
            actionResolver: new DefaultAuditActionResolver());

        return await Assert.ThrowsAnyAsync<Exception>(() => middleware.InvokeAsync(context));
    }

    [UnitTest]
    public async Task RefusalReportedInTheBody_IsRecordedAsAFailureWithItsOwnStatus()
    {
        var context = BuildContext("POST", "/sharing/rest/generateToken", authenticated: false);
        var middleware = new AuditLogMiddleware(
            next: static ctx => StandardErrorResponseFormatter.WriteErrorAsync(
                ctx, new StandardErrorResponse(StatusCodes.Status412PreconditionFailed, "Precondition Failed", "Synthetic refusal")),
            actionResolver: new DefaultAuditActionResolver());

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var audit = _audit.Events.Should().ContainSingle().Subject;
        audit.Outcome.Should().Be(AuditOutcome.Failure);
        using var details = JsonDocument.Parse(audit.Details!);
        details.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status412PreconditionFailed);
    }

    private async Task InvokeAsync(HttpContext context, int finalStatus)
    {
        var middleware = new AuditLogMiddleware(
            next: ctx =>
            {
                ctx.Response.StatusCode = finalStatus;
                return Task.CompletedTask;
            },
            actionResolver: new DefaultAuditActionResolver());

        await middleware.InvokeAsync(context);
    }

    private DefaultHttpContext BuildContext(string method, string routePattern, bool authenticated)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditLog>(_audit);
        services.AddLogging();

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };
        context.Request.Method = method;
        context.Request.Path = "/" + routePattern.TrimStart('/').Replace("{", string.Empty, StringComparison.Ordinal).Replace("}", string.Empty, StringComparison.Ordinal);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;

        if (authenticated)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.Name, "operator@example.com") },
                authenticationType: "Test"));
        }

        var endpoint = new RouteEndpoint(
            requestDelegate: _ => Task.CompletedTask,
            routePattern: RoutePatternFactory.Parse(routePattern),
            order: 0,
            metadata: new EndpointMetadataCollection(),
            displayName: routePattern);
        context.SetEndpoint(endpoint);

        return context;
    }

    private DefaultHttpContext EnableReadAuditing(DefaultHttpContext context)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditLog>(_audit);
        services.AddOptions<AuditPolicyOptions>().Configure(static policy => policy.RecordSuccessfulReads = true);
        context.RequestServices = services.BuildServiceProvider();
        return context;
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = new();

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Events.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }

    private sealed class UnwrittenAuditLog : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }
}
