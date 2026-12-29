// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.RegularExpressions;
using Honua.Core.Features.AuditLog.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication.ClientCertificates;

internal sealed partial class ClientCertificateEnforcementMiddleware(
    RequestDelegate next,
    ClientCertificateExtractor extractor,
    IClientCertificateValidator validator,
    IOptionsMonitor<ClientCertificateAuthenticationOptions> options,
    ILogger<ClientCertificateEnforcementMiddleware> logger)
{
    private readonly RequestDelegate _next = next;
    private readonly ClientCertificateExtractor _extractor = extractor;
    private readonly IClientCertificateValidator _validator = validator;
    private readonly IOptionsMonitor<ClientCertificateAuthenticationOptions> _options = options;
    private readonly ILogger<ClientCertificateEnforcementMiddleware> _logger = logger;

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            await InvokeCoreAsync(context).ConfigureAwait(false);
        }
        finally
        {
            DisposeForwardedCertificate(context);
        }
    }

    private async Task InvokeCoreAsync(HttpContext context)
    {
        var options = _options.CurrentValue;
        if (options.Mode == ClientCertificateAuthenticationMode.Disabled)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var isRequired = IsRequiredForRequest(context, options);
        var extraction = _extractor.Extract(context);
        if (extraction.ErrorCode.HasValue)
        {
            var result = ClientCertificateValidationResult.Failure(
                extraction.ErrorCode.Value,
                extraction.ErrorDetail ?? "The client certificate could not be extracted.",
                environmentId: options.EnvironmentId);
            await RejectAsync(context, result).ConfigureAwait(false);
            return;
        }

        if (!extraction.HasCertificate)
        {
            if (!isRequired)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var result = ClientCertificateValidationResult.Failure(
                ClientCertificateValidationErrorCode.MissingCertificate,
                "A client certificate is required for this request.",
                environmentId: options.EnvironmentId);
            await RejectAsync(context, result).ConfigureAwait(false);
            return;
        }

        var validation = await _validator.ValidateAsync(extraction.Certificate, context.RequestAborted).ConfigureAwait(false);
        context.Items[ClientCertificateHttpContextItems.ValidationResult] = validation;
        if (!validation.Succeeded)
        {
            await RejectAsync(context, validation).ConfigureAwait(false);
            return;
        }

        if (isRequired && IsAdminRequest(context, options) && validation.Principal?.IsInRole("admin") != true)
        {
            var forbidden = validation with
            {
                Succeeded = false,
                ErrorCode = ClientCertificateValidationErrorCode.InsufficientRbac,
                Detail = "The client certificate principal is not authorized for the admin surface.",
            };
            await RejectAsync(context, forbidden).ConfigureAwait(false);
            return;
        }

        // Project the validated certificate principal only when no explicit credential is present,
        // so a failed explicit Bearer/API-key/session request cannot fall back to an ambient mTLS
        // principal, and run claims transformation before exposing it to downstream surfaces.
        if (validation.Principal is not null)
        {
            if (!HasExplicitRequestCredentials(context))
            {
                context.User = await TransformValidatedPrincipalAsync(context, validation.Principal)
                    .ConfigureAwait(false);
            }

            ClientCertificateAuthenticationLog.AuthenticationSucceeded(_logger, validation.ProfileId, validation.EnvironmentId);
            await ClientCertificateAudit.RecordAuthenticationAsync(
                context,
                validation,
                "mtls.login.success",
                AuditOutcome.Success).ConfigureAwait(false);
            await ClientCertificateExpirationWarning.TryRecordAsync(context, validation, _logger).ConfigureAwait(false);
        }

        await _next(context).ConfigureAwait(false);
    }

    private static bool HasExplicitRequestCredentials(HttpContext context)
        => ScopedJobAuthentication.HasCandidate(context)
           || !string.IsNullOrEmpty(context.Request.Headers.Authorization.FirstOrDefault())
           || context.Request.Headers.ContainsKey("X-API-Key")
           || context.Request.Cookies.ContainsKey(AdminAuthSessionStore.AuthSessionCookieName);

    private static async Task<ClaimsPrincipal> TransformValidatedPrincipalAsync(
        HttpContext context,
        ClaimsPrincipal principal)
    {
        var transformations = context.RequestServices?.GetServices<IClaimsTransformation>();
        if (transformations is null)
        {
            return principal;
        }

        var current = principal;
        foreach (var transformation in transformations)
        {
            current = await transformation.TransformAsync(current).ConfigureAwait(false);
        }

        return current;
    }

    private static void DisposeForwardedCertificate(HttpContext context)
    {
        if (context.Items.TryGetValue(ClientCertificateHttpContextItems.ExtractionResult, out var value) &&
            value is ClientCertificateExtractionResult { Source: ClientCertificateSource.ForwardedHeader } extraction)
        {
            extraction.Certificate?.Dispose();
        }
    }

    private async Task RejectAsync(HttpContext context, ClientCertificateValidationResult result)
    {
        var errorCode = result.ErrorCode ?? ClientCertificateValidationErrorCode.MissingCertificate;
        ClientCertificateAuthenticationLog.AuthenticationFailed(
            _logger,
            ClientCertificateErrorCodes.ToStableCode(errorCode),
            result.ProfileId,
            result.EnvironmentId);
        await ClientCertificateAudit.RecordAuthenticationAsync(
            context,
            result,
            "mtls.login.failure",
            errorCode == ClientCertificateValidationErrorCode.InsufficientRbac
                ? AuditOutcome.Denied
                : AuditOutcome.Failure).ConfigureAwait(false);

        await ClientCertificateProblemDetails.Create(context, result)
            .ExecuteAsync(context)
            .ConfigureAwait(false);
    }

    private static bool IsRequiredForRequest(
        HttpContext context,
        ClientCertificateAuthenticationOptions options)
        => options.Mode switch
        {
            ClientCertificateAuthenticationMode.RequiredForAdmin => IsAdminRequest(context, options),
            // RequiredForNative names the native HTTP/2 transport, so browser gRPC-Web stays on its
            // ordinary credentials; RequiredForEnvironment has no transport exemption.
            ClientCertificateAuthenticationMode.RequiredForNative =>
                !IsGrpcWebRequest(context) && IsProtectedGrpcRequest(context, options),
            ClientCertificateAuthenticationMode.RequiredForEnvironment =>
                IsAdminRequest(context, options) || IsProtectedGrpcRequest(context, options),
            _ => false,
        };

    private static bool IsAdminRequest(HttpContext context, ClientCertificateAuthenticationOptions options)
    {
        if (!context.Request.Path.HasValue)
        {
            return false;
        }

        // Classify the admin surface independently of how the API version segment is
        // spelled. Admin groups are mapped as /api/v{version:apiVersion}/admin and
        // URL-segment versioning accepts /api/v1/admin, /api/v1.0/admin, ... so a literal
        // prefix match alone let /api/v1.0/admin skip RequiredForAdmin entirely. The
        // matched endpoint's route template is authoritative when routing has already run;
        // the version-agnostic path match covers requests evaluated before endpoint
        // selection. The configured prefix list stays an additional opt-in.
        if (IsAdminRouteEndpoint(context.GetEndpoint()) ||
            VersionedAdminPathRegex().IsMatch(context.Request.Path.Value!))
        {
            return true;
        }

        var normalizedPath = NormalizeApiVersionSegment(context.Request.Path);
        return options.ProtectedAdminPathPrefixes.Any(prefix =>
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return false;
            }

            var normalizedPrefix = NormalizeApiVersionSegment(new PathString(prefix.TrimEnd('/')));
            return context.Request.Path.StartsWithSegments(new PathString(prefix.TrimEnd('/'))) ||
                normalizedPath.StartsWithSegments(normalizedPrefix);
        });
    }

    private static bool IsAdminRouteEndpoint(Endpoint? endpoint)
        => endpoint is RouteEndpoint { RoutePattern.RawText: { } rawText } &&
            VersionedAdminPathRegex().IsMatch(rawText);

    private static PathString NormalizeApiVersionSegment(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return path;
        }

        var match = ApiVersionSegmentRegex().Match(value);
        return match.Success
            ? new PathString("/api/v" + match.Groups["major"].Value + value[match.Length..])
            : path;
    }

    // Matches /api/v{anything}/admin for both request paths (/api/v1.0/admin/...) and
    // route templates (api/v{version:apiVersion}/admin/...).
    [GeneratedRegex("^/?api/v[^/]+/admin(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex VersionedAdminPathRegex();

    [GeneratedRegex("^/api/v(?<major>[0-9]+)(?:\\.0+)*(?=/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex ApiVersionSegmentRegex();

    private static bool IsProtectedGrpcRequest(HttpContext context, ClientCertificateAuthenticationOptions options)
    {
        var path = context.Request.Path.Value;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var services = options.ProtectedGrpcServices.Length == 0
            ? ClientCertificateDefaults.ProtectedGrpcServices
            : options.ProtectedGrpcServices;
        return services.Any(service =>
            !string.IsNullOrWhiteSpace(service) &&
            path.StartsWith($"/{service.Trim('/')}/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGrpcWebRequest(HttpContext context)
    {
        // UseGrpcWeb runs ahead of this middleware and rewrites Content-Type from
        // application/grpc-web* to application/grpc, so the captured pre-rewrite flag is
        // the authoritative signal. Fall back to the live request only when the capture
        // middleware was not registered (defensive; unit tests still drive this path).
        // Both paths gate on Content-Type only because that is what UseGrpcWeb uses to
        // protocol-detect gRPC-Web; trusting a client-supplied X-Grpc-Web header would
        // let an unauthenticated caller bypass required native mTLS.
        if (context.Items.TryGetValue(ClientCertificateHttpContextItems.OriginalGrpcWebRequest, out var value) &&
            value is bool wasGrpcWeb)
        {
            return wasGrpcWeb;
        }

        var contentType = context.Request.ContentType;
        return !string.IsNullOrWhiteSpace(contentType) &&
            contentType.StartsWith("application/grpc-web", StringComparison.OrdinalIgnoreCase);
    }
}

internal static class ClientCertificateDefaults
{
    public static readonly string[] ProtectedGrpcServices =
    [
        "geospatial.v1.FeatureService",
        "geospatial.v1.ProcessService",
        "geospatial.v1.SpecService"
    ];
}
