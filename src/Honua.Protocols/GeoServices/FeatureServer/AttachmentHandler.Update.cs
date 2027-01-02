// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class AttachmentHandler
{
    public static async Task<IResult> UpdateAttachmentAsync(
        UpdateAttachmentCall call,
        CancellationToken cancellationToken)
    {
        var storageId = call.StorageFeatureId ?? call.FeatureId;
        try
        {
            return await ExecuteUpdateAttachmentAsync(call, storageId, cancellationToken);
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, ex.Message);
        }
        catch (ValidationException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(call.Context, ex.Message);
        }
        catch (ResourceNotFoundException ex)
        {
            LogUpdateAttachmentError(call.Logger, call.LayerId, call.FeatureId, call.AttachmentId, ex);
            return StandardErrorHelpers.CreateNotFound(call.Context,
                $"Attachment {call.AttachmentId} not found for feature {call.FeatureId}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: maps retryable outages to 503 and
        // returns a GeoServices-format 500 for unexpected provider/store failures.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogUpdateAttachmentError(call.Logger, call.LayerId, call.FeatureId, call.AttachmentId, ex);
            return CreateStorageFailure(call.Context, ex, "Failed to update attachment");
        }
    }

    private static async Task<IResult> ExecuteUpdateAttachmentAsync(
        UpdateAttachmentCall call,
        long storageId,
        CancellationToken cancellationToken)
    {
        AgentFeatureWriteGuard.EnsureAllowed();
        LogUpdateAttachment(call.Logger, call.LayerId, call.FeatureId, call.AttachmentId);
        if (call.Keywords.ShouldUpdate && IsKeywordsTooLong(call.Keywords.Value))
        {
            return KeywordsTooLong(call.Context);
        }

        var existingAttachment = await call.AttachmentStore.GetAsync(call.LayerId, storageId, call.AttachmentId, cancellationToken);
        if (!existingAttachment.HasValue)
        {
            return StandardErrorHelpers.CreateNotFound(call.Context, $"Attachment {call.AttachmentId} not found for feature {call.FeatureId}");
        }

        var replaceError = call.File != null
            ? await ReplaceAttachmentFileAsync(call, storageId, cancellationToken)
            : await ApplyKeywordsOnlyUpdateAsync(call, storageId, cancellationToken);
        if (replaceError is not null)
        {
            return replaceError;
        }

        LogUpdateAttachmentSuccess(call.Logger, call.LayerId, call.FeatureId, call.AttachmentId);
        return Results.Ok(new UpdateAttachmentResponse
        {
            UpdateAttachmentResult = new UpdateAttachmentResult { ObjectId = call.AttachmentId, Success = true }
        });
    }

    private static async Task<IResult?> ApplyKeywordsOnlyUpdateAsync(
        UpdateAttachmentCall call,
        long storageId,
        CancellationToken cancellationToken)
    {
        if (call.Keywords.ShouldUpdate)
        {
            await call.AttachmentStore.UpdateKeywordsAsync(call.LayerId, storageId, call.AttachmentId, call.Keywords.Value, cancellationToken);
        }

        return null;
    }

    private static async Task<IResult?> ReplaceAttachmentFileAsync(
        UpdateAttachmentCall call,
        long storageId,
        CancellationToken cancellationToken)
    {
        var (normalizedContentType, validationError) = await ValidateReplacementFileAsync(call, storageId, cancellationToken);
        if (validationError is not null)
        {
            return validationError;
        }

        await using var stream = call.File!.OpenReadStream();
        var sanitizedName = FileUploadSecurity.SanitizeFileName(call.File.FileName);
        if (call.Keywords.ShouldUpdate)
        {
            await call.AttachmentStore.ReplaceAsync(
                call.LayerId, storageId, call.AttachmentId, sanitizedName, normalizedContentType, stream, call.Keywords.Value, cancellationToken);
            return null;
        }

        await call.AttachmentStore.ReplaceAsync(
            new AttachmentReplacementRequest
            {
                LayerId = call.LayerId,
                FeatureId = storageId,
                AttachmentId = call.AttachmentId,
                Filename = sanitizedName,
                ContentType = normalizedContentType,
                Content = stream,
                Keywords = call.Keywords,
            },
            cancellationToken);
        return null;
    }

    private static async Task<(string ContentType, IResult? Error)> ValidateReplacementFileAsync(
        UpdateAttachmentCall call,
        long storageId,
        CancellationToken cancellationToken)
    {
        var file = call.File!;
        var fileNameValidation = FileUploadSecurity.ValidateFileName(file.FileName);
        if (!fileNameValidation.IsValid)
        {
            LogSecurityValidationFailed(call.Logger, call.LayerId, call.FeatureId, "filename", fileNameValidation.ErrorMessage);
            return (string.Empty, StandardErrorHelpers.CreateBadRequest(
                call.Context, "Invalid file name", [fileNameValidation.ErrorMessage ?? "File name validation failed"]));
        }

        var (normalizedContentType, validationError) = await ValidateAttachmentFileAsync(
            call.Context,
            new AttachmentFileValidationRequest
            {
                File = file,
                Limits = call.Limits,
                SecurityOptions = call.SecurityOptions,
                Logger = call.Logger,
                LayerId = call.LayerId,
                FeatureId = call.FeatureId,
            },
            cancellationToken);
        if (validationError is not null)
        {
            return (string.Empty, validationError);
        }

        var quotaError = await CheckReplacementQuotaAsync(call, storageId, cancellationToken);
        return quotaError is not null ? (string.Empty, quotaError) : (normalizedContentType, null);
    }

    private static async Task<IResult?> CheckReplacementQuotaAsync(
        UpdateAttachmentCall call,
        long storageId,
        CancellationToken cancellationToken)
    {
        var existingAttachments = await call.AttachmentStore.ListAsync(call.LayerId, storageId, cancellationToken);
        var totalOtherAttachmentSize = existingAttachments
            .Where(existing => existing.Id != call.AttachmentId)
            .Sum(existing => existing.Size);
        if (totalOtherAttachmentSize + call.File!.Length > call.Limits.MaxTotalAttachmentSize)
        {
            return StandardErrorHelpers.CreateBadRequest(
                call.Context,
                $"Total attachment size would exceed maximum allowed ({call.Limits.MaxTotalAttachmentSize:N0} bytes)");
        }

        return null;
    }
}

internal readonly record struct UpdateAttachmentCall
{
    public required HttpContext Context { get; init; }
    public required int LayerId { get; init; }
    public required long FeatureId { get; init; }
    public required long AttachmentId { get; init; }
    public IFormFile? File { get; init; }
    public required AttachmentKeywordChange Keywords { get; init; }
    public required IAttachmentStore AttachmentStore { get; init; }
    public required AttachmentLimits Limits { get; init; }
    public required FileUploadSecurityOptions SecurityOptions { get; init; }
    public required ILogger<AttachmentOperations> Logger { get; init; }
    public long? StorageFeatureId { get; init; }
}
