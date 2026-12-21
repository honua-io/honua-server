// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Asp.Versioning.Builder;
using Honua.Core.Configuration;
using Honua.Core.Features.Assets;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Tasks;

internal static partial class WorkTaskEndpoints
{
    private static void MapAttachmentEndpoints(IVersionedEndpointRouteBuilder tasks)
    {
        tasks.MapPost("/{taskId:guid}/attachments", HandleUploadAttachment)
            .RequireAuthorization()
            .WithName("UploadWorkTaskAttachment")
            .WithSummary("Upload evidence for an assigned, in-progress task using its pinned form policy.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<WorkTaskAttachmentResponse>(StatusCodes.Status201Created)
            .Produces<AssetValidationProblem>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        tasks.MapGet("/{taskId:guid}/attachments/{attachmentId:guid}", HandleDownloadAttachment)
            .RequireAuthorization()
            .WithName("DownloadWorkTaskAttachment")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Download authorized task evidence.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        MapRequestPhotoEndpoints(tasks);
    }

    private static void MapRequestPhotoEndpoints(IVersionedEndpointRouteBuilder tasks)
    {
        MapRequestPhotoStaging(tasks);
        MapRequestPhotoReads(tasks);
    }

    private static void MapRequestPhotoStaging(IVersionedEndpointRouteBuilder tasks)
    {
        tasks.MapPut("/{taskId:guid}/request-photos/{photoId:guid}", HandleStageRequestPhoto)
            .RequireAuthorization()
            .WithName("StageWorkTaskRequestPhoto")
            .WithSummary("Stage and validate a photo for a prospective asset work request (idempotent by taskId and photoId).")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Put]))
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<WorkTaskRequestPhoto>(StatusCodes.Status201Created)
            .Produces<WorkTaskRequestPhoto>(StatusCodes.Status200OK)
            .Produces<AssetValidationProblem>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
    }

    private static void MapRequestPhotoReads(IVersionedEndpointRouteBuilder tasks)
    {
        tasks.MapGet("/{taskId:guid}/request-photos", HandleListRequestPhotos)
            .RequireAuthorization()
            .WithName("ListWorkTaskRequestPhotos")
            .WithSummary("List committed request photos for an authorized work task.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<WorkTaskRequestPhotoListResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        tasks.MapGet("/{taskId:guid}/request-photos/{photoId:guid}", HandleGetRequestPhoto)
            .RequireAuthorization()
            .WithName("GetWorkTaskRequestPhoto")
            .WithSummary("Get metadata for an authorized request photo.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<WorkTaskRequestPhoto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        tasks.MapGet("/{taskId:guid}/request-photos/{photoId:guid}/content", HandleDownloadRequestPhoto)
            .RequireAuthorization()
            .WithName("DownloadWorkTaskRequestPhoto")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Download validated original bytes for an authorized request photo.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static Task<IResult> HandleUploadAttachment(HttpContext context,
        [FromServices] WorkTaskAttachmentService service, Guid taskId)
        => service.UploadAsync(context, taskId);

    private static Task<IResult> HandleDownloadAttachment(HttpContext context,
        [FromServices] WorkTaskAttachmentService service, [AsParameters] AttachmentRoute route)
        => service.DownloadAsync(context, (route.TaskId, route.AttachmentId));

    private static Task<IResult> HandleStageRequestPhoto(HttpContext context,
        [FromServices] WorkTaskRequestPhotoService service, [AsParameters] RequestPhotoRoute route)
        => service.StageAsync(context, route);

    private static Task<IResult> HandleListRequestPhotos(HttpContext context,
        [FromServices] WorkTaskRequestPhotoService service, Guid taskId)
        => service.ListAsync(context, taskId);

    private static Task<IResult> HandleGetRequestPhoto(HttpContext context,
        [FromServices] WorkTaskRequestPhotoService service, [AsParameters] RequestPhotoRoute route)
        => service.GetMetadataAsync(context, route);

    private static Task<IResult> HandleDownloadRequestPhoto(HttpContext context,
        [FromServices] WorkTaskRequestPhotoService service, [AsParameters] RequestPhotoRoute route)
        => service.DownloadAsync(context, route);

    internal readonly record struct AttachmentRoute(Guid TaskId, Guid AttachmentId);

    internal readonly record struct RequestPhotoRoute(Guid TaskId, Guid PhotoId);
}
