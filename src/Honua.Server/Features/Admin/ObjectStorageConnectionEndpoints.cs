// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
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
internal static partial class ObjectStorageConnectionEndpoints
{
    internal const string StoreUnavailableMessage = "Object storage connections need the PostgreSQL configuration store.";

    internal const string ConnectorUnavailableMessage = "Object storage is not available on this host.";

    internal const string TooManySetupsMessage =
        "Too many object storage setups are open on this server. Unused setups expire a day after they are created; try again later.";

    private const string QuickCreateBase = "https://console.aws.amazon.com/cloudformation/home#/stacks/quickcreate";

    private const int MaxConnectionIdLength = 47;

    private const string UnknownTrustedPrincipalNote =
        "This server does not know the principal to trust (Connections:ObjectStorage:TrustedPrincipalArn is unset). Use the AWS identity the server runs as; on an AWS Launch Stack install, the task role of the stack's server task definition.";

    private const string UnknownInstallationIdNote =
        "This server does not know its installation id (Connections:ObjectStorage:InstallationId is unset). On an AWS Launch Stack install, tag the role honua-installation with the stack's InstallationId output.";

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
        return TypedResults.Ok(ApiResponse<ObjectStorageSetupResponse>.CreateSuccess(SetupResponse(options, setup)));
    }

    internal static ObjectStorageSetupResponse SetupResponse(ObjectStorageConnectionOptions options, ObjectStorageConnectionSetup setup)
    {
        var trustedPrincipalArn = string.IsNullOrWhiteSpace(options.TrustedPrincipalArn) ? null : options.TrustedPrincipalArn.Trim();
        var installationId = InstallationId(options);
        var notes = new List<string>();
        if (trustedPrincipalArn is null)
        {
            notes.Add(UnknownTrustedPrincipalNote);
        }

        if (installationId is null)
        {
            notes.Add(UnknownInstallationIdNote);
        }

        return new ObjectStorageSetupResponse
        {
            ExternalId = setup.ExternalId,
            QuickCreateUrl = QuickCreateUrl(options, setup),
            RoleNamePrefix = ObjectStorageConnectionKinds.RoleNamePrefix,
            TrustedPrincipalArn = trustedPrincipalArn,
            InstallationId = installationId,
            UnknownValueNotes = notes,
        };
    }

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
            return MapBrowseProblem(ex);
        }
    }

    internal static IResult MapBrowseProblem(ImportObjectStoreException exception)
        => exception.Code switch
        {
            ImportObjectStoreProblems.NotFound => TypedResults.NotFound(ApiResponse<object>.Failure(exception.Message)),
            ImportObjectStoreProblems.Unavailable => ServiceUnavailable(exception.Message),
            _ => TypedResults.Json(
                ApiResponse<object>.Failure(exception.Message),
                SecureConnectionJsonContext.Default.ApiResponseObject,
                statusCode: StatusCodes.Status403Forbidden),
        };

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

    // Parameter names match the Launch Stack's connection-role.yaml, which names the role
    // honua-connection-<ConnectionId> and tags it with the installation id.
    internal static string? QuickCreateUrl(ObjectStorageConnectionOptions options, ObjectStorageConnectionSetup setup)
    {
        if (!Uri.TryCreate(options.QuickCreateTemplateUrl, UriKind.Absolute, out var template)
            || template.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(options.TrustedPrincipalArn)
            || InstallationId(options) is not { } installationId
            || !TemplatePrefixPattern().IsMatch(setup.Prefix))
        {
            return null;
        }

        var connectionId = ConnectionId(setup.Bucket);
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("templateURL", template.AbsoluteUri),
            new("stackName", ObjectStorageConnectionKinds.RoleNamePrefix + connectionId),
            new("param_BucketName", setup.Bucket),
            new("param_Prefix", setup.Prefix),
            new("param_ConnectionId", connectionId),
            new("param_InstallationRoleArn", options.TrustedPrincipalArn.Trim()),
            new("param_InstallationId", installationId),
            new("param_ExternalId", setup.ExternalId),
        };

        return QuickCreateBase + "?" + string.Join('&', parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"));
    }

    // The template accepts [a-z0-9][a-z0-9-]{0,46}, which keeps the role name within IAM's 64 characters.
    internal static string ConnectionId(string bucket)
    {
        var slug = bucket.Replace('.', '-');
        return slug[..Math.Min(MaxConnectionIdLength, slug.Length)];
    }

    // The template's Prefix AllowedPattern; a folder it would refuse gets no link, and the role is created by hand.
    [GeneratedRegex(@"^$|^[A-Za-z0-9!_.'()-][A-Za-z0-9!_.'()/-]{0,1022}/$", RegexOptions.CultureInvariant)]
    private static partial Regex TemplatePrefixPattern();

    private static string? InstallationId(ObjectStorageConnectionOptions options)
        => Guid.TryParse(options.InstallationId, out var installationId) ? installationId.ToString("D") : null;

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
