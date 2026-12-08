// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin;

internal sealed record AdminSignInOutcome(string? ProviderKey, string? FailureReason)
{
    public bool Succeeded => FailureReason is null;

    public static AdminSignInOutcome Success(string providerKey) => new(providerKey, null);

    public static AdminSignInOutcome Failure(string? providerKey, string reason) => new(providerKey, reason);
}

// A browser sign-in finishes at the identity callback, which no route rule can classify (success is a redirect),
// so the callback records each attempt itself: who signed in, through which provider, and from where.
internal static class AdminSignInAudit
{
    private const string Action = "auth.login";
    private const string ResourceType = "session";
    private static readonly object SubjectItemKey = new();

    public static void RememberSubject(HttpContext context, IEnumerable<Claim> validatedClaims)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(validatedClaims);
        context.Items[SubjectItemKey] = validatedClaims
            .FirstOrDefault(static claim => claim.Type is "sub" or ClaimTypes.NameIdentifier)?.Value;
    }

    public static async Task RecordAsync(HttpContext context, AdminSignInOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(outcome);
        if (context.RequestServices.GetService<IAuditLog>() is not { } auditLog)
        {
            return;
        }

        try
        {
            await auditLog.RecordAsync(CreateEvent(context, outcome), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Sign-in completes even when the audit sink is unavailable; the sink reports its own faults.
        }
    }

    internal static AuditEvent CreateEvent(HttpContext context, AdminSignInOutcome outcome)
    {
        var subject = outcome.Succeeded && context.Items.TryGetValue(SubjectItemKey, out var stored)
            ? stored as string
            : null;
        var details = new JsonObject { ["provider"] = outcome.ProviderKey ?? "unknown" };
        AuditEvent.AddDetailIfPresent(details, AuditEvent.ActorSubjectDetail, subject);
        AuditEvent.AddDetailIfPresent(details, "reason", outcome.FailureReason);
        return new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.Authentication,
            Actor = string.IsNullOrWhiteSpace(subject) ? AuditEvent.AnonymousActor : subject,
            ActorType = string.IsNullOrWhiteSpace(subject) ? AuditActorType.Anonymous : AuditActorType.UserId,
            ResourceType = ResourceType,
            ResourceId = outcome.ProviderKey,
            Action = Action,
            Outcome = outcome.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            CorrelationId = AuditContextResolver.ResolveCorrelationId(context),
            RemoteIp = AuditContextResolver.ResolveRemoteIp(context),
            UserAgent = AuditContextResolver.ResolveUserAgent(context),
            Details = details.ToJsonString(),
        };
    }
}
