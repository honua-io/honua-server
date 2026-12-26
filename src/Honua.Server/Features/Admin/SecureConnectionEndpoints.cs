// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class SecureConnectionEndpoints
{
    private const string InvalidSecureConnectionRequestMessage = "Secure connection request is invalid.";
    private const string EncryptionRotationNotSupportedMessage = "Encryption key rotation is not supported in this deployment.";

    internal sealed class SecureConnectionEndpointsLog;

    internal static partial class SecureConnectionLog
    {
        [LoggerMessage(EventId = 4400, Level = LogLevel.Information,
            Message = "Retrieved {Count} secure connections")]
        public static partial void ConnectionsRetrieved(ILogger logger, int count);

        [LoggerMessage(EventId = 4401, Level = LogLevel.Information,
            Message = "Created secure connection '{Name}' with ID {ConnectionId}")]
        public static partial void SecureConnectionCreated(ILogger logger, string name, Guid connectionId);

        [LoggerMessage(EventId = 4402, Level = LogLevel.Information,
            Message = "Connection test for '{ConnectionName}' result: {IsHealthy}")]
        public static partial void ConnectionTestCompleted(ILogger logger, string connectionName, bool isHealthy);

        [LoggerMessage(EventId = 4403, Level = LogLevel.Information,
            Message = "Encryption validation result: {IsValid}, key version: {KeyVersion}")]
        public static partial void EncryptionValidated(ILogger logger, bool isValid, int keyVersion);

        [LoggerMessage(EventId = 4404, Level = LogLevel.Information,
            Message = "Deleted secure connection {ConnectionId}")]
        public static partial void SecureConnectionDeleted(ILogger logger, Guid connectionId);
    }
    public static void MapSecureConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Secure Connections")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        // Connection CRUD operations
        var list = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.list", "/connections");
        group.MapMethods(list.RoutePattern, list.Methods, HandleGetConnections)
            .WithAdminOperation(list.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.ListAsync)
            .WithDisplayName("List Secure Connections");

        var get = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.get", "/connections", "/{id:guid}");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetConnection)
            .WithAdminOperation(get.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.GetAsync)
            .WithDisplayName("Get Secure Connection");

        var create = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.create", "/connections");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreateConnection)
            .WithAdminOperation(create.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.CreateAsync)
            .WithDisplayName("Create Secure Connection");

        var testDraft = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.test-draft", "/connections");
        group.MapMethods(testDraft.RoutePattern, testDraft.Methods, HandleTestDraftConnection)
            .WithAdminOperation(testDraft.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.TestDraftAsync)
            .WithDisplayName("Test Secure Connection Draft")
            .WithRouteAgentRule("Tests a connection and changes nothing; the attempt is audited.");

        var update = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.update", "/connections", "/{id:guid}");
        group.MapMethods(update.RoutePattern, update.Methods, HandleUpdateConnection)
            .WithAdminOperation(update.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.UpdateAsync)
            .WithDisplayName("Update Secure Connection");

        var delete = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.delete", "/connections", "/{id:guid}");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeleteConnection)
            .WithAdminOperation(delete.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.DeleteAsync)
            .WithDisplayName("Delete Secure Connection");

        // Connection testing and health
        var test = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.test", "/connections", "/{id:guid}/test");
        group.MapMethods(test.RoutePattern, test.Methods, HandleTestConnection)
            .WithAdminOperation(test.Definition)
            .AddEndpointFilter(ObjectStorageConnectionDispatch.TestAsync)
            .WithDisplayName("Test Connection Health")
            .WithRouteAgentRule("Tests a connection and changes nothing; the attempt is audited.");

        MapEncryptionManagementEndpoints(group);
    }

    private static void MapEncryptionManagementEndpoints(IEndpointRouteBuilder group)
    {
        // Encryption management
        group.MapPost("/encryption/validate", HandleValidateEncryption)
            .WithDisplayName("Validate Encryption Service")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .WithRouteAgentRule("Changes nothing.");

        group.MapPost("/encryption/rotate-key", HandleRotateEncryptionKey)
            .WithDisplayName("Rotate Encryption Key")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<Results<Ok<ApiResponse<ConnectionTestResult>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleTestDraftConnection(
            CreateSecureConnectionRequest request,
            [FromServices] IConnectionHealthTester connectionTester,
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
                SecureConnectionLog.InvalidTestConnectionRequest(logger, errorMessage);
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errorMessage}"));
            }

            if (!request.IsValid(out var validationError))
            {
                SecureConnectionLog.InvalidTestConnectionRequestError(logger, validationError);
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

            // Enforce the host policy before issuing an outbound probe so a non-allowlisted
            // (or reserved-address) destination cannot be reached even at draft-test time.
            var draftUsesSecretReference = !string.IsNullOrWhiteSpace(request.SecretReference);
            if (governance.IsHostEvaluable())
            {
                var hostDecision = await governance.EvaluateHostAsync(request.Host, context.RequestAborted);
                if (!hostDecision.IsAllowed)
                {
                    await governance.RecordAsync(
                        context,
                        "connection.test",
                        AuditOutcome.Denied,
                        resourceId: null,
                        new SecureConnectionAuditDetails
                        {
                            Name = request.Name,
                            Host = request.Host,
                            Port = request.GetEffectivePort(),
                            Provider = request.Provider,
                            UsesSecretReference = draftUsesSecretReference,
                            Reason = hostDecision.Reason
                        },
                        context.RequestAborted);

                    return TypedResults.BadRequest(ApiResponse<object>.Failure(hostDecision.Reason!));
                }
            }

            // Provider-aware: build + probe with the engine driver for the requested provider so MySQL / SQL
            // Server / Oracle drafts are tested with the right ADO.NET provider. Falls back to the PostgreSQL
            // builder/tester when no driver is registered for the provider (preserves prior behaviour).
            var driver = driverRegistry.Find(DataProviderNames.Normalize(request.Provider));

            var check = new DraftConnectionCheck(DraftConnection(request, parsedSslMode), "connection.test", governance);
            string connectionString;

            if (draftUsesSecretReference)
            {
                var resolution = await ResolveDraftSecretAsync(check, context);
                if (resolution.Refusal is not null)
                {
                    return TypedResults.BadRequest(ApiResponse<object>.Failure(resolution.Refusal));
                }

                connectionString = resolution.ConnectionString!;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.Password))
                {
                    return TypedResults.BadRequest(ApiResponse<object>.Failure("Password is required when not using secret reference"));
                }

                connectionString = driver is not null
                    ? driver.BuildConnectionString(new ConnectionTarget(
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
            }

            if (await RefuseInsecureConnectionStringAsync(check, connectionString, context) is { } refusal)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(refusal));
            }

            var outcome = driver switch
            {
                IConnectionDiagnosingDriver diagnosingDriver =>
                    await diagnosingDriver.DiagnoseConnectionAsync(connectionString, context.RequestAborted),
                not null => ToOutcome(await driver.TestConnectionAsync(connectionString, context.RequestAborted)),
                _ => ToOutcome(await connectionTester.TestConnectionAsync(connectionString, context.RequestAborted)),
            };
            var result = ToTestResult(Guid.Empty, request.Name, outcome);

            return TypedResults.Ok(ApiResponse<ConnectionTestResult>.CreateSuccess(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.TestDraftConnectionFailed(logger, ex);
            return TypedResults.Problem(
                title: "Draft connection test failed",
                detail: "An internal error occurred while testing the draft connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private enum ConnectionStateFilter
    {
        All,
        Active,
        Inactive,
        Invalid
    }

    private static ConnectionStateFilter ReadStateFilter(IQueryCollection query)
    {
        if (!query.TryGetValue("isActive", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return ConnectionStateFilter.All;
        }

        if (!bool.TryParse(raw.ToString(), out var isActive))
        {
            return ConnectionStateFilter.Invalid;
        }

        return isActive ? ConnectionStateFilter.Active : ConnectionStateFilter.Inactive;
    }

    private static bool MatchesState(DataConnection connection, ConnectionStateFilter filter) => filter switch
    {
        ConnectionStateFilter.Active => connection.IsActive,
        ConnectionStateFilter.Inactive => !connection.IsActive,
        _ => true
    };

    private static SecureConnectionSummary ToSummary(DataConnection connection) => new()
    {
        ConnectionId = connection.ConnectionId,
        Name = connection.Name,
        Description = connection.Description,
        Host = connection.Host,
        Port = connection.Port,
        DatabaseName = connection.DatabaseName,
        Username = connection.Username,
        Provider = connection.NormalizedProvider,
        SslRequired = connection.SslRequired,
        SslMode = connection.SslMode.ToString(),
        StorageType = GetStorageClass(connection),
        IsActive = connection.IsActive,
        HealthStatus = connection.HealthStatus.ToString(),
        LastHealthCheck = connection.LastHealthCheck,
        CreatedAt = connection.CreatedAt,
        CreatedBy = connection.CreatedBy
    };

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<SecureConnectionSummary>>>, ProblemHttpResult>>
        HandleGetConnections(
            [FromServices] ISecureConnectionRegistry registry,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        var stateFilter = ReadStateFilter(context.Request.Query);
        if (stateFilter == ConnectionStateFilter.Invalid)
        {
            return TypedResults.Problem(
                title: "Invalid connection filter",
                detail: "isActive must be true or false.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            await Services.ManagedImportConnection.EnsureAsync(context.RequestServices, context.RequestAborted);
            var summaries = (await registry.GetAllConnectionsAsync().ConfigureAwait(false))
                .Where(connection => MatchesState(connection, stateFilter))
                .Select(ToSummary)
                .ToList();

            SecureConnectionLog.ConnectionsRetrieved(logger, summaries.Count);

            return TypedResults.Ok(ApiResponse<IReadOnlyList<SecureConnectionSummary>>.CreateSuccess(summaries.AsReadOnly()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.RetrieveSecureConnectionsFailed(logger, ex);
            return TypedResults.Problem(
                title: "Secure connection listing failed",
                detail: "An internal error occurred while retrieving secure connections.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<SecureConnectionDetail>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetConnection(
            Guid id,
            [FromServices] ISecureConnectionRegistry registry,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        try
        {
            var connection = await registry.GetConnectionAsync(id, context.RequestAborted);
            if (connection == null)
            {
                SecureConnectionLog.ConnectionNotFound(logger, id);
                return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
            }

            var detail = new SecureConnectionDetail
            {
                ConnectionId = connection.ConnectionId,
                Name = connection.Name,
                Description = connection.Description,
                Host = connection.Host,
                Port = connection.Port,
                DatabaseName = connection.DatabaseName,
                Username = connection.Username,
                Provider = connection.NormalizedProvider,
                SslRequired = connection.SslRequired,
                SslMode = connection.SslMode.ToString(),
                StorageType = GetStorageClass(connection),
                CredentialReference = connection.SecretRef,
                EncryptionVersion = connection.EncryptionKeyVersion,
                IsActive = connection.IsActive,
                HealthStatus = connection.HealthStatus.ToString(),
                LastHealthCheck = connection.LastHealthCheck,
                CreatedAt = connection.CreatedAt,
                UpdatedAt = connection.UpdatedAt,
                CreatedBy = connection.CreatedBy
            };

            return TypedResults.Ok(ApiResponse<SecureConnectionDetail>.CreateSuccess(detail));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.RetrieveConnectionFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Secure connection retrieval failed",
                detail: "An internal error occurred while retrieving the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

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

    private static async Task<Results<Ok<ApiResponse<ConnectionTestResult>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleTestConnection(
            Guid id,
            [FromServices] ISecureConnectionResolver resolver,
            [FromServices] ISecureConnectionRegistry registry,
            [FromServices] SecureConnectionGovernance governance,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        try
        {
            var connection = await registry.GetConnectionAsync(id, context.RequestAborted);
            if (connection == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
            }

            var outcome = await resolver.DiagnoseConnectionAsync(connection.Name, context.RequestAborted);
            var isHealthy = outcome.IsHealthy;
            var result = ToTestResult(id, connection.Name, outcome);

            SecureConnectionLog.ConnectionTestCompleted(logger, connection.Name, isHealthy);

            await governance.RecordAsync(
                context,
                "connection.test",
                isHealthy ? AuditOutcome.Success : AuditOutcome.Failure,
                id.ToString(),
                new SecureConnectionAuditDetails
                {
                    Name = connection.Name,
                    Host = connection.Host,
                    Port = connection.Port,
                    Provider = connection.NormalizedProvider,
                    UsesSecretReference = !string.IsNullOrWhiteSpace(connection.SecretRef),
                    Healthy = isHealthy
                },
                context.RequestAborted);

            return TypedResults.Ok(ApiResponse<ConnectionTestResult>.CreateSuccess(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.TestConnectionFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Secure connection test failed",
                detail: "An internal error occurred while testing the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<EncryptionValidationResult>>, ProblemHttpResult>>
        HandleValidateEncryption(
            [FromServices] IConnectionEncryptionService encryptionService,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        try
        {
            var isValid = await encryptionService.ValidateEncryptionAsync();
            var keyVersion = await encryptionService.GetCurrentKeyVersionAsync();

            var result = new EncryptionValidationResult
            {
                IsValid = isValid,
                CurrentKeyVersion = keyVersion,
                ValidatedAt = DateTimeOffset.UtcNow,
                Message = isValid ? "Encryption service is working correctly" : "Encryption service validation failed"
            };

            SecureConnectionLog.EncryptionValidated(logger, isValid, keyVersion);

            return TypedResults.Ok(ApiResponse<EncryptionValidationResult>.CreateSuccess(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.ValidateEncryptionServiceFailed(logger, ex);
            return TypedResults.Problem(
                title: "Encryption validation failed",
                detail: "An internal error occurred while validating encryption.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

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

    // Published layers name their connection in the metadata storage bindings; services.connection_id
    // is only set when the publish created the service, so the foreign key alone misses the rest.
    private static async Task<int> CountBoundLayersAsync(
        HttpContext context,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return 0;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var connectionKey = connectionId.ToString("D");
        return snapshot.Graph.StorageBindings.Count(binding =>
            string.Equals(binding.ConnectionId, connectionKey, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<SecureConnectionDeleteResult> DeleteConnectionWithGuardAsync(
        ISecureConnectionRegistry registry,
        HttpContext context,
        Guid id)
    {
        if (await CountBoundLayersAsync(context, id, context.RequestAborted) is > 0 and var boundLayers)
        {
            return new SecureConnectionDeleteResult(SecureConnectionDeleteStatus.InUse, boundLayers);
        }

        if (registry is IGuardedSecureConnectionRegistry guardedRegistry)
        {
            return await guardedRegistry.DeleteConnectionIfUnusedAsync(
                id,
                cancellationToken => CountBoundLayersAsync(context, id, cancellationToken),
                context.RequestAborted);
        }

        var deleted = await registry.DeleteConnectionAsync(id, context.RequestAborted);
        return new SecureConnectionDeleteResult(
            deleted ? SecureConnectionDeleteStatus.Deleted : SecureConnectionDeleteStatus.NotFound);
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeleteConnection(
            Guid id,
            [FromServices] ISecureConnectionRegistry registry,
            [FromServices] SecureConnectionGovernance governance,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        try
        {
            // Capture metadata before deletion so the audit record carries the target.
            var existing = await registry.GetConnectionAsync(id, context.RequestAborted);

            var deleteResult = await DeleteConnectionWithGuardAsync(registry, context, id);
            if (deleteResult.Status == SecureConnectionDeleteStatus.InUse)
            {
                return TypedResults.Conflict(ApiResponse<object>.Failure(
                    $"Connection is in use by {deleteResult.BoundLayerCount} published layer(s)."));
            }

            if (deleteResult.Status == SecureConnectionDeleteStatus.NotFound)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
            }

            SecureConnectionLog.SecureConnectionDeleted(logger, id);

            await governance.RecordAsync(
                context,
                "connection.delete",
                AuditOutcome.Success,
                id.ToString(),
                new SecureConnectionAuditDetails
                {
                    Name = existing?.Name,
                    Host = existing?.Host,
                    Port = existing?.Port,
                    Provider = existing?.NormalizedProvider
                },
                context.RequestAborted);

            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("Connection deleted"));
        }
        // Migration 008's RESTRICT key raises restrict_violation on PostgreSQL 18 and foreign_key_violation before it.
        catch (Npgsql.PostgresException ex) when (ex.SqlState is Npgsql.PostgresErrorCodes.RestrictViolation or Npgsql.PostgresErrorCodes.ForeignKeyViolation)
        {
            SecureConnectionLog.SecureConnectionInUse(logger, id, ex);
            return TypedResults.Conflict(ApiResponse<object>.Failure("Connection is in use by services"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.DeleteSecureConnectionFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Secure connection deletion failed",
                detail: "An internal error occurred while deleting the secure connection.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<KeyRotationResult>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleRotateEncryptionKey(
            [FromServices] IConnectionEncryptionService encryptionService,
            HttpContext context,
            [FromServices] ILogger<SecureConnectionEndpointsLog> logger)
    {
        try
        {
            var previousVersion = await encryptionService.GetCurrentKeyVersionAsync();
            var newVersion = await encryptionService.RotateKeyAsync();

            var result = new KeyRotationResult
            {
                PreviousKeyVersion = previousVersion,
                NewKeyVersion = newVersion,
                RotatedAt = DateTimeOffset.UtcNow,
                Message = "Encryption key rotated successfully"
            };

            SecureConnectionLog.EncryptionKeyRotated(logger, previousVersion, newVersion);

            return TypedResults.Ok(ApiResponse<KeyRotationResult>.CreateSuccess(result));
        }
        catch (NotSupportedException ex)
        {
            SecureConnectionLog.EncryptionKeyRotationNotSupported(logger, ex);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(EncryptionRotationNotSupportedMessage));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SecureConnectionLog.RotateEncryptionKeyFailed(logger, ex);
            return TypedResults.Problem(
                title: "Encryption key rotation failed",
                detail: "An internal error occurred while rotating the encryption key.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static string GetStorageClass(DataConnection connection)
    {
        return connection.ConnectionStringEncrypted != null ? "managed" : "external";
    }

    private sealed class ConnectionUpdateValues
    {
        public string? Description { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string DatabaseName { get; init; }
        public required string Username { get; init; }
        public required bool SslRequired { get; init; }
        public required SslMode SslMode { get; init; }
        public string? EncryptedConnection { get; init; }
        public required int EncryptionVersion { get; init; }
        public required bool PasswordChanged { get; init; }
        public string? SecretRef { get; init; }
        public string? SecretType { get; init; }
        public required bool IsActive { get; init; }
    }

    private static DataConnection BuildUpdatedConnection(DataConnection existing, ConnectionUpdateValues next)
    {
        var targetChanged = HasConnectionTargetChanged(existing, next);
        return new DataConnection
        {
            ConnectionId = existing.ConnectionId,
            Name = existing.Name,
            Description = next.Description,
            Host = next.Host,
            Port = next.Port,
            DatabaseName = next.DatabaseName,
            Username = next.Username,
            Provider = existing.Provider,
            SslRequired = next.SslRequired,
            SslMode = next.SslMode,
            ConnectionStringEncrypted = next.EncryptedConnection,
            EncryptionKeyVersion = next.EncryptionVersion,
            IsEncrypted = next.EncryptedConnection != null,
            SecretRef = next.SecretRef,
            SecretType = next.SecretType,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = existing.CreatedBy,
            IsActive = next.IsActive,
            LastHealthCheck = targetChanged ? null : existing.LastHealthCheck,
            HealthStatus = targetChanged ? ConnectionHealthStatus.Unknown : existing.HealthStatus
        };
    }

    private static bool HasConnectionTargetChanged(DataConnection existing, ConnectionUpdateValues next)
        => next.PasswordChanged
            || !string.Equals(existing.Host, next.Host, StringComparison.Ordinal)
            || existing.Port != next.Port
            || !string.Equals(existing.DatabaseName, next.DatabaseName, StringComparison.Ordinal)
            || !string.Equals(existing.Username, next.Username, StringComparison.Ordinal)
            || existing.SslRequired != next.SslRequired
            || existing.SslMode != next.SslMode
            || !string.Equals(existing.SecretRef, next.SecretRef, StringComparison.Ordinal)
            || !string.Equals(existing.SecretType, next.SecretType, StringComparison.Ordinal);
}

// Extension method to get user identity from HTTP context
internal static class HttpContextExtensions
{
    public static string GetUserIdentity(this HttpContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.User?.Identity?.Name))
        {
            return context.User.Identity!.Name;
        }

        // Shared admin API-key auth carries no Name claim; attribute the action to the
        // authenticated key (mirrors AdminApiKeyEndpoints.ResolveCreator) instead of a
        // constant placeholder so the actual actor is preserved on audit-sensitive records.
        var apiKeyId = context.User?.FindFirst("api_key_id")?.Value;
        return string.IsNullOrWhiteSpace(apiKeyId) ? "admin" : $"api-key:{apiKeyId}";
    }
}
