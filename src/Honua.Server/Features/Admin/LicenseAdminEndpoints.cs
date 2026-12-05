// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static class LicenseAdminEndpoints
{
    internal sealed class LicenseAdminEndpointsLog;

    public static void MapLicenseAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/license")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "License")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var status = AdminHttpOperationRouteBinding.ForOperate("admin.license.status", "/license");
        group.MapMethods(status.RoutePattern, status.Methods, HandleGetLicenseStatus)
            .WithAdminOperation(status.Definition)
            .WithDisplayName("Get License Status")
            .Produces<ApiResponse<LicenseStatusResponse>>();

        group.MapGet("/features", HandleGetEntitlements)
            .WithDisplayName("Get License Feature Entitlements")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ApiResponse<LicenseEntitlementsResponse>>();

        var upload = AdminHttpOperationRouteBinding.ForOperate("admin.license.upload", "/license");
        group.MapMethods(upload.RoutePattern, upload.Methods, HandleUploadLicense)
            .WithAdminOperation(upload.Definition)
            .WithDisplayName("Upload License File")
            .Produces<ApiResponse<LicenseUploadResponse>>()
            .Produces<ApiResponse<LicenseUploadResponse>>(StatusCodes.Status400BadRequest);
    }

    private static IResult HandleGetLicenseStatus(
        [FromServices] ILicenseEntitlementService entitlementService,
        [FromServices] IOptions<LicenseOptions> licenseOptions,
        [FromServices] ILogger<LicenseAdminEndpointsLog> logger)
    {
        AdminLog.LicenseStatusQueried(logger);

        var snapshot = entitlementService.GetSnapshot();
        var status = new LicenseStatus(
            snapshot.Edition,
            snapshot.IsValid,
            snapshot.ExpiresAt,
            snapshot.LicensedTo,
            snapshot.ValidationState,
            snapshot.LicenseId,
            snapshot.IssuedAt,
            snapshot.Entitlements)
        {
            Mode = snapshot.Mode,
            LastVerifiedAt = snapshot.LastVerifiedAt,
            InGracePeriod = snapshot.InGracePeriod,
            GraceDeadline = snapshot.GraceDeadline,
            GraceReason = snapshot.GraceReason,
        };

        var response = LicenseStatusResponseMapper.FromStatus(
            status,
            licenseOptions.Value.ExpiryWarningDays);

        return Results.Json(
            ApiResponse<LicenseStatusResponse>.CreateSuccess(response),
            LicenseAdminJsonContext.Default.ApiResponseLicenseStatusResponse);
    }

    private static IResult HandleGetEntitlements(
        [FromServices] ILicenseEntitlementService entitlementService,
        [FromServices] ILogger<LicenseAdminEndpointsLog> logger)
    {
        AdminLog.LicenseEntitlementsQueried(logger);

        var snapshot = entitlementService.GetSnapshot();
        var features = FeatureCatalog.All.Select(f => new FeatureEntitlementItem
        {
            Key = f.Key,
            DisplayName = f.DisplayName,
            Category = f.Category,
            IsEnabled = snapshot.HasEntitlement(f.Key),
            MinimumEdition = f.MinimumEdition.ToString(),
            UpgradeRequired = !snapshot.HasEntitlement(f.Key)
        }).ToArray();

        var response = new LicenseEntitlementsResponse
        {
            Edition = snapshot.EditionName,
            Features = features
        };

        return Results.Json(
            ApiResponse<LicenseEntitlementsResponse>.CreateSuccess(response),
            LicenseAdminJsonContext.Default.ApiResponseLicenseEntitlementsResponse);
    }

    private static async Task<IResult> HandleUploadLicense(
        [FromServices] ILicenseStatusProvider licenseProvider,
        [FromServices] ILogger<LicenseAdminEndpointsLog> logger,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        AdminLog.LicenseUploadAttempted(logger);

        var result = await licenseProvider.UploadLicenseAsync(
            context.Request.Body, cancellationToken).ConfigureAwait(false);

        var response = new LicenseUploadResponse
        {
            Success = result.Success,
            Message = result.Message
        };

        if (!result.Success)
        {
            return Results.Json(
                new ApiResponse<LicenseUploadResponse> { Success = false, Data = response },
                LicenseAdminJsonContext.Default.ApiResponseLicenseUploadResponse,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Json(
            ApiResponse<LicenseUploadResponse>.CreateSuccess(response),
            LicenseAdminJsonContext.Default.ApiResponseLicenseUploadResponse);
    }
}
