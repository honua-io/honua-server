// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class SecureConnectionEndpoints
{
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
}
