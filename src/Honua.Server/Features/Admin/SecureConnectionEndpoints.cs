// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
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
