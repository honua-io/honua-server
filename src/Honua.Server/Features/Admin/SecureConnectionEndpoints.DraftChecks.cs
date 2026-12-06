// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

// Checks shared by the draft test and create: resolving a secret reference, applying the requested SSL
// mode to it and holding the result to the connection security policy before anything is probed or stored.
internal static partial class SecureConnectionEndpoints
{
    private const string SecurityPolicyRefusal = "The resolved connection string does not satisfy the connection security policy.";

    private sealed record DraftConnectionCheck(DataConnection Draft, string AuditAction, SecureConnectionGovernance Governance);

    private sealed record SecretResolution(string? ConnectionString, string? Refusal);

    private static DataConnection DraftConnection(CreateSecureConnectionRequest request, SslMode sslMode) => new()
    {
        Name = request.Name,
        Provider = request.Provider,
        Host = request.Host ?? DataConnection.SecretReferenceMetadataPlaceholder,
        Port = request.GetEffectivePort(),
        SslRequired = request.SslRequired,
        SslMode = sslMode,
        SecretRef = request.SecretReference,
    };

    private static async Task<SecretResolution> ResolveDraftSecretAsync(DraftConnectionCheck check, HttpContext context)
    {
        string resolved;
        try
        {
            resolved = await check.Governance.ResolveSecretReferenceAsync(check.Draft.SecretRef!, context.RequestAborted);
        }
        catch (RequestSecretReferenceException)
        {
            return new SecretResolution(null, $"SecretReference: {RequestSecretReferenceException.ClientSafeMessage}");
        }

        var validator = context.RequestServices.GetRequiredService<IResolvedConnectionStringValidator>();
        return new SecretResolution(validator.ApplyStoredSslMode(check.Draft, resolved), null);
    }

    // Create resolves and checks a secret reference as a draft test does, so a connection that cannot be used
    // is refused before it is stored rather than failing later when its tables are opened.
    private static async Task<string?> RefuseUnusableSecretReferenceAsync(DraftConnectionCheck check, HttpContext context)
    {
        var resolution = await ResolveDraftSecretAsync(check, context);
        return resolution.Refusal
            ?? await RefuseInsecureConnectionStringAsync(check, resolution.ConnectionString!, context);
    }

    // Returns the client-safe refusal, after auditing it, or null when the string may be used.
    private static async Task<string?> RefuseInsecureConnectionStringAsync(
        DraftConnectionCheck check, string connectionString, HttpContext context)
    {
        var validator = context.RequestServices.GetRequiredService<IResolvedConnectionStringValidator>();
        try
        {
            await validator.ValidateConnectionStringAsync(check.Draft, connectionString, context.RequestAborted).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await check.Governance.RecordAsync(
                context,
                check.AuditAction,
                AuditOutcome.Denied,
                resourceId: null,
                new SecureConnectionAuditDetails
                {
                    Name = check.Draft.Name,
                    Host = check.Draft.Host,
                    Port = check.Draft.Port,
                    Provider = check.Draft.Provider,
                    UsesSecretReference = !string.IsNullOrWhiteSpace(check.Draft.SecretRef),
                    Reason = SecurityPolicyRefusal
                },
                context.RequestAborted);
            return SecurityPolicyRefusal;
        }
    }

    private static ConnectionTestOutcome ToOutcome(ConnectionHealthStatus status)
        => status == ConnectionHealthStatus.Healthy
            ? ConnectionTestOutcome.Healthy
            : ConnectionTestOutcome.Failed(ConnectionFailureReason.Unknown);

    private static ConnectionTestResult ToTestResult(Guid connectionId, string connectionName, ConnectionTestOutcome outcome) => new()
    {
        ConnectionId = connectionId,
        ConnectionName = connectionName,
        IsHealthy = outcome.IsHealthy,
        TestedAt = DateTimeOffset.UtcNow,
        Message = outcome.FailureReason is { } reason
            ? ConnectionFailureDescriptions.Message(reason)
            : ConnectionFailureDescriptions.HealthyMessage,
        FailureCode = outcome.FailureReason is { } failure ? ConnectionFailureDescriptions.Code(failure) : null,
    };
}
