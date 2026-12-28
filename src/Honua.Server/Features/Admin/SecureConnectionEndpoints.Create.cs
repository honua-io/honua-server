// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Infrastructure.Validation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class SecureConnectionEndpoints
{
    private static async Task<Results<Created<ApiResponse<SecureConnectionSummary>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleCreateConnection(
            CreateSecureConnectionRequest request,
            [FromServices] ISecureConnectionRegistry registry,
            [FromServices] IConnectionEncryptionService encryptionService,
            [FromServices] IDatabaseConnectionStringBuilder connectionStringBuilder,
            [FromServices] IConnectionDriverRegistry driverRegistry,
            [FromServices] SecureConnectionGovernance governance,
            HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<SecureConnectionEndpointsLog>>();

        try
        {
            // Validate request
            var validationResults = new List<ValidationResult>();
            if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
            {
                var errors = validationResults.Select(r => r.ErrorMessage).ToList();
                var errorMessage = string.Join(", ", errors);
                SecureConnectionLog.InvalidCreateConnectionRequest(logger, errorMessage);
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errorMessage}"));
            }

            if (!request.IsValid(out var validationError))
            {
                SecureConnectionLog.InvalidCreateConnectionRequestError(logger, validationError);
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {validationError}"));
            }

            if (!Enum.TryParse<SslMode>(request.SslMode, true, out var parsedSslMode) || !Enum.IsDefined(parsedSslMode))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid SSL mode"));
            }

            if (!DataConnection.IsSslModeCompatibleWithRequirement(request.SslRequired, parsedSslMode))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("SSL mode must require encrypted transport when SSL is required"));
            }

            if (!string.IsNullOrWhiteSpace(request.SecretReference))
            {
                var secretReferenceDecision = governance.EvaluateSecretReference(request.SecretReference);
                if (!secretReferenceDecision.IsPermitted)
                {
                    return TypedResults.BadRequest(ApiResponse<object>.Failure($"SecretReference: {secretReferenceDecision.Reason}"));
                }
            }

            // Enforce the outbound connection host policy before persisting. While a host policy
            // is enforced the host is required for every connection, including one that uses a
            // secret reference.
            var usesSecretReference = !string.IsNullOrWhiteSpace(request.SecretReference);
            if (governance.IsHostEvaluable())
            {
                var hostDecision = await governance.EvaluateHostAsync(request.Host, context.RequestAborted);
                if (!hostDecision.IsAllowed)
                {
                    await governance.RecordAsync(
                        context,
                        "connection.create",
                        AuditOutcome.Denied,
                        resourceId: null,
                        new SecureConnectionAuditDetails
                        {
                            Name = request.Name,
                            Host = request.Host,
                            Port = request.GetEffectivePort(),
                            Provider = request.Provider,
                            UsesSecretReference = usesSecretReference,
                            Reason = hostDecision.Reason
                        },
                        context.RequestAborted);

                    return TypedResults.BadRequest(ApiResponse<object>.Failure(hostDecision.Reason!));
                }
            }

            if (usesSecretReference && await RefuseUnusableSecretReferenceAsync(
                    new DraftConnectionCheck(DraftConnection(request, parsedSslMode), "connection.create", governance), context) is { } refusal)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(refusal));
            }

            DataConnection connection;
            var userIdentity = context.GetUserIdentity();

            if (!string.IsNullOrWhiteSpace(request.SecretReference))
            {
                // Create with secret reference. The resolved secret holds the full connection string and is the
                // source of truth, so host/database/username are optional display metadata here; fall back to a
                // neutral placeholder when the caller omits them. Consumers that treat a declared Host/Port as a
                // security assertion (SecureConnectionResolver's tamper check) must recognize this same
                // placeholder as "not declared" rather than compare it against the resolved secret's real host.
                var secretMetadataPlaceholder = DataConnection.SecretReferenceMetadataPlaceholder;
                connection = DataConnection.CreateWithSecretReference(
                    request.Name,
                    string.IsNullOrWhiteSpace(request.Host) ? secretMetadataPlaceholder : request.Host,
                    request.GetEffectivePort(),
                    string.IsNullOrWhiteSpace(request.DatabaseName) ? secretMetadataPlaceholder : request.DatabaseName,
                    string.IsNullOrWhiteSpace(request.Username) ? secretMetadataPlaceholder : request.Username,
                    request.SecretReference,
                    request.SecretType!,
                    userIdentity,
                    request.Description,
                    request.SslRequired,
                    parsedSslMode);
            }
            else
            {
                // Create with encrypted credentials
                if (string.IsNullOrWhiteSpace(request.Password))
                {
                    return TypedResults.BadRequest(ApiResponse<object>.Failure("Password is required when not using secret reference"));
                }

                // Build connection string in the engine's native format (Npgsql / MySqlConnector /
                // Microsoft.Data.SqlClient / Oracle) so the stored, encrypted string actually works for this
                // provider and the existing-connection test can re-probe it. Falls back to the PostgreSQL
                // builder when no driver is registered for the provider.
                var createDriver = driverRegistry.Find(DataProviderNames.Normalize(request.Provider));
                var connectionString = createDriver is not null
                    ? createDriver.BuildConnectionString(new ConnectionTarget(
                        request.Host!,
                        request.GetEffectivePort(),
                        request.DatabaseName!,
                        request.Username!,
                        request.Password,
                        parsedSslMode))
                    : connectionStringBuilder.BuildConnectionString(
                        request.Host!,
                        request.GetEffectivePort(),
                        request.DatabaseName!,
                        request.Username!,
                        request.Password,
                        parsedSslMode);

                var connectionId = Guid.NewGuid();
                var encryptedData = await encryptionService.EncryptConnectionStringAsync(connectionId, connectionString);
                var keyVersion = await encryptionService.GetCurrentKeyVersionAsync();

                connection = DataConnection.CreateWithEncryptedCredentials(
                    request.Name,
                    request.Host!,
                    request.GetEffectivePort(),
                    request.DatabaseName!,
                    request.Username!,
                    encryptedData,
                    keyVersion,
                    userIdentity,
                    request.Description,
                    request.SslRequired,
                    parsedSslMode);
                connection.ConnectionId = connectionId;
                connection.Id = connectionId.ToString("D");
            }

            connection.Provider = DataProviderNames.Normalize(request.Provider);

            // Create the connection
            var createdConnection = await registry.CreateConnectionAsync(connection, context.RequestAborted);

            var summary = new SecureConnectionSummary
            {
                ConnectionId = createdConnection.ConnectionId,
                Name = createdConnection.Name,
                Description = createdConnection.Description,
                Host = createdConnection.Host,
                Port = createdConnection.Port,
                DatabaseName = createdConnection.DatabaseName,
                Username = createdConnection.Username,
                Provider = createdConnection.NormalizedProvider,
                SslRequired = createdConnection.SslRequired,
                SslMode = createdConnection.SslMode.ToString(),
                StorageType = GetStorageClass(createdConnection),
                IsActive = createdConnection.IsActive,
                HealthStatus = createdConnection.HealthStatus.ToString(),
                CreatedAt = createdConnection.CreatedAt,
                CreatedBy = createdConnection.CreatedBy
            };

            SecureConnectionLog.SecureConnectionCreated(logger, createdConnection.Name, createdConnection.ConnectionId);

            await governance.RecordAsync(
                context,
                "connection.create",
                AuditOutcome.Success,
                createdConnection.ConnectionId.ToString(),
                new SecureConnectionAuditDetails
                {
                    Name = createdConnection.Name,
                    Host = createdConnection.Host,
                    Port = createdConnection.Port,
                    Provider = createdConnection.NormalizedProvider,
                    UsesSecretReference = !string.IsNullOrWhiteSpace(createdConnection.SecretRef)
                },
                context.RequestAborted);

            return TypedResults.Created($"/api/v1/admin/connections/{createdConnection.ConnectionId}",
                ApiResponse<SecureConnectionSummary>.CreateSuccess(summary));
        }
        catch (DataStoreProviderUnavailableException)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(DataStoreProviderPolicy.RefusalMessage));
        }
        catch (InvalidOperationException ex)
            when (IsClientSafeCreateConnectionInvalidOperation(ex))
        {
            SecureConnectionLog.CreateSecureConnectionInvalidRequestState(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(InvalidSecureConnectionRequestMessage));
        }
        catch (InvalidOperationException ex)
        {
            SecureConnectionLog.CreateSecureConnectionInvalidOperation(logger, ex);
            return TypedResults.Problem(
                title: "Secure connection creation failed",
                detail: "An internal error occurred while creating the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.CreateSecureConnectionFailed(logger, ex);
            return TypedResults.Problem(
                title: "Secure connection creation failed",
                detail: "An internal error occurred while creating the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static bool IsClientSafeCreateConnectionInvalidOperation(InvalidOperationException exception)
    {
        return exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("cannot have both encrypted connection string and secret reference", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("must have either encrypted connection string or secret reference", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("SecretType must be specified when using SecretRef", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("SSL mode must require encrypted transport when SslRequired is true", StringComparison.OrdinalIgnoreCase);
    }
}
