// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;

namespace Honua.Migration;

internal static partial class OgcWfsImportEndpoints
{
    public static void MapOgcWfsImportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/import/ogc-wfs")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("OgcWfsImport")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = group.MapPost("/start", HandleStartImport)
            .WithName("StartOgcWfsImport")
            .WithSummary("Page features from a WFS source into Honua PostGIS and produce an initial migration manifest");
    }

    private static async Task HandleStartImport(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;

        var request = await MigrationRequestReader.ReadRequiredJsonAsync(
            context,
            OgcWfsImportJsonContext.Default.OgcWfsImportApiRequest,
            ex => Log.RequestDeserializationFailed(GetLogger(context), ex)).ConfigureAwait(false);
        if (request == null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "serviceUrl is required.", StatusCodes.Status400BadRequest);
            return;
        }

        var isDryRun = request.DryRun ?? false;
        var isApplyMode = request.ApplyMode ?? false;
        if (!isDryRun && !isApplyMode)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Non-dry-run WFS imports require applyMode=true to acknowledge that the reviewed migration manifest will copy features into Honua PostGIS.",
                StatusCodes.Status400BadRequest);
            return;
        }

        var pageSize = request.PageSize ?? 1000;
        if (pageSize <= 0)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "pageSize must be greater than zero.", StatusCodes.Status400BadRequest);
            return;
        }

        pageSize = OgcWfsImportRequest.ClampPageSize(pageSize);

        if (MigrationTimeoutValidation.Validate(request.RequestTimeoutSeconds, "requestTimeoutSeconds") is { } timeoutError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, timeoutError, StatusCodes.Status400BadRequest);
            return;
        }

        var timeoutSeconds = request.RequestTimeoutSeconds ?? 120;

        if (!ImportValidationHelpers.IsPermittedTargetSchema(request.TargetSchema, context.RequestServices))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                ImportTargetSchemaPolicy.NotOperationalSchemaMessage,
                StatusCodes.Status400BadRequest);
            return;
        }

        var allowUnsafeLocalUrls = GeoServerImportExecutionSettings.ShouldAllowUnsafeLocalUrls(context.RequestServices);
        var allowedHostSuffixes = context.RequestServices.GetAllowedMigrationServiceHostSuffixes();
        var validation = await OgcServiceUrlValidation.ValidateAsync(
            request.ServiceUrl,
            allowUnsafeLocalUrls,
            allowedHostSuffixes,
            cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            await AdminResponseWriter.WriteErrorAsync(context, validation.ErrorMessage!, StatusCodes.Status400BadRequest);
            return;
        }

        if (DescribeUnusableMove(request) is { } moveError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, moveError, StatusCodes.Status400BadRequest);
            return;
        }

        var importService = context.RequestServices.GetRequiredService<IOgcWfsImportService>();

        OgcWfsImportResult result;
        try
        {
            result = await importService.ImportFeaturesAsync(
                new OgcWfsImportRequest
                {
                    ServiceUrl = request.ServiceUrl,
                    Version = request.Version,
                    Username = request.Username,
                    Password = request.Password,
                    FeatureTypeNames = request.FeatureTypeNames,
                    TargetSchema = request.TargetSchema,
                    OverwriteExisting = request.OverwriteExisting ?? false,
                    MovedFromServiceUrl = request.MovedFromServiceUrl,
                    DryRun = isDryRun,
                    ApplyMode = isApplyMode,
                    TargetSrid = request.TargetSrid,
                    PageSize = pageSize,
                    RequestTimeoutSeconds = timeoutSeconds,
                    AllowUnsafeLocalUrls = allowUnsafeLocalUrls
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "WFS import was canceled by the operator.",
                StatusCodes.Status499ClientClosedRequest);
            return;
        }
        catch (ArgumentException ex)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                ImportValidationErrorMessage.FromArgument(ex, "Invalid WFS import request."),
                StatusCodes.Status400BadRequest);
            return;
        }

        if (!result.Success && TryFailureStatusCode(result) is { } failureStatusCode)
        {
            await Results.Json(result, OgcWfsImportJsonContext.Default.OgcWfsImportResult,
                    statusCode: failureStatusCode)
                .ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await Results.Json(result, OgcWfsImportJsonContext.Default.OgcWfsImportResult).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static string? DescribeUnusableMove(OgcWfsImportApiRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MovedFromServiceUrl))
        {
            return null;
        }

        if (!IsHttpUrl(request.MovedFromServiceUrl))
        {
            return "movedFromServiceUrl must be an absolute HTTP or HTTPS URL.";
        }

        return request.OverwriteExisting == true
            ? null
            : "movedFromServiceUrl requires overwriteExisting=true, because it replaces the tables filled from that address.";
    }

    private static bool IsHttpUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static int? TryFailureStatusCode(OgcWfsImportResult result)
    {
        if (result.ErrorCode is ImportTableOwnershipException.Code or ImportFailureCodes.TargetHasDependencies
            or WfsTargetTableTakenException.Code or WfsPublishedContractException.Code)
        {
            return StatusCodes.Status409Conflict;
        }

        if (result.ErrorCode == ImportFailureCodes.PublishedLayerNotRefreshed)
        {
            return StatusCodes.Status500InternalServerError;
        }

        if (result.PartiallySucceeded)
        {
            return null;
        }

        return result.FeatureTypesSkipped > 0 && result.FeatureTypesImported == 0
            ? StatusCodes.Status422UnprocessableEntity
            : StatusCodes.Status502BadGateway;
    }

    private static ILogger<OgcWfsImportEndpointsLog> GetLogger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILogger<OgcWfsImportEndpointsLog>>();

    internal sealed class OgcWfsImportEndpointsLog;

    private static partial class Log
    {
        [LoggerMessage(8100, LogLevel.Warning, "Failed to deserialize WFS import request")]
        public static partial void RequestDeserializationFailed(ILogger logger, Exception exception);
    }
}

internal sealed record OgcWfsImportApiRequest
{
    public string? ServiceUrl { get; init; }

    public string? Version { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public string[]? FeatureTypeNames { get; init; }

    public string? TargetSchema { get; init; }

    public bool? OverwriteExisting { get; init; }

    public string? MovedFromServiceUrl { get; init; }

    public bool? DryRun { get; init; }

    public bool? ApplyMode { get; init; }

    public int? TargetSrid { get; init; }

    public int? PageSize { get; init; }

    public int? RequestTimeoutSeconds { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OgcWfsImportApiRequest))]
[JsonSerializable(typeof(OgcWfsImportResult))]
[JsonSerializable(typeof(OgcWfsImportedFeatureType))]
[JsonSerializable(typeof(OgcWfsImportedFeatureType[]))]
[JsonSerializable(typeof(IReadOnlyList<OgcWfsImportedFeatureType>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class OgcWfsImportJsonContext : JsonSerializerContext
{
}
