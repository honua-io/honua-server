// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Assets;

namespace Honua.Server.Features.Tasks;

internal sealed record WorkTaskRequestPhotoStores(
    IWorkTaskStore Tasks,
    IWorkTaskRequestPhotoStore Photos,
    ICloudFileStorage Storage);

internal sealed record WorkTaskRequestPhotoAuth(
    WorkTaskAssetResolver Assets,
    IConfigurationGenerationSource Generation,
    TimeProvider Clock);

internal sealed class WorkTaskRequestPhotoService(
    WorkTaskRequestPhotoStores stores,
    WorkTaskRequestPhotoAuth auth,
    WorkTaskRequestPhotoPolicy policy)
{
    public async Task<IResult> StageAsync(HttpContext context, WorkTaskEndpoints.RequestPhotoRoute route)
    {
        AssetCommandHttp.ApplyNoStore(context.Response);
        if (route.TaskId == Guid.Empty || route.PhotoId == Guid.Empty)
        {
            return AssetCommandHttp.Rejected(context, "photoId", "Non-empty taskId and photoId UUIDs are required.");
        }

        var generation = await auth.Generation.GetGenerationAsync(context.RequestAborted).ConfigureAwait(false);
        var (prepared, error) = await PrepareStageAsync(context, route).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var reservation = await stores.Photos.ReserveAsync(
            prepared!.Value.Candidate, policy.CreateLimits(generation), context.RequestAborted).ConfigureAwait(false);
        return await CompleteStageAsync(context, (reservation, prepared.Value.Content), context.RequestAborted).ConfigureAwait(false);
    }

    private async Task<((WorkTaskRequestPhoto Candidate, ValidatedPhotoContent Content)? Prepared, IResult? Error)> PrepareStageAsync(
        HttpContext context,
        WorkTaskEndpoints.RequestPhotoRoute route)
    {
        var (upload, formError) = await policy.ReadUploadAsync(context).ConfigureAwait(false);
        if (formError is not null)
        {
            return (null, AssetCommandHttp.Rejected(context, [formError]));
        }

        var grant = await WorkTaskAccess.RequireAsync(context, upload!.ServiceId, upload.ProfileId).ConfigureAwait(false);
        if (grant.Denied is { } denied)
        {
            return (null, denied);
        }

        var asset = await auth.Assets.ResolveAsync(
            new WorkTaskAssetReference(upload.ProfileId, grant.ServiceId, upload.AssetId),
            context.User,
            context.RequestAborted).ConfigureAwait(false);
        if (asset.Error is { } assetError)
        {
            return (null, AssetCommandHttp.Rejected(context, [assetError]));
        }

        var (validated, contentError) = await policy.ValidateContentAsync(upload, context.RequestAborted).ConfigureAwait(false);
        if (contentError is not null)
        {
            return (null, AssetCommandHttp.Rejected(context, [contentError]));
        }

        var candidate = BuildCandidate(context, (route, grant.ServiceId, upload.ProfileId, asset.CanonicalId!), validated!);
        return ((candidate, validated!), null);
    }

    public async Task<IResult> ListAsync(HttpContext context, Guid taskId)
    {
        AssetCommandHttp.ApplyNoStore(context.Response);
        if (await FindVisibleTaskAsync(context, taskId).ConfigureAwait(false) is null)
        {
            return NotFound(context);
        }

        var items = await stores.Photos.ListClaimedAsync(taskId, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(
            new WorkTaskRequestPhotoListResult { Items = items },
            AssetsJsonContext.Default.WorkTaskRequestPhotoListResult);
    }

    public async Task<IResult> GetMetadataAsync(HttpContext context, WorkTaskEndpoints.RequestPhotoRoute route)
    {
        AssetCommandHttp.ApplyNoStore(context.Response);
        var photo = await AuthorizeReadableAsync(context, route).ConfigureAwait(false);
        return photo is null
            ? NotFound(context)
            : Results.Json(photo, AssetsJsonContext.Default.WorkTaskRequestPhoto);
    }

    public async Task<IResult> DownloadAsync(HttpContext context, WorkTaskEndpoints.RequestPhotoRoute route)
    {
        AssetCommandHttp.ApplyNoStore(context.Response);
        var photo = await AuthorizeReadableAsync(context, route).ConfigureAwait(false);
        if (photo is null)
        {
            return NotFound(context);
        }

        var stream = await stores.Storage.DownloadAsync(photo.BlobKey, context.RequestAborted).ConfigureAwait(false);
        if (stream is null)
        {
            return NotFound(context);
        }

        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(stream, photo.ContentType, fileDownloadName: photo.Filename, enableRangeProcessing: false);
    }

    private async Task<IResult> CompleteStageAsync(
        HttpContext context,
        (WorkTaskRequestPhotoReservation Reservation, ValidatedPhotoContent Content) staged,
        CancellationToken cancellationToken)
    {
        var (reservation, content) = staged;
        return reservation.Outcome switch
        {
            WorkTaskRequestPhotoReservationOutcome.AlreadyReady
                or WorkTaskRequestPhotoReservationOutcome.AlreadyClaimed => DuplicateResult(context, reservation.Photo!),
            WorkTaskRequestPhotoReservationOutcome.Conflict
                or WorkTaskRequestPhotoReservationOutcome.ConfigurationChanged => ProblemDetailsHelpers.CreateAdminProblem(
                    context, StatusCodes.Status409Conflict, reservation.Reason ?? "The photo upload conflicts with existing state."),
            WorkTaskRequestPhotoReservationOutcome.RequestLimitExceeded => AssetCommandHttp.Rejected(
                context, "file", reservation.Reason ?? "Request photo limits exceeded."),
            WorkTaskRequestPhotoReservationOutcome.StagingQuotaExceeded => ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status429TooManyRequests, reservation.Reason ?? "Aggregate photo staging quota exceeded."),
            _ => await UploadAndMarkReadyAsync(context, (reservation.Photo!, content), cancellationToken).ConfigureAwait(false),
        };
    }

    internal async Task<IResult> UploadAndMarkReadyAsync(
        HttpContext context,
        (WorkTaskRequestPhoto Photo, ValidatedPhotoContent Content) upload,
        CancellationToken cancellationToken)
    {
        var (photo, content) = upload;
        var uploaded = await EnsureBlobUploadedAsync(photo, content, cancellationToken).ConfigureAwait(false);
        if (!uploaded)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status503ServiceUnavailable, "Photo storage upload failed; retry the upload.");
        }

        if (await stores.Photos.MarkReadyAsync(photo.PhotoId, cancellationToken).ConfigureAwait(false) is { } ready)
        {
            context.Response.Headers[AssetCommandHttp.OutcomeHeader] = AssetCommandOutcome.Accepted;
            return Results.Json(ready, AssetsJsonContext.Default.WorkTaskRequestPhoto, statusCode: StatusCodes.Status201Created);
        }

        return await HandleMissedReadyTransitionAsync(context, photo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> EnsureBlobUploadedAsync(
        WorkTaskRequestPhoto photo,
        ValidatedPhotoContent content,
        CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream(content.Bytes, writable: false);
        var stored = await stores.Storage.UploadIfMatchAsync(new FileUploadRequest
        {
            Content = stream,
            FileName = photo.Filename,
            ContentType = photo.ContentType,
            SizeBytes = photo.SizeBytes,
            ObjectKeyOverride = photo.BlobKey,
            EnableChunkedUpload = false,
        }, null, cancellationToken).ConfigureAwait(false);
        return stored.Success || await ExistingBlobMatchesAsync(photo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ExistingBlobMatchesAsync(WorkTaskRequestPhoto photo, CancellationToken cancellationToken)
    {
        await using var existing = await stores.Storage.DownloadAsync(photo.BlobKey, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            var read = await existing.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > photo.SizeBytes)
            {
                return false;
            }

            hasher.AppendData(buffer, 0, read);
        }

        return total == photo.SizeBytes
            && string.Equals(Convert.ToHexStringLower(hasher.GetHashAndReset()), photo.Sha256, StringComparison.Ordinal);
    }

    private async Task<IResult> HandleMissedReadyTransitionAsync(
        HttpContext context,
        WorkTaskRequestPhoto photo,
        CancellationToken cancellationToken)
    {
        var current = await stores.Photos.GetAsync(photo.PhotoId, cancellationToken).ConfigureAwait(false);
        if (current is not null
            && (current.Status == WorkTaskRequestPhotoStatus.Claimed
                || (current.Status == WorkTaskRequestPhotoStatus.Ready && current.ExpiresAt > auth.Clock.GetUtcNow())))
        {
            return DuplicateResult(context, current);
        }

        if (current?.Status != WorkTaskRequestPhotoStatus.Claimed)
        {
            await stores.Storage.DeleteAsync(photo.BlobKey, CancellationToken.None).ConfigureAwait(false);
        }

        return ProblemDetailsHelpers.CreateAdminProblem(
            context, StatusCodes.Status409Conflict, "The staged photo expired before upload completed; stage a new photo ID.");
    }

    private async Task<WorkTaskRequestPhoto?> AuthorizeReadableAsync(
        HttpContext context,
        WorkTaskEndpoints.RequestPhotoRoute route)
    {
        var photo = await stores.Photos.GetAsync(route.PhotoId, context.RequestAborted).ConfigureAwait(false);
        if (photo is null || photo.TaskId != route.TaskId)
        {
            return null;
        }

        if (photo.Status == WorkTaskRequestPhotoStatus.Claimed)
        {
            return await FindVisibleTaskAsync(context, route.TaskId).ConfigureAwait(false) is not null ? photo : null;
        }

        if (photo.Status != WorkTaskRequestPhotoStatus.Ready ||
            photo.ExpiresAt <= auth.Clock.GetUtcNow() ||
            !string.Equals(photo.OwnerSubject, AssetCommandHttp.ResolveActor(context), StringComparison.Ordinal))
        {
            return null;
        }

        var grant = await WorkTaskAccess.RequireAsync(context, photo.ServiceId, photo.ProfileId).ConfigureAwait(false);
        return grant.Denied is null ? photo : null;
    }

    private async Task<WorkTask?> FindVisibleTaskAsync(HttpContext context, Guid taskId)
    {
        var task = await stores.Tasks.GetAsync(taskId, context.RequestAborted).ConfigureAwait(false);
        if (task is null
            || (await WorkTaskAccess.RequireAsync(context, task.ServiceId, task.ProfileId).ConfigureAwait(false)).Denied is not null
            || !await WorkTaskAccess.IsAssetVisibleAsync(context, task).ConfigureAwait(false))
        {
            return null;
        }

        return task;
    }

    private WorkTaskRequestPhoto BuildCandidate(
        HttpContext context,
        (WorkTaskEndpoints.RequestPhotoRoute Route, string ServiceId, Guid ProfileId, string AssetId) target,
        ValidatedPhotoContent content)
    {
        return new WorkTaskRequestPhoto
        {
            PhotoId = target.Route.PhotoId,
            TaskId = target.Route.TaskId,
            OwnerSubject = AssetCommandHttp.ResolveActor(context),
            ServiceId = target.ServiceId,
            ProfileId = target.ProfileId,
            AssetId = target.AssetId,
            Filename = content.Filename,
            ContentType = content.ContentType,
            SizeBytes = content.SizeBytes,
            Sha256 = content.Sha256,
            BlobKey = $"task-request-photos/{target.Route.TaskId:D}/{target.Route.PhotoId:D}",
            Status = WorkTaskRequestPhotoStatus.Pending,
            ExpiresAt = auth.Clock.GetUtcNow().Add(policy.StagingLifetime),
        };
    }

    private static IResult DuplicateResult(HttpContext context, WorkTaskRequestPhoto photo)
    {
        context.Response.Headers[AssetCommandHttp.OutcomeHeader] = AssetCommandOutcome.Duplicate;
        return Results.Json(photo, AssetsJsonContext.Default.WorkTaskRequestPhoto, statusCode: StatusCodes.Status200OK);
    }

    private static IResult NotFound(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "The task request photo was not found.");
}
