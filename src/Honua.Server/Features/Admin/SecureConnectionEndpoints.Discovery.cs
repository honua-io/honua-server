// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static partial class SecureConnectionEndpoints
{
    private sealed record DiscoveryTarget
    {
        public required string Provider { get; init; }

        public required string Host { get; init; }

        public required int Port { get; init; }

        public required bool UsesSecretReference { get; init; }

        public required bool SslRequired { get; init; }

        public required string ConnectionString { get; init; }
    }

    private sealed record DiscoveryRequestValidation
    {
        public string? Provider { get; init; }

        public SslMode SslMode { get; init; }

        public IResult? Failure { get; init; }
    }

    private sealed record DiscoveryTargetRequest
    {
        public required DiscoverDatabasesRequest Request { get; init; }

        public required string Provider { get; init; }

        public required SslMode SslMode { get; init; }
    }

    private sealed record DiscoveryResolution
    {
        public DiscoveryTarget? Target { get; init; }

        public IResult? Failure { get; init; }
    }

    private sealed record DiscoveryAuditRecord
    {
        public required string Host { get; init; }

        public required int Port { get; init; }

        public required string Provider { get; init; }

        public required bool UsesSecretReference { get; init; }

        public required AuditOutcome Outcome { get; init; }

        public string? Reason { get; init; }
    }

    private sealed record UpdatedConnectionCredentials
    {
        public byte[]? EncryptedConnection { get; init; }

        public int EncryptionKeyVersion { get; init; }

        public string? SecretRef { get; init; }

        public string? SecretType { get; init; }

        public string? ValidationError { get; init; }
    }

    private sealed record ConnectionCredentialUpdateInput
    {
        public required DataConnection Existing { get; init; }

        public required UpdateSecureConnectionRequest Request { get; init; }

        public required string Host { get; init; }

        public required int Port { get; init; }

        public required string DatabaseName { get; init; }

        public required string Username { get; init; }

        public required SslMode SslMode { get; init; }
    }

    private static async Task<IResult> HandleDiscoverDatabases(
        DiscoverDatabasesRequest request,
        HttpContext context)
    {
        var validation = ValidateDiscoveryRequest(request);
        if (validation.Failure is not null)
        {
            return validation.Failure;
        }

        var discoveryService = context.RequestServices.GetService<IPostgresDatabaseDiscoveryService>();
        if (discoveryService is null)
        {
            return TypedResults.Problem(
                title: "Database discovery unavailable",
                detail: "PostgreSQL database discovery is not configured on this server.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        var targetRequest = new DiscoveryTargetRequest
        {
            Request = request,
            Provider = validation.Provider!,
            SslMode = validation.SslMode,
        };
        var resolution = await ResolveDiscoveryTargetAsync(targetRequest, context).ConfigureAwait(false);
        if (resolution.Failure is not null)
        {
            return resolution.Failure;
        }

        var policyFailure = await ValidateResolvedDiscoveryConnectionAsync(resolution.Target!, context)
            .ConfigureAwait(false);
        if (policyFailure is not null)
        {
            return policyFailure;
        }

        return await ExecuteDiscoveryAsync(resolution.Target!, discoveryService, context).ConfigureAwait(false);
    }

    private static DiscoveryRequestValidation ValidateDiscoveryRequest(DiscoverDatabasesRequest request)
    {
        var provider = DataProviderNames.Normalize(request.Provider);
        if (!string.Equals(provider, DataProviderNames.Postgis, StringComparison.OrdinalIgnoreCase))
        {
            return new DiscoveryRequestValidation
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"Database discovery is currently supported for PostgreSQL/PostGIS connections, not '{provider}'."))
            };
        }

        if (!Enum.TryParse<SslMode>(request.SslMode, true, out var parsedSslMode))
        {
            return new DiscoveryRequestValidation
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid SSL mode"))
            };
        }

        if (!DataConnection.IsSslModeCompatibleWithRequirement(request.SslRequired, parsedSslMode))
        {
            return new DiscoveryRequestValidation
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "SSL mode must require encrypted transport when SSL is required"))
            };
        }

        return new DiscoveryRequestValidation { Provider = provider, SslMode = parsedSslMode };
    }

    private static Task<DiscoveryResolution> ResolveDiscoveryTargetAsync(
        DiscoveryTargetRequest input,
        HttpContext context)
    {
        var port = input.Request.Port ?? 5432;
        return string.IsNullOrWhiteSpace(input.Request.SecretReference)
            ? ResolveDirectDiscoveryTargetAsync(input, port, context)
            : ResolveSecretDiscoveryTargetAsync(input, port, context);
    }

    private static async Task<DiscoveryResolution> ResolveSecretDiscoveryTargetAsync(
        DiscoveryTargetRequest input,
        int port,
        HttpContext context)
    {
        var secretResolver = context.RequestServices.GetService<IRequestSecretReferenceResolver>();
        if (secretResolver is null)
        {
            return new DiscoveryResolution
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "Secret reference resolution is not configured on this server."))
            };
        }

        string connectionString;
        try
        {
            connectionString = await secretResolver
                .ResolveAsync(input.Request.SecretReference!.Trim(), context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return new DiscoveryResolution
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure("Failed to resolve secret reference."))
            };
        }

        var host = string.IsNullOrWhiteSpace(input.Request.Host)
            ? DataConnection.SecretReferenceMetadataPlaceholder
            : input.Request.Host.Trim();
        return new DiscoveryResolution
        {
            Target = new DiscoveryTarget
            {
                Provider = input.Provider,
                Host = host,
                Port = port,
                UsesSecretReference = true,
                SslRequired = input.Request.SslRequired,
                ConnectionString = connectionString,
            }
        };
    }

    private static async Task<DiscoveryResolution> ResolveDirectDiscoveryTargetAsync(
        DiscoveryTargetRequest input,
        int port,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(input.Request.Host) || string.IsNullOrWhiteSpace(input.Request.Username))
        {
            return new DiscoveryResolution
            {
                Failure = TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "Host and username are required to discover databases."))
            };
        }

        var host = input.Request.Host.Trim();
        var governance = context.RequestServices.GetRequiredService<SecureConnectionGovernance>();
        if (governance.IsHostEvaluable())
        {
            var hostDecision = await governance.EvaluateHostAsync(host, context.RequestAborted).ConfigureAwait(false);
            if (!hostDecision.IsAllowed)
            {
                await RecordDiscoveryAuditAsync(new DiscoveryAuditRecord
                {
                    Host = host,
                    Port = port,
                    Provider = input.Provider,
                    UsesSecretReference = false,
                    Outcome = AuditOutcome.Denied,
                    Reason = hostDecision.Reason,
                }, context).ConfigureAwait(false);
                return new DiscoveryResolution
                {
                    Failure = TypedResults.BadRequest(ApiResponse<object>.Failure(hostDecision.Reason!))
                };
            }
        }

        var builder = context.RequestServices.GetRequiredService<IDatabaseConnectionStringBuilder>();
        var connectionString = builder.BuildConnectionString(
            host,
            port,
            "postgres",
            input.Request.Username.Trim(),
            input.Request.Password ?? string.Empty,
            input.SslMode);
        return new DiscoveryResolution
        {
            Target = new DiscoveryTarget
            {
                Provider = input.Provider,
                Host = host,
                Port = port,
                UsesSecretReference = false,
                SslRequired = input.Request.SslRequired,
                ConnectionString = connectionString,
            }
        };
    }

    private static async Task<IResult?> ValidateResolvedDiscoveryConnectionAsync(
        DiscoveryTarget target,
        HttpContext context)
    {
        var validator = context.RequestServices.GetRequiredService<IResolvedConnectionStringValidator>();
        try
        {
            await validator.ValidateConnectionStringAsync(new DataConnection
            {
                Name = target.Host,
                Provider = target.Provider,
                Host = target.Host,
                Port = target.Port,
                SslRequired = target.SslRequired,
            }, target.ConnectionString, context.RequestAborted).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            const string refusal = "The resolved connection string does not satisfy the connection security policy.";
            await RecordDiscoveryAuditAsync(new DiscoveryAuditRecord
            {
                Host = target.Host,
                Port = target.Port,
                Provider = target.Provider,
                UsesSecretReference = target.UsesSecretReference,
                Outcome = AuditOutcome.Denied,
                Reason = refusal,
            }, context).ConfigureAwait(false);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(refusal));
        }
    }

    private static async Task<IResult> ExecuteDiscoveryAsync(
        DiscoveryTarget target,
        IPostgresDatabaseDiscoveryService discoveryService,
        HttpContext context)
    {
        try
        {
            var databases = await discoveryService
                .ListDatabasesAsync(target.ConnectionString, context.RequestAborted)
                .ConfigureAwait(false);

            await RecordDiscoveryAuditAsync(new DiscoveryAuditRecord
            {
                Host = target.Host,
                Port = target.Port,
                Provider = target.Provider,
                UsesSecretReference = target.UsesSecretReference,
                Outcome = AuditOutcome.Success,
            }, context).ConfigureAwait(false);

            return Results.Json(
                ApiResponse<DiscoverDatabasesResponse>.CreateSuccess(new DiscoverDatabasesResponse
                {
                    Databases = databases,
                    Provider = target.Provider
                }),
                SecureConnectionJsonContext.Default.ApiResponseDiscoverDatabasesResponse);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return TypedResults.Problem(
                title: "Database discovery failed",
                detail: "Unable to connect to the PostgreSQL server to list databases. Check host, port, credentials, and SSL settings.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static Task RecordDiscoveryAuditAsync(DiscoveryAuditRecord audit, HttpContext context)
    {
        var governance = context.RequestServices.GetRequiredService<SecureConnectionGovernance>();
        return governance.RecordAsync(
            context,
            "connection.discover_databases",
            audit.Outcome,
            audit.Host,
            new SecureConnectionAuditDetails
            {
                Name = audit.Host,
                Host = audit.Host,
                Port = audit.Port,
                Provider = audit.Provider,
                UsesSecretReference = audit.UsesSecretReference,
                Reason = audit.Reason
            },
            context.RequestAborted);
    }

    private static async Task<UpdatedConnectionCredentials> ResolveUpdatedCredentialsAsync(
        ConnectionCredentialUpdateInput input,
        HttpContext context)
    {
        if (ValidateCredentialUpdate(input) is { } validationError)
        {
            return new UpdatedConnectionCredentials { ValidationError = validationError };
        }

        if (!string.IsNullOrWhiteSpace(input.Request.SecretReference))
        {
            return new UpdatedConnectionCredentials
            {
                EncryptionKeyVersion = input.Existing.EncryptionKeyVersion,
                SecretRef = input.Request.SecretReference.Trim(),
                SecretType = input.Request.SecretType!.Trim(),
            };
        }

        if (string.IsNullOrWhiteSpace(input.Request.Password))
        {
            return new UpdatedConnectionCredentials
            {
                EncryptedConnection = input.Existing.ConnectionStringEncrypted,
                EncryptionKeyVersion = input.Existing.EncryptionKeyVersion,
                SecretRef = input.Existing.SecretRef,
                SecretType = input.Existing.SecretType,
            };
        }

        return await BuildEncryptedCredentialsAsync(input, context).ConfigureAwait(false);
    }

    private static string? ValidateCredentialUpdate(ConnectionCredentialUpdateInput input)
    {
        var hasNewPassword = !string.IsNullOrWhiteSpace(input.Request.Password);
        var hasNewSecretRef = !string.IsNullOrWhiteSpace(input.Request.SecretReference);
        if (hasNewPassword && hasNewSecretRef)
        {
            return "Cannot specify both Password and SecretReference.";
        }

        if (hasNewSecretRef && string.IsNullOrWhiteSpace(input.Request.SecretType))
        {
            return "SecretType is required when using SecretReference.";
        }

        if (!hasNewPassword && !hasNewSecretRef && RequiresPasswordForEndpointChange(input))
        {
            return "Password must be provided when changing host, port, database, username, or SSL mode of a managed connection so the stored connection string can be rebuilt.";
        }

        return null;
    }

    private static async Task<UpdatedConnectionCredentials> BuildEncryptedCredentialsAsync(
        ConnectionCredentialUpdateInput input,
        HttpContext context)
    {
        var driverRegistry = context.RequestServices.GetRequiredService<IDataStoreDriverRegistry>();
        var builder = context.RequestServices.GetRequiredService<IDatabaseConnectionStringBuilder>();
        var encryptionService = context.RequestServices.GetRequiredService<IConnectionEncryptionService>();
        var driver = driverRegistry.Find(input.Existing.Provider);
        var connectionString = driver is not null
            ? driver.BuildConnectionString(new ConnectionTarget(
                input.Host, input.Port, input.DatabaseName, input.Username, input.Request.Password!, input.SslMode))
            : builder.BuildConnectionString(
                input.Host, input.Port, input.DatabaseName, input.Username, input.Request.Password!, input.SslMode);

        return new UpdatedConnectionCredentials
        {
            EncryptedConnection = await encryptionService.EncryptConnectionStringAsync(connectionString).ConfigureAwait(false),
            EncryptionKeyVersion = await encryptionService.GetCurrentKeyVersionAsync().ConfigureAwait(false),
        };
    }

    private static bool RequiresPasswordForEndpointChange(ConnectionCredentialUpdateInput input)
        => input.Existing.ConnectionStringEncrypted != null
           && (!string.Equals(input.Host, input.Existing.Host, StringComparison.Ordinal)
               || input.Port != input.Existing.Port
               || !string.Equals(input.DatabaseName, input.Existing.DatabaseName, StringComparison.Ordinal)
               || !string.Equals(input.Username, input.Existing.Username, StringComparison.Ordinal)
               || input.SslMode != input.Existing.SslMode);
}
