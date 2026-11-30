// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Mobile.Auth;

internal static class MobileAuthEndpoints
{
    private const string DevelopmentRefreshToken = "refresh-token";
    private const string DevelopmentAccessToken = "live-image-test-bearer-token";
    private const int DefaultExpiresInSeconds = 3600;

    public static void MapMobileAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        _ = endpoints.MapGet("/api/v1/auth/session", GetSession)
            .WithName("GetAuthenticatedActorSession")
            .WithSummary("Get the authenticated actor used by Honua workflows")
            .WithTags("Auth")
            .Produces<AuthenticatedActorSession>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .CacheOutput(static policy => policy.NoCache())
            .RequireAuthorization();

        _ = endpoints.MapPost("/oauth/token", HandleRefreshToken)
            .WithName("RefreshMobileAuthToken")
            .WithSummary("Refresh a mobile runtime auth token")
            .WithTags("Mobile", "Auth")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .AllowAnonymous();
    }

    private static IResult GetSession(HttpContext context, IOptions<TenantContextOptions> tenantOptions)
    {
        ApplyNoStoreHeaders(context.Response);

        var actor = CanonicalSecurityActor.Resolve(context.User);
        if (actor is not { IsDurablyRevalidatable: true })
        {
            return StandardErrorHelpers.CreateForbidden(context, "A durable authenticated actor is required.");
        }

        var tenant = tenantOptions.Value;
        var personalActorId = actor.SubjectId is not null
            && !ServiceDataEditorAuthorization.IsAdminPrincipal(context)
            && !tenant.MultiTenantAdminRoles.Any(context.User.IsInRole)
            && IsVerifiedPersonalSession(context, actor)
                ? OwnerIdentityScope.TryResolvePrincipalBindingKey(context.User, tenant)
                : null;

        return Results.Json(
            new AuthenticatedActorSession(actor.ActorId, personalActorId),
            MobileAuthJsonContext.Default.AuthenticatedActorSession);
    }

    private static bool IsVerifiedPersonalSession(HttpContext context, CanonicalSecurityActorIdentity actor)
    {
        if (string.Equals(actor.AuthenticationScheme, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return actor.SubjectIssuer is not null && StudioAiInteractivePrincipal.IsInteractive(context.User);
        }

        return string.Equals(actor.AuthenticationScheme, PortalTokenIssuer.AuthSchemeName, StringComparison.OrdinalIgnoreCase)
            && CanonicalSecurityActor.FindStampedValue(context.User, OwnerIdentityScope.SubjectIssuerClaim) is not null
            && CanonicalSecurityActor.FindStampedValue(context.User, PortalTokenIssuer.PersonalSubjectClaim) == "true";
    }

    private static async Task<IResult> HandleRefreshToken(
        HttpContext context,
        [FromServices] IOptions<MobileAuthOptions> options,
        [FromServices] IHostEnvironment environment,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger(typeof(MobileAuthEndpoints));
        var request = await ReadRefreshRequestAsync(context).ConfigureAwait(false);
        if (request is null)
        {
            MobileAuthLog.RefreshRejected(logger, "invalid_request");
            return StandardErrorHelpers.CreateBadRequest(context, "Refresh token request body is required.");
        }

        var grantType = request.EffectiveGrantType?.Trim();
        if (!string.IsNullOrWhiteSpace(grantType) &&
            !string.Equals(grantType, "refresh_token", StringComparison.Ordinal))
        {
            MobileAuthLog.RefreshRejected(logger, "invalid_grant_type");
            return StandardErrorHelpers.CreateBadRequest(context, "Grant type is invalid.");
        }

        var providedRefreshToken = request.EffectiveRefreshToken?.Trim();
        if (string.IsNullOrWhiteSpace(providedRefreshToken))
        {
            MobileAuthLog.RefreshRejected(logger, "missing_refresh_token");
            return StandardErrorHelpers.CreateBadRequest(context, "Refresh token is required.");
        }

        var material = ResolveTokenMaterial(options.Value, environment);
        if (material is null)
        {
            MobileAuthLog.RefreshNotConfigured(logger);
            return StandardErrorHelpers.CreateServiceUnavailable(
                context,
                "Mobile auth refresh is not configured.");
        }

        if (!SecretEquals(providedRefreshToken, material.RefreshToken))
        {
            MobileAuthLog.RefreshRejected(logger, "invalid_refresh_token");
            return StandardErrorHelpers.CreateUnauthorized(context, "Refresh token is invalid.");
        }

        ApplyNoStoreHeaders(context.Response);
        MobileAuthLog.RefreshSucceeded(logger);

        return Results.Json(
            new MobileTokenRefreshResponse
            {
                AccessToken = material.AccessToken,
                RefreshToken = material.NextRefreshToken,
                TokenType = "Bearer",
                ExpiresIn = material.ExpiresInSeconds,
            },
            MobileAuthJsonContext.Default.MobileTokenRefreshResponse);
    }

    private static async Task<MobileTokenRefreshRequest?> ReadRefreshRequestAsync(HttpContext context)
    {
        if (context.Request.ContentLength == 0)
        {
            return null;
        }

        if (context.Request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsMalformedFormBody(ex))
            {
                return null;
            }

            return new MobileTokenRefreshRequest
            {
                RefreshToken = FirstValue(form["refreshToken"], form["refresh_token"]),
                GrantType = FirstValue(form["grantType"], form["grant_type"]),
            };
        }

        try
        {
            return await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    MobileAuthJsonContext.Default.MobileTokenRefreshRequest,
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A missing multipart boundary surfaces as InvalidDataException and a body that ends
    // before its closing boundary as IOException; both are client faults, not 500s. Form
    // size limits (InvalidDataException "... limit ... exceeded") and request-body limits
    // (BadHttpRequestException) still reach the shared exception mapper, which answers 413.
    private static bool IsMalformedFormBody(Exception exception) => exception switch
    {
        BadHttpRequestException => false,
        InvalidDataException invalidData => !(invalidData.Message.Contains("limit", StringComparison.OrdinalIgnoreCase)
            && invalidData.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase)),
        IOException => true,
        _ => false,
    };

    private static MobileTokenMaterial? ResolveTokenMaterial(MobileAuthOptions options, IHostEnvironment environment)
    {
        // Static token pairs support development fixtures only.
        if (!IsDevelopmentLike(environment))
        {
            return null;
        }

        var refreshToken = NullIfWhiteSpace(options.RefreshToken);
        var accessToken = NullIfWhiteSpace(options.AccessToken);
        var nextRefreshToken = NullIfWhiteSpace(options.NextRefreshToken) ?? refreshToken;
        var expiresInSeconds = options.ExpiresInSeconds > 0
            ? options.ExpiresInSeconds
            : DefaultExpiresInSeconds;

        if (refreshToken is null || accessToken is null)
        {
            if (!options.EnableDevelopmentTokenFallback)
            {
                return null;
            }

            refreshToken = DevelopmentRefreshToken;
            accessToken = DevelopmentAccessToken;
            nextRefreshToken = DevelopmentRefreshToken;
            expiresInSeconds = DefaultExpiresInSeconds;
        }

        return new MobileTokenMaterial(
            refreshToken,
            accessToken,
            nextRefreshToken ?? refreshToken,
            expiresInSeconds);
    }

    private static bool IsDevelopmentLike(IHostEnvironment environment)
        => environment.IsDevelopment() ||
           environment.IsEnvironment("Test") ||
           environment.IsEnvironment("IntegrationTest");

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FirstValue(params Microsoft.Extensions.Primitives.StringValues[] values)
        => values
            .Select(value => value.FirstOrDefault())
            .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate));

    private static bool SecretEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);

        return providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private static void ApplyNoStoreHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
    }

    private sealed record MobileTokenMaterial(
        string RefreshToken,
        string AccessToken,
        string NextRefreshToken,
        int ExpiresInSeconds);
}

internal sealed class MobileAuthOptions
{
    public const string SectionName = "Mobile:Auth";

    public string? RefreshToken { get; set; }

    public string? AccessToken { get; set; }

    public string? NextRefreshToken { get; set; }

    public int ExpiresInSeconds { get; set; } = 3600;

    public bool EnableDevelopmentTokenFallback { get; set; } = true;
}

internal sealed class MobileTokenRefreshRequest
{
    public string? RefreshToken { get; init; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshTokenSnakeCase { get; init; }

    public string? GrantType { get; init; }

    [JsonPropertyName("grant_type")]
    public string? GrantTypeSnakeCase { get; init; }

    [JsonIgnore]
    public string? EffectiveRefreshToken => RefreshToken ?? RefreshTokenSnakeCase;

    [JsonIgnore]
    public string? EffectiveGrantType => GrantType ?? GrantTypeSnakeCase;
}

internal sealed class MobileTokenRefreshResponse
{
    public required string AccessToken { get; init; }

    public required string RefreshToken { get; init; }

    public required string TokenType { get; init; }

    public required int ExpiresIn { get; init; }
}

internal sealed record AuthenticatedActorSession(string ActorId, string? PersonalActorId);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(AuthenticatedActorSession))]
[JsonSerializable(typeof(MobileTokenRefreshRequest))]
[JsonSerializable(typeof(MobileTokenRefreshResponse))]
internal sealed partial class MobileAuthJsonContext : JsonSerializerContext
{
}

internal static partial class MobileAuthLog
{
    [LoggerMessage(
        EventId = 9240,
        Level = LogLevel.Information,
        Message = "Mobile auth token refresh succeeded.")]
    public static partial void RefreshSucceeded(ILogger logger);

    [LoggerMessage(
        EventId = 9241,
        Level = LogLevel.Warning,
        Message = "Mobile auth token refresh rejected. Reason={Reason}")]
    public static partial void RefreshRejected(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 9242,
        Level = LogLevel.Warning,
        Message = "Mobile auth token refresh is not configured.")]
    public static partial void RefreshNotConfigured(ILogger logger);
}
