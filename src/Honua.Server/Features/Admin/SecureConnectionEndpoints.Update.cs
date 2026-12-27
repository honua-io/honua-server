// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Exceptions;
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
    private static async Task<Results<Ok<ApiResponse<SecureConnectionSummary>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateConnection(
            Guid id,
            UpdateSecureConnectionRequest request,
            [FromServices] ISecureConnectionRegistry registry,
            [FromServices] IConnectionEncryptionService encryptionService,
            [FromServices] IConnectionDriverRegistry driverRegistry,
            [FromServices] SecureConnectionGovernance governance,
            HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<SecureConnectionEndpointsLog>>();
        var connectionStringBuilder = context.RequestServices.GetRequiredService<IDatabaseConnectionStringBuilder>();

        try
        {
            var validationResults = new List<ValidationResult>();
            if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
            {
                var errors = validationResults.Select(r => r.ErrorMessage).ToList();
                var errorMessage = string.Join(", ", errors);
                SecureConnectionLog.InvalidUpdateConnectionRequest(logger, errorMessage);
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errorMessage}"));
            }

            var existing = await registry.GetConnectionAsync(id, context.RequestAborted);
            if (existing == null)
            {
                SecureConnectionLog.ConnectionNotFoundForUpdate(logger, id);
                return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
            }

            if (FindUnchangeableDatabaseField(request, existing) is { } unchangeable)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"{unchangeable} cannot change on a database connection."));
            }

            var host = request.Host ?? existing.Host;
            var port = request.Port ?? existing.Port;
            var databaseName = request.DatabaseName ?? existing.DatabaseName;
            var username = request.Username ?? existing.Username;
            var description = request.Description ?? existing.Description;
            var sslRequired = request.SslRequired ?? existing.SslRequired;
            var isActive = request.IsActive ?? existing.IsActive;

            var sslMode = existing.SslMode;
            if (!string.IsNullOrWhiteSpace(request.SslMode))
            {
                if (!Enum.TryParse<SslMode>(request.SslMode, true, out var parsedSslMode) || !Enum.IsDefined(parsedSslMode))
                {
                    return TypedResults.BadRequest(ApiResponse<object>.Failure("Invalid SSL mode"));
                }
                sslMode = parsedSslMode;
            }

            if (!DataConnection.IsSslModeCompatibleWithRequirement(sslRequired, sslMode))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("SSL mode must require encrypted transport when SSL is required"));
            }

            // Re-validate the (possibly changed) destination host against the connection
            // policy. Only evaluate when the host actually changes so existing connections
            // are not retroactively invalidated by a later policy tightening on unrelated edits.
            var usesSecretReference = !string.IsNullOrWhiteSpace(existing.SecretRef);
            if (port == 0 && !(usesSecretReference && string.IsNullOrWhiteSpace(request.Password)))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "Port must be between 1 and 65535 for a connection without a secret reference."));
            }
            if (!string.Equals(host, existing.Host, StringComparison.Ordinal) &&
                governance.IsHostEvaluable())
            {
                var hostDecision = await governance.EvaluateHostAsync(host, context.RequestAborted);
                if (!hostDecision.IsAllowed)
                {
                    await governance.RecordAsync(
                        context,
                        "connection.update",
                        AuditOutcome.Denied,
                        id.ToString(),
                        new SecureConnectionAuditDetails
                        {
                            Name = existing.Name,
                            Host = host,
                            Port = port,
                            Provider = existing.NormalizedProvider,
                            UsesSecretReference = usesSecretReference,
                            Reason = hostDecision.Reason
                        },
                        context.RequestAborted);

                    return TypedResults.BadRequest(ApiResponse<object>.Failure(hostDecision.Reason!));
                }
            }

            byte[]? encryptedConnection = existing.ConnectionStringEncrypted;
            int encryptionVersion = existing.EncryptionKeyVersion;
            string? secretRef = existing.SecretRef;
            string? secretType = existing.SecretType;

            // Managed (encrypted) connections embed host/port/database/username/ssl-mode in the stored
            // connection string. Changing any of those without re-supplying the password would update the
            // display metadata while the encrypted connection string silently keeps targeting the old
            // endpoint, so reject the request instead of persisting a divergent record.
            if (string.IsNullOrWhiteSpace(request.Password) &&
                existing.ConnectionStringEncrypted != null &&
                (!string.Equals(host, existing.Host, StringComparison.Ordinal) ||
                 port != existing.Port ||
                 !string.Equals(databaseName, existing.DatabaseName, StringComparison.Ordinal) ||
                 !string.Equals(username, existing.Username, StringComparison.Ordinal) ||
                 sslMode != existing.SslMode))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "Password must be provided when changing host, port, database, username, or SSL mode of a managed connection so the stored connection string can be rebuilt."));
            }

            if (!string.IsNullOrWhiteSpace(request.Password))
            {
                // Rebuild in the engine's native format (Npgsql / MySqlConnector / Microsoft.Data.SqlClient /
                // Oracle) for the connection's provider, mirroring HandleCreateConnection. Falls back to the
                // PostgreSQL builder when no driver is registered for the provider.
                var driver = driverRegistry.Find(existing.Provider);
                var connectionString = driver is not null
                    ? driver.BuildConnectionString(new ConnectionTarget(
                        host,
                        port,
                        databaseName,
                        username,
                        request.Password,
                        sslMode))
                    : connectionStringBuilder.BuildConnectionString(
                        host,
                        port,
                        databaseName,
                        username,
                        request.Password,
                        sslMode);

                encryptedConnection = await encryptionService.EncryptConnectionStringAsync(existing.ConnectionId, connectionString);
                encryptionVersion = await encryptionService.GetCurrentKeyVersionAsync();
                secretRef = null;
                secretType = null;
            }

            var updatedConnection = BuildUpdatedConnection(
                existing,
                new ConnectionUpdateValues
                {
                    Description = description,
                    Host = host,
                    Port = port,
                    DatabaseName = databaseName,
                    Username = username,
                    SslRequired = sslRequired,
                    SslMode = sslMode,
                    EncryptedConnection = encryptedConnection,
                    EncryptionVersion = encryptionVersion,
                    PasswordChanged = !string.IsNullOrWhiteSpace(request.Password),
                    SecretRef = secretRef,
                    SecretType = secretType,
                    IsActive = isActive
                });

            var saved = await registry.UpdateConnectionAsync(updatedConnection, context.RequestAborted);

            var summary = new SecureConnectionSummary
            {
                ConnectionId = saved.ConnectionId,
                Name = saved.Name,
                Description = saved.Description,
                Host = saved.Host,
                Port = saved.Port,
                DatabaseName = saved.DatabaseName,
                Username = saved.Username,
                Provider = saved.NormalizedProvider,
                SslRequired = saved.SslRequired,
                SslMode = saved.SslMode.ToString(),
                StorageType = GetStorageClass(saved),
                IsActive = saved.IsActive,
                HealthStatus = saved.HealthStatus.ToString(),
                LastHealthCheck = saved.LastHealthCheck,
                CreatedAt = saved.CreatedAt,
                CreatedBy = saved.CreatedBy
            };

            await governance.RecordAsync(
                context,
                "connection.update",
                AuditOutcome.Success,
                saved.ConnectionId.ToString(),
                new SecureConnectionAuditDetails
                {
                    Name = saved.Name,
                    Host = saved.Host,
                    Port = saved.Port,
                    Provider = saved.NormalizedProvider,
                    UsesSecretReference = !string.IsNullOrWhiteSpace(saved.SecretRef)
                },
                context.RequestAborted);

            return TypedResults.Ok(ApiResponse<SecureConnectionSummary>.CreateSuccess(summary));
        }
        catch (DataStoreProviderUnavailableException)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(DataStoreProviderPolicy.RefusalMessage));
        }
        catch (ResourceNotFoundException)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.UpdateSecureConnectionFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Secure connection update failed",
                detail: "An internal error occurred while updating the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    // The update request also carries object-storage fields; a database connection cannot take them or a new name.
    private static string? FindUnchangeableDatabaseField(UpdateSecureConnectionRequest request, DataConnection existing)
    {
        if (request.Name is not null && !string.Equals(request.Name, existing.Name, StringComparison.Ordinal))
        {
            return "name";
        }

        (string Field, string? Value)[] objectStorageFields =
        [
            ("bucket", request.Bucket), ("prefix", request.Prefix), ("region", request.Region),
            ("roleArn", request.RoleArn), ("externalId", request.ExternalId),
        ];
        return objectStorageFields.FirstOrDefault(field => field.Value is not null).Field;
    }
}
