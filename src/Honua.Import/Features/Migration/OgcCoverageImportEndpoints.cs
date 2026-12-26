// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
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

internal static partial class OgcCoverageImportEndpoints
{
    public static void MapOgcCoverageImportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/import/ogc/coverages")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("OgcCoverageImport")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = group.MapPost("/import", HandleImportCoverages)
            .WithName("ImportOgcCoverages")
            .WithSummary("Plan or apply a GeoTIFF/COG coverage import using a slice-1 migration inventory");
    }

    private static async Task HandleImportCoverages(HttpContext context)
    {
        var cancellationToken = context.RequestAborted;

        var request = await MigrationRequestReader.ReadRequiredJsonAsync(
            context,
            OgcCoverageImportJsonContext.Default.OgcCoverageImportApiRequest,
            ex => Log.RequestDeserializationFailed(GetLogger(context), ex)).ConfigureAwait(false);
        if (request == null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.ServiceType))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "ServiceType is required.", StatusCodes.Status400BadRequest);
            return;
        }

        var validatedMode = await OgcCoverageImportRequestValidation.ValidateAndResolveModeAsync(
            context,
            new OgcCoverageImportValidationInput
            {
                ServiceUrl = request.ServiceUrl,
                HasInventory = request.Inventory != null,
                TimeoutSeconds = request.TimeoutSeconds,
                DryRun = request.DryRun,
                ApplyMode = request.ApplyMode,
                ApplyModeErrorMessage = "Non-dry-run OGC coverage imports require applyMode=true to acknowledge that GeoTIFF/COG coverage data will be written to the Honua raster store."
            })
            .ConfigureAwait(false);
        if (validatedMode is not { } mode)
        {
            return;
        }

        var (serviceUrl, dryRun, applyMode) = mode;

        var allowUnsafeLocalUrls = GeoServerImportExecutionSettings.ShouldAllowUnsafeLocalUrls(context.RequestServices);
        var allowedHostSuffixes = context.RequestServices.GetAllowedMigrationServiceHostSuffixes();
        var urlValidation = await OgcServiceUrlValidation.ValidateAsync(
            serviceUrl,
            allowUnsafeLocalUrls,
            allowedHostSuffixes,
            cancellationToken).ConfigureAwait(false);
        if (!urlValidation.IsValid)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                urlValidation.ErrorMessage!,
                StatusCodes.Status400BadRequest);
            return;
        }

        var importRequest = new OgcCoverageImportRequest
        {
            ServiceType = request.ServiceType,
            ServiceUrl = serviceUrl,
            Version = request.Version,
            Inventory = request.Inventory!,
            CoverageSelection = request.CoverageSelection ?? [],
            Targets = request.Targets ?? new Dictionary<string, OgcCoverageImportTarget>(StringComparer.Ordinal),
            ApplyMode = applyMode,
            DryRun = dryRun,
            TargetServiceName = request.TargetServiceName,
            Username = request.Username,
            Password = request.Password,
            TimeoutSeconds = request.TimeoutSeconds ?? 120,
            AllowUnsafeLocalUrls = allowUnsafeLocalUrls
        };

        try
        {
            var service = context.RequestServices.GetRequiredService<OgcCoverageImportService>();
            var result = await service.ImportAsync(importRequest, cancellationToken).ConfigureAwait(false);
            await InvalidateImportedLayersAsync(context.RequestServices, result.Records).ConfigureAwait(false);

            var response = CoverageImportFailureProblem.WhenNothingImported(context, result.Records)
                ?? Results.Json(result, OgcCoverageImportJsonContext.Default.OgcCoverageImportResult);
            await response.ExecuteAsync(context).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                ImportValidationErrorMessage.FromArgument(ex, "Invalid coverage import request."),
                StatusCodes.Status400BadRequest);
        }
        catch (HttpRequestException)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Failed to connect to coverage source service.",
                StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Coverage import timed out.",
                StatusCodes.Status504GatewayTimeout);
        }
    }

    internal static async Task InvalidateImportedLayersAsync(
        IServiceProvider services, IReadOnlyList<OgcCoverageImportRecord> records)
    {
        var cacheInvalidator = services.GetService<OutputCacheInvalidationService>();
        if (cacheInvalidator is null)
        {
            return;
        }

        foreach (var layerId in records
            .Where(static record => string.Equals(record.Action, "imported", StringComparison.Ordinal) && record.TargetLayerId.HasValue)
            .Select(static record => record.TargetLayerId!.Value)
            .Distinct())
        {
            await cacheInvalidator.InvalidateStorageLayerAsync(layerId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static ILogger<OgcCoverageImportEndpointsLog> GetLogger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILogger<OgcCoverageImportEndpointsLog>>();

    internal sealed class OgcCoverageImportEndpointsLog;

    private static partial class Log
    {
        [LoggerMessage(8130, LogLevel.Warning, "Failed to deserialize coverage import request")]
        public static partial void RequestDeserializationFailed(ILogger logger, Exception exception);
    }
}

internal sealed record OgcCoverageImportApiRequest
{
    public string? ServiceType { get; init; }

    public string? ServiceUrl { get; init; }

    public string? Version { get; init; }

    public MigrationSourceInventoryArtifact? Inventory { get; init; }

    public string[]? CoverageSelection { get; init; }

    public IReadOnlyDictionary<string, OgcCoverageImportTarget>? Targets { get; init; }

    public bool? DryRun { get; init; }

    public bool? ApplyMode { get; init; }

    public string? TargetServiceName { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public int? TimeoutSeconds { get; init; }
}
