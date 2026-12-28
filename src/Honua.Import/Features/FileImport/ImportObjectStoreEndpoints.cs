// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    internal const string RawSourceRefusedMessage =
        "sourceUri and assumeRoleArn are not accepted. Import through a connection with connectionId and key.";

    private static async Task HandleImportFileFromObjectStore(HttpContext context, string? appendOnceId)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await HandlePostMethodNotAllowed(context);
            return;
        }

        CancellationToken cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        if (!await AuthorizeAnyImportMutationAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!PlatformAdminAuthorization.IsAuthorized(
                context.User,
                context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Object storage imports require platform administrator authority.",
                StatusCodes.Status403Forbidden);
            return;
        }

        var body = await ImportRequestFields.ReadJsonAsync(context, ImportJsonContext.Default.ImportObjectStoreImportRequest, cancellationToken);
        if (body.Error is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, body.Error, body.StatusCode);
            return;
        }

        var request = body.Value!;
        if (!await AuthorizeImportMutationAsync(context, request.LoadMode.ToLoadMode(), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (request.SourceUri is not null || request.AssumeRoleArn is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, RawSourceRefusedMessage, StatusCodes.Status400BadRequest);
            return;
        }

        if (request.ConnectionId is not { } connectionId || connectionId == Guid.Empty || string.IsNullOrWhiteSpace(request.Key))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "connectionId and key are required", StatusCodes.Status400BadRequest);
            return;
        }

        if (string.IsNullOrWhiteSpace(request.TableName))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Table name is required", StatusCodes.Status400BadRequest);
            return;
        }

        if (!ImportValidationHelpers.IsValidTableName(request.TableName))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Invalid table name. Use only letters, numbers, and underscores.",
                StatusCodes.Status400BadRequest);
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.TargetSchema) &&
            !ImportValidationHelpers.IsValidSchemaName(request.TargetSchema))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Invalid target schema. Use only letters, numbers, and underscores.",
                StatusCodes.Status400BadRequest);
            return;
        }

        if (!ImportValidationHelpers.IsPermittedTargetSchema(request.TargetSchema, context.RequestServices))
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                ImportTargetSchemaPolicy.NotOperationalSchemaMessage,
                StatusCodes.Status400BadRequest);
            return;
        }

        var resolution = await context.RequestServices.GetRequiredService<IObjectStorageConnectionResolver>()
            .ResolveObjectAsync(connectionId, request.Key, cancellationToken).ConfigureAwait(false);
        if (!resolution.Succeeded)
        {
            await WriteResolutionFailureAsync(context, resolution, cancellationToken).ConfigureAwait(false);
            return;
        }

        var importService = context.RequestServices.GetRequiredService<IFileImportService>();
        var admission = await ImportObjectStoreCoordinator.EvaluateAsync(
            new ImportObjectStoreCoordinator.Command
            {
                Location = ImportObjectLocation.From(resolution),
                TableName = request.TableName,
                TargetSchema = request.TargetSchema,
                SourceSrid = request.SourceSrid,
                DatumTransformationWkid = request.DatumTransformationWkid,
                DatumTransformationName = request.DatumTransformationName,
                CoordinateEpoch = request.CoordinateEpoch,
                TargetSrid = request.TargetSrid,
                SourceLayer = string.IsNullOrWhiteSpace(request.SourceLayer) ? null : request.SourceLayer.Trim(),
                LoadMode = request.LoadMode.ToLoadMode(),
                KeyField = ImportEndpoints.NormalizeKeyField(request.KeyField),
                OperationInstanceId = ReadLineageHeader(context, "X-Honua-Operation-Instance-Id"),
                CorrelationId = context.TraceIdentifier,
                AuditId = ReadLineageHeader(context, "X-Honua-Audit-Id"),
                ProposalId = ReadLineageHeader(context, "X-Honua-Proposal-Id"),
            },
            new ImportObjectStoreCoordinator.Host
            {
                Limits = importService.Limits,
                Reader = context.RequestServices.GetService<IImportObjectStoreReader>(),
                CanAcceptBackground = CanAcceptBackgroundImports(context.RequestServices),
                DetectFormat = importService.DetectFormat,
                MaxScanBytes = context.RequestServices.GetService<IOptions<FileUploadSecurityOptions>>()?.Value.MaxSecurityScanSizeBytes,
            },
            cancellationToken).ConfigureAwait(false);

        if (admission.Problem is not null)
        {
            await ImportObjectStoreAudit.TryRecordAsync(
                context,
                admission.ToAudit(admission.Outcome),
                cancellationToken).ConfigureAwait(false);
            await WriteObjectStoreProblemAsync(context, admission.Problem).ConfigureAwait(false);
            return;
        }

        var importRequest = ImportRequester.Attach(context, admission.Request! with
        {
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
        });
        try
        {
            if (admission.Background)
            {
                var jobService = context.RequestServices.GetRequiredService<IImportJobService>();
                var jobId = await jobService.QueueImportAsync(importRequest, admission.SizeBytes ?? 0, cancellationToken)
                    .ConfigureAwait(false);
                ImportIdempotency.FinishDespiteDisconnect(context);
                cancellationToken = CancellationToken.None;
                await ImportObjectStoreAudit.TryRecordAsync(
                    context,
                    admission.ToAudit(ImportObjectStoreAudit.Queued, jobId),
                    cancellationToken).ConfigureAwait(false);
                var response = new BackgroundImportResponse
                {
                    JobId = jobId,
                    Message = "File queued for background processing",
                    StatusUrl = $"/api/v1/admin/import/jobs/{jobId}",
                    CancelUrl = $"/api/v1/admin/import/jobs/{jobId}/cancel",
                    OperationInstanceId = importRequest.OperationInstanceId,
                    CorrelationId = importRequest.CorrelationId,
                    AuditId = importRequest.AuditId,
                    ProposalId = importRequest.ProposalId,
                };
                await Results.Json(
                    response,
                    ImportJsonContext.Default.BackgroundImportResponse,
                    statusCode: StatusCodes.Status202Accepted).ExecuteAsync(context);
                return;
            }

            // The request names the object, not its content: a replaced object is another append.
            var contentAppendId = appendOnceId is null ? null : $"{appendOnceId}:{admission.ETag}";
            var importResult = await importService
                .ImportFileAsync(importRequest with { AppendOnceId = contentAppendId }, cancellationToken).ConfigureAwait(false);
            importResult = importResult with
            {
                SourceKind = importRequest.SourceKind,
                SourceUrl = importRequest.SourceUrl,
            };
            if (importResult.Success)
            {
                ImportIdempotency.FinishDespiteDisconnect(context);
                cancellationToken = CancellationToken.None;
                var snapshotSchema = string.IsNullOrWhiteSpace(importResult.Schema)
                    ? importRequest.TargetSchema
                    : importResult.Schema;
                var snapshotTable = string.IsNullOrWhiteSpace(importResult.PhysicalTableName)
                    ? ImportedTableNames.Current(importRequest.TableName)
                    : importResult.PhysicalTableName;
                if (!await RefreshPublishedSnapshotAsync(context, snapshotSchema, snapshotTable, cancellationToken)
                        .ConfigureAwait(false))
                {
                    importResult = ImportFailureCodes.WithPublishedLayerNotRefreshed(importResult);
                    var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
                    await ImportedSnapshotRefresher.RecordPublishedLayerNotRefreshedAsync(
                        new(context.RequestServices, exception => Log.SnapshotRefreshFailed(logger, snapshotTable, exception)),
                        importResult,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            await ImportObjectStoreAudit.TryRecordAsync(
                context,
                admission.ToAudit(importResult.Success ? ImportObjectStoreAudit.Succeeded : ImportObjectStoreAudit.Failed),
                cancellationToken).ConfigureAwait(false);
            var syncResult = importResult.Success
                ? Results.Json(importResult, ImportJsonContext.Default.ImportResult)
                : ImportFailureProblem.Create(context, importResult);
            await syncResult.ExecuteAsync(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ImportJobQueueFullException)
        {
            await ImportObjectStoreAudit.TryRecordAsync(
                context,
                admission.ToAudit(ImportObjectStoreAudit.QueueFull),
                cancellationToken).ConfigureAwait(false);
            await AdminResponseWriter.WriteErrorAsync(
                context,
                "Import job queue is full. Retry later.",
                StatusCodes.Status429TooManyRequests);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, importRequest.TableName, ex);
            await ImportObjectStoreAudit.TryRecordAsync(
                context,
                admission.ToAudit(ImportObjectStoreAudit.Failed),
                cancellationToken).ConfigureAwait(false);
            await AdminResponseWriter.WriteErrorAsync(context, "Import failed: invalid or unsupported file format", StatusCodes.Status400BadRequest);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<ImportEndpointsLog>>();
            Log.ImportFailed(logger, importRequest.TableName, ex);
            await ImportObjectStoreAudit.TryRecordAsync(
                context,
                admission.ToAudit(ex.Message == BackgroundImportUnavailableMessage
                    ? ImportObjectStoreAudit.Unavailable
                    : ImportObjectStoreAudit.Failed),
                cancellationToken).ConfigureAwait(false);
            if (ex.Message == BackgroundImportUnavailableMessage)
            {
                await AdminResponseWriter.WriteErrorAsync(
                    context,
                    BackgroundImportUnavailableMessage,
                    StatusCodes.Status503ServiceUnavailable);
                return;
            }

            await AdminResponseWriter.WriteErrorAsync(context, "Import failed", StatusCodes.Status500InternalServerError);
        }
        finally
        {
            if (admission.DeleteLocalFile)
            {
                MultipartParsingHelpers.TryDeleteFile(importRequest.LocalFilePath);
            }
        }
    }

    // An unknown connection is a 404; a key that is not a plain path under the connection prefix is refused.
    private static async Task WriteResolutionFailureAsync(
        HttpContext context,
        ObjectStorageResolution resolution,
        CancellationToken cancellationToken)
    {
        var notFound = resolution.Failure == ObjectStorageResolveFailure.ConnectionNotFound;
        await ImportObjectStoreAudit.TryRecordAsync(
            context,
            new ImportObjectStoreAudit.Entry
            {
                SourceUri = resolution.Connection is null ? null : $"s3://{resolution.Connection.Bucket}",
                ConnectionId = resolution.Connection?.Id.ToString(),
                Outcome = notFound ? ImportObjectStoreAudit.NotFound : ImportObjectStoreAudit.Forbidden,
            },
            cancellationToken).ConfigureAwait(false);
        await WriteObjectStoreProblemAsync(context, new ImportObjectStoreProblem
        {
            StatusCode = notFound ? StatusCodes.Status404NotFound : StatusCodes.Status403Forbidden,
            Title = notFound ? "Connection not found" : "Object store source forbidden",
            Detail = resolution.Message,
            Code = notFound ? null : ImportObjectStoreProblems.Forbidden,
        }).ConfigureAwait(false);
    }

    internal static void ReportAuditFailure(HttpContext context, Exception exception)
    {
        var logger = context.RequestServices.GetService<ILogger<ImportEndpointsLog>>();
        if (logger is not null)
        {
            Log.AuditRecordFailed(logger, exception);
        }
    }

    private static Task WriteObjectStoreProblemAsync(HttpContext context, ImportObjectStoreProblem problem)
    {
        if (problem.Code is null)
        {
            return AdminResponseWriter.WriteErrorAsync(context, problem.Detail, problem.StatusCode);
        }

        return ProblemDetailsHelpers.CreateProblem(
            context,
            problem.Type,
            problem.StatusCode,
            problem.Title,
            problem.Detail,
            problem.Code).ExecuteAsync(context);
    }
}

internal sealed record ImportObjectStoreImportRequest
{
    public Guid? ConnectionId { get; init; }

    public string? Key { get; init; }

    // Retired raw inputs; present only so a request that still sends them is refused with a clear message.
    public string? SourceUri { get; init; }

    public string? AssumeRoleArn { get; init; }

    public required string TableName { get; init; }

    public string? TargetSchema { get; init; }

    public int? SourceSrid { get; init; }

    public int? DatumTransformationWkid { get; init; }

    public string? DatumTransformationName { get; init; }

    public double? CoordinateEpoch { get; init; }

    public int? TargetSrid { get; init; }

    public string? SourceLayer { get; init; }

    public ImportUploadLoadMode LoadMode { get; init; } = ImportUploadLoadMode.CreateOnly;

    // The attribute that identifies each feature across imports; it is stored the first time it is named.
    public string? KeyField { get; init; }
}
