// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;

namespace Honua.Server.Features.Admin;

internal static class AdminEndpoints
{
    private static readonly FrozenSet<string> _openApiAllowedQueryParameters =
        new[] { "f" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] _nonGetMethods =
    [
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Delete,
        HttpMethods.Patch
    ];

    public static void MapAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Create admin group with authorization requirement and formal versioning
        var adminGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin")
            .RequireAdminAuthorization();

        // Configuration documentation endpoint (self-documenting)
        _ = adminGroup.MapMethods("/config", [HttpMethods.Get], HandleGetConfiguration)
            .WithDisplayName("Get Configuration Documentation")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance);
        _ = adminGroup.MapMethods("/config", _nonGetMethods, HandleGetOnlyMethodNotAllowed)
            .WithDisplayName("Get Configuration Documentation Method Not Allowed")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance);

        // Runtime OpenAPI endpoint for admin/control-plane contract. The document is
        // public API documentation (the same bundled admin-api.json snapshot committed
        // to the repo), not a secret: it is served anonymously so the /docs explorer and
        // evaluators can read it without credentials. Every actual admin
        // operation stays behind the group's admin authorization.
        _ = adminGroup.MapMethods("/openapi.json", [HttpMethods.Get], HandleGetOpenApiSpec)
            .WithDisplayName("Get Admin OpenAPI Specification")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .AllowAnonymous();
        _ = adminGroup.MapMethods("/openapi.json", _nonGetMethods, HandleGetOnlyMethodNotAllowed)
            .WithDisplayName("Get Admin OpenAPI Specification Method Not Allowed");

        // Use Map with explicit HTTP method metadata to avoid MapGet reflection
        var discoverTables = AdminHttpOperationRouteBinding.ForConnectImport(
            "admin.connections.tables.discover", "/api/v{version:apiVersion}/admin");
        _ = adminGroup.MapMethods(discoverTables.RoutePattern, discoverTables.Methods, HandleGetConnectionTables)
            .WithAdminOperation(discoverTables.Definition)
            .WithDisplayName("Get Connection Tables")
            .RequirePlatformAdminAuthority();
        _ = adminGroup.MapMethods("/connections/{id}/tables", _nonGetMethods, HandleGetOnlyMethodNotAllowed)
            .WithDisplayName("Get Connection Tables Method Not Allowed")
            .RequirePlatformAdminAuthority();

        _ = adminGroup.MapMethods("/connections/tables", [HttpMethods.Get], HandleGetConnectionTablesWithCatchAll)
            .WithDisplayName("Get Connection Tables - Missing ID")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .RequirePlatformAdminAuthority();

        // Use catch-all parameter to handle edge cases like empty segments
        _ = adminGroup.MapMethods("/connections/{*path}", [HttpMethods.Get], HandleGetConnectionTablesWithCatchAll)
            .WithDisplayName("Get Connection Tables - Catch All")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .RequirePlatformAdminAuthority();
    }

    private static async Task HandleGetConfiguration(HttpContext context)
    {
        var configService = context.RequestServices.GetRequiredService<ConfigurationDocumentationService>();
        var documentation = configService.BuildDocumentation();

        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            documentation,
            ConfigurationJsonContext.Default.ConfigurationDocumentation,
            context.RequestAborted);
    }

    private static async Task HandleGetConnectionTablesWithCatchAll(HttpContext context)
    {
        string path = context.GetRouteValue("path")?.ToString() ?? "";

        // Check if this is the tables endpoint with empty or invalid connection ID
        if (string.IsNullOrWhiteSpace(path) ||
            path.Equals("/tables", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("tables", StringComparison.OrdinalIgnoreCase))
        {
            await ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Connection ID is required")
                .ExecuteAsync(context);
            return;
        }

        // For other paths, return 404
        await ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                "The requested resource was not found.")
            .ExecuteAsync(context);
    }

    private static async Task HandleGetConnectionTables(HttpContext context)
    {
        // Extract connection ID from route
        string? id = context.GetRouteValue("id")?.ToString();

        // Validate input
        if (string.IsNullOrWhiteSpace(id))
        {
            await ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Connection ID is required")
                .ExecuteAsync(context);
            return;
        }

        ILogger logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Admin.TableDiscovery");

        try
        {
            var resolver = context.RequestServices.GetRequiredService<ISecureConnectionResolver>();
            ITableDiscoveryService tableDiscoveryService = context.RequestServices.GetRequiredService<ITableDiscoveryService>();

            string connectionString;
            try
            {
                connectionString = Guid.TryParse(id, out var connectionId)
                    ? await resolver.ResolveConnectionStringAsync(connectionId, context.RequestAborted)
                    : await resolver.ResolveConnectionStringAsync(id, context.RequestAborted);
            }
            catch (ArgumentException)
            {
                await ProblemDetailsHelpers.CreateAdminProblem(
                        context,
                        StatusCodes.Status400BadRequest,
                        "Invalid connection identifier")
                    .ExecuteAsync(context);
                return;
            }
            catch (ResourceNotFoundException)
            {
                await ProblemDetailsHelpers.CreateAdminProblem(
                        context,
                        StatusCodes.Status404NotFound,
                        "Connection not found")
                    .ExecuteAsync(context);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                await ProblemDetailsHelpers.CreateAdminProblem(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Connection access denied")
                    .ExecuteAsync(context);
                return;
            }

            List<TableInfo> tables = await tableDiscoveryService.DiscoverPostGisTablesAsync(
                connectionString,
                context.RequestAborted);

            var response = new TableDiscoveryResponse
            {
                Tables = tables,
                HiddenSchemas = await tableDiscoveryService.DiscoverHiddenSpatialSchemasAsync(
                    connectionString,
                    context.RequestAborted)
            };

            AdminLog.TableDiscoverySuccessful(logger, tables.Count, id);

            // Return JSON response with AOT-compatible serialization
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body, response,
                TableDiscoveryJsonContext.Default.TableDiscoveryResponse,
                context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional request boundary: log details and return a safe admin problem.
            AdminLog.TableDiscoveryFailed(logger, ex, id);
            await CreateTableDiscoveryProblem(context, ex).ExecuteAsync(context);
        }
    }

    private static IResult CreateUnusableConnectionProblem(HttpContext context, DataConnectionUnusableException exception)
        => exception.Reason == ConnectionFailureReason.CredentialsUnreadable
            ? ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status503ServiceUnavailable, "Connection credentials unavailable", exception.ClientMessage)
            : ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status422UnprocessableEntity, "Connection cannot be used", exception.ClientMessage);

    private static IResult CreateTableDiscoveryProblem(HttpContext context, Exception exception)
    {
        if (exception is DataConnectionInactiveException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Data connection inactive",
                DataConnectionInactiveException.ClientMessage);
        }

        if (exception is DataConnectionUnusableException unusable)
        {
            return CreateUnusableConnectionProblem(context, unusable);
        }

        if (exception is ServiceUnavailableException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Database Connection Unavailable",
                "Unable to connect to the database. Test the connection and check its host, port, credentials, network access, and TLS settings.");
        }

        return ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status500InternalServerError,
            "Table Discovery Failed",
            "An error occurred while discovering tables. Please check the connection and try again.");
    }

    private static async Task<IResult> HandleGetOpenApiSpec(
        HttpContext context,
        string? f,
        IWebHostEnvironment environment)
    {
        const string fallbackSpec = """
        {
          "openapi": "3.0.3",
          "info": {
            "title": "Honua Server Management API",
            "description": "Administrative API for server configuration, connections, and metadata management.",
            "version": "1.0.0"
          },
          "servers": [
            {
              "url": "/api/v1/admin"
            }
          ],
          "paths": {}
        }
        """;

        return await OgcOpenApiSpecUtilities.GetOpenApiSpecAsync(
            context,
            f,
            environment,
            _openApiAllowedQueryParameters,
            "admin-openapi.json",
            fallbackSpec);
    }

    private static Task HandleGetOnlyMethodNotAllowed(HttpContext context)
    {
        var allowedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HttpMethods.Get };
        return ValidationErrorHelpers.WriteAdminMethodNotAllowedAsync(context, allowedMethods, context.RequestAborted);
    }
}
