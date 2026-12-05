// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.ObjectStorage;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

// Routes that exist only for object storage connections. Create, update, delete, get, list and test
// share the database connection routes through ObjectStorageConnectionDispatch.
internal static class ObjectStorageConnectionEndpoints
{
    internal const string StoreUnavailableMessage = "Object storage connections need the PostgreSQL configuration store.";

    internal const string ConnectorUnavailableMessage = "Object storage is not available on this host.";

    internal const string TooManySetupsMessage =
        "Too many object storage setups are open on this server. Unused setups expire a day after they are created; try again later.";

    private const string QuickCreateBase = "https://console.aws.amazon.com/cloudformation/home#/stacks/quickcreate";

    public static void MapObjectStorageConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Secure Connections")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        // Each call mints and stores a new external id bound to the caller, so it is a POST.
        group.MapPost("/object-storage/setup", HandleSetupAsync)
            .WithName("CreateObjectStorageConnectionSetup")
            .WithDisplayName("Create Object Storage Connection Setup")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));

        var browse = AdminHttpOperationRouteBinding.ForConnectImport(
            "admin.connections.objects.list", "/connections", "/{id:guid}/objects");
        group.MapMethods(browse.RoutePattern, browse.Methods, HandleBrowseAsync)
            .WithAdminOperation(browse.Definition)
            .WithDisplayName("Browse Connection Objects");
    }

    // Mints a single-use external id for one bucket and prefix, bound to the caller. The id is returned once and never logged.
    private static async Task<IResult> HandleSetupAsync(
        [FromQuery] string? bucket,
        [FromQuery] string? prefix,
        HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var normalized = ObjectStoragePolicy.NormalizeConnectionPrefix(prefix);
        if (!ObjectStoragePolicy.IsValidBucketName(bucket) || normalized is null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("A valid S3 bucket name and a plain relative prefix of at most 256 characters are required."));
        }

        var services = context.RequestServices;
        if (services.GetService<IObjectStorageConnectionStore>() is not { } store)
        {
            return ServiceUnavailable(StoreUnavailableMessage);
        }

        var options = services.GetRequiredService<IOptions<ObjectStorageConnectionOptions>>().Value;
        var setup = NewSetup(context, bucket!, normalized);
        if (!await store.SaveSetupAsync(setup, options.MaxOpenSetupsPerPrincipal, context.RequestAborted).ConfigureAwait(false))
        {
            return TypedResults.Json(
                ApiResponse<object>.Failure(TooManySetupsMessage),
                SecureConnectionJsonContext.Default.ApiResponseObject,
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        await RecordSetupAsync(context, setup).ConfigureAwait(false);
        return TypedResults.Ok(ApiResponse<ObjectStorageSetupResponse>.CreateSuccess(new ObjectStorageSetupResponse
        {
            ExternalId = setup.ExternalId,
            QuickCreateUrl = QuickCreateUrl(options, setup),
            RoleNamePrefix = ObjectStorageConnectionKinds.RoleNamePrefix,
            TrustedPrincipalArn = NullIfBlank(options.TrustedPrincipalArn),
            InstallationId = NullIfBlank(options.InstallationId),
        }));
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ObjectStorageConnectionSetup NewSetup(HttpContext context, string bucket, string prefix) => new()
    {
        ExternalId = ObjectStoragePolicy.NewExternalId(),
        MintedBy = SetupPrincipal(context),
        Bucket = bucket,
        Prefix = prefix,
        ExpiresAt = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()
            + context.RequestServices.GetRequiredService<IOptions<ObjectStorageConnectionOptions>>().Value.SetupLifetime,
    };

    // The external id is never recorded.
    private static Task RecordSetupAsync(HttpContext context, ObjectStorageConnectionSetup setup)
        => context.RequestServices.GetRequiredService<SecureConnectionGovernance>().RecordAsync(
            context,
            "connection.setup",
            AuditOutcome.Success,
            resourceId: null,
            new SecureConnectionAuditDetails { Provider = ObjectStorageConnectionKinds.Provider, Bucket = setup.Bucket, Prefix = setup.Prefix },
            context.RequestAborted);

    private static async Task<IResult> HandleBrowseAsync(
        Guid id, [AsParameters] ObjectStorageBrowseQuery query, HttpContext context)
    {
        var services = context.RequestServices;
        var connection = await services.GetRequiredService<IObjectStorageConnectionResolver>()
            .FindAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (connection is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("Connection not found"));
        }

        var browsePrefix = ObjectStoragePolicy.ResolveBrowsePrefix(connection.Prefix, query.Prefix);
        if (browsePrefix is null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("The prefix must be a plain folder path under the connection prefix."));
        }

        if (services.GetService<IObjectStoreConnector>() is not { } connector)
        {
            return ServiceUnavailable(ConnectorUnavailableMessage);
        }

        try
        {
            var page = await connector.BrowseAsync(
                new ObjectStorageBrowseRequest { Connection = connection, Prefix = browsePrefix, ContinuationToken = query.ContinuationToken },
                context.RequestAborted).ConfigureAwait(false);
            return TypedResults.Ok(ApiResponse<ObjectStorageBrowseResponse>.CreateSuccess(ToResponse(page)));
        }
        catch (ImportObjectStoreException ex)
        {
            return ex.Code == ImportObjectStoreProblems.NotFound
                ? TypedResults.NotFound(ApiResponse<object>.Failure(ex.Message))
                : TypedResults.Json(
                    ApiResponse<object>.Failure(ex.Message),
                    SecureConnectionJsonContext.Default.ApiResponseObject,
                    statusCode: StatusCodes.Status403Forbidden);
        }
    }

    // A stable, issuer- and tenant-qualified identity for binding a setup to its minter.
    internal static string SetupPrincipal(HttpContext context)
    {
        var user = context.User;
        var tenantOptions = context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (OwnerIdentityScope.TryResolvePrincipalBindingKey(user, tenantOptions) is { } key)
        {
            return key;
        }

        var tenantSegment = OwnerIdentityScope.ResolveBindingTenantSegment(user, tenantOptions);
        var scheme = user.Identity?.AuthenticationType?.Trim().ToLowerInvariant();
        var schemeSegment = string.IsNullOrEmpty(scheme) ? "unknown" : Uri.EscapeDataString(scheme);
        return $"{schemeSegment}:name:{Uri.EscapeDataString(context.GetUserIdentity())}:tenant:{tenantSegment}";
    }

    internal static string? QuickCreateUrl(ObjectStorageConnectionOptions options, ObjectStorageConnectionSetup setup)
    {
        if (!Uri.TryCreate(options.QuickCreateTemplateUrl, UriKind.Absolute, out var template) || template.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var slug = setup.Bucket.Replace('.', '-');
        var roleName = (ObjectStorageConnectionKinds.RoleNamePrefix + slug)[..Math.Min(64, ObjectStorageConnectionKinds.RoleNamePrefix.Length + slug.Length)];
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("templateURL", template.AbsoluteUri),
            new("stackName", roleName),
            new("param_RoleName", roleName),
            new("param_BucketName", setup.Bucket),
            new("param_KeyPrefix", setup.Prefix),
            new("param_ExternalId", setup.ExternalId),
        };
        if (!string.IsNullOrWhiteSpace(options.TrustedPrincipalArn))
        {
            parameters.Add(new("param_TrustedPrincipalArn", options.TrustedPrincipalArn));
        }

        return QuickCreateBase + "?" + string.Join('&', parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"));
    }

    internal static IResult ServiceUnavailable(string message)
        => TypedResults.Json(
            ApiResponse<object>.Failure(message),
            SecureConnectionJsonContext.Default.ApiResponseObject,
            statusCode: StatusCodes.Status503ServiceUnavailable);

    private static ObjectStorageBrowseResponse ToResponse(ObjectStorageBrowseResult page) => new()
    {
        Bucket = page.Bucket,
        Prefix = page.Prefix,
        Folders = page.Folders,
        Objects = page.Objects.Select(entry => new ObjectStorageObjectResponse
        {
            Key = entry.Key,
            Bytes = entry.Bytes,
            Kind = entry.Kind,
            LastModified = entry.LastModified,
        }).ToList(),
        Truncated = page.Truncated,
        NextContinuationToken = page.NextContinuationToken,
    };
}

internal sealed class ObjectStorageBrowseQuery
{
    [FromQuery(Name = "prefix")]
    public string? Prefix { get; init; }

    [FromQuery(Name = "continuationToken")]
    public string? ContinuationToken { get; init; }
}
