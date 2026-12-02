// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Honua.Server.Features.HealthCheck;

// Serves admin-only JSON diagnostics on /healthz/deep while keeping anonymous and plain-text
// probes unchanged and secret-free.
internal static class DeepHealthDiagnosticsWriter
{
    public static async Task<bool> TryWriteAdminDiagnosticsAsync(
        HttpContext context,
        ReadinessResult probeResult)
    {
        var explicitFormat = string.Equals(
            context.Request.Query["format"],
            "json",
            StringComparison.OrdinalIgnoreCase);
        if (!explicitFormat && !ExplicitlyAcceptsJson(context.Request.Headers.Accept))
        {
            return false;
        }

        if (!await IsAdminAuthorizedAsync(context).ConfigureAwait(false))
        {
            if (!explicitFormat)
            {
                return false;
            }

            WriteUnauthorized(context);
            return true;
        }

        var healthCheckService = context.RequestServices.GetService<HealthCheckService>();
        var report = healthCheckService is not null
            ? await healthCheckService.CheckHealthAsync(context.RequestAborted).ConfigureAwait(false)
            : null;

        await WriteJsonResponseAsync(context, probeResult, BuildResponse(probeResult, report)).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> IsAdminAuthorizedAsync(HttpContext context)
    {
        var authorization = context.RequestServices.GetService<IAuthorizationService>();
        if (authorization is null)
        {
            return false;
        }

        var result = await authorization.AuthorizeAsync(
            context.User,
            resource: null,
            AuthenticationExtensions.AdminPolicy).ConfigureAwait(false);
        return result.Succeeded;
    }

    private static void WriteUnauthorized(HttpContext context)
    {
        context.Response.StatusCode = context.User.Identity?.IsAuthenticated == true
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;
        context.Response.Headers.CacheControl = "no-store";
    }

    private static async Task WriteJsonResponseAsync(
        HttpContext context,
        ReadinessResult probeResult,
        DeepHealthDiagnosticsResponse response)
    {
        context.Response.StatusCode = probeResult.StatusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        if (!probeResult.IsReady && probeResult.ReasonCode is { } reasonCode)
        {
            context.Response.Headers[ReadinessReasonCodes.HeaderName] = reasonCode;
        }

        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            response,
            HealthJsonContext.Default.DeepHealthDiagnosticsResponse,
            context.RequestAborted).ConfigureAwait(false);
    }

    private static DeepHealthDiagnosticsResponse BuildResponse(
        ReadinessResult probeResult,
        HealthReport? report)
    {
        var checks = new Dictionary<string, DeepHealthCheckEntryResponse>(StringComparer.Ordinal);
        if (report is not null)
        {
            foreach (var (name, entry) in report.Entries)
            {
                checks[name] = new DeepHealthCheckEntryResponse
                {
                    Status = entry.Status.ToString(),
                    Description = entry.Description,
                    Data = ProductionMonitoringEndpoints.SanitizeHealthCheckData(entry.Data),
                };
            }
        }

        return new DeepHealthDiagnosticsResponse
        {
            Timestamp = DateTimeOffset.UtcNow,
            Status = probeResult.IsReady ? "ready" : "not_ready",
            ChecksStatus = report?.Status.ToString() ?? "Unknown",
            Checks = checks,
        };
    }

    private static bool ExplicitlyAcceptsJson(Microsoft.Extensions.Primitives.StringValues acceptValues)
    {
        if (acceptValues.Count == 0)
        {
            return false;
        }

        foreach (var raw in acceptValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(','))
            {
                if (MediaTypeHeaderValue.TryParse(part.Trim(), out var parsed)
                    && string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
