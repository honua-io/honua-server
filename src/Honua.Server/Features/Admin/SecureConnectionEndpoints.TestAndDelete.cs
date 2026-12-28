// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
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
}
