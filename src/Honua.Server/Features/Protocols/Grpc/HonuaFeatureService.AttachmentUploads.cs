// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Security;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed partial class HonuaFeatureService
{
    private const int AttachmentChunkBytes = 1024 * 1024;
    private static readonly TimeSpan AttachmentSessionLifetime = TimeSpan.FromHours(24);

    public override async Task<Proto.BeginAttachmentUploadResponse> BeginAttachmentUpload(
        Proto.BeginAttachmentUploadRequest request, ServerCallContext context)
    {
        EnsureAttachmentWriteAllowed();
        return new() { Session = ToAttachmentSession(await BeginAttachmentSessionAsync(request.Upload, "chunked", context).ConfigureAwait(false), context) };
    }

    public override async Task<Proto.UploadAttachmentResponse> UploadAttachment(
        Proto.UploadAttachmentRequest request, ServerCallContext context)
    {
        EnsureAttachmentWriteAllowed();
        if (request.Content.Length > AttachmentPayloadLimit(context, AttachmentUnaryEnvelopeBytes) || request.Upload is null ||
            request.Upload.SizeBytes != request.Content.Length || request.Upload.Sha256.Length != SHA256.HashSizeInBytes ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(request.Content.Span), request.Upload.Sha256.Span))
        {
            throw AttachmentError(StatusCode.InvalidArgument, "The unary upload exceeds its limit or does not match its metadata.");
        }
        ValidateAttachmentUpload(request.Upload, context);
        if (request.Content.Length > 0)
        {
            ValidateAttachmentContentPrefix(request.Content.Span, request.Upload.Name, request.Upload.ContentType);
        }
        var session = await BeginAttachmentSessionAsync(request.Upload, "unary", context).ConfigureAwait(false);
        if (session.State == AttachmentUploadState.Uploading && request.Content.Length > 0)
        {
            session = await AppendUnaryAttachmentAsync(session, new Proto.UploadAttachmentChunkRequest
            {
                OffsetBytes = 0,
                Content = request.Content,
                Sha256 = request.Upload.Sha256
            }, context).ConfigureAwait(false);
        }
        var attachment = await AttachmentService<IAttachmentUploadPublisher>(context).PublishAsync(session, context.CancellationToken).ConfigureAwait(false);
        return new Proto.UploadAttachmentResponse { Attachment = await DescribeAttachmentAsync(attachment, context).ConfigureAwait(false) };
    }

    public override async Task<Proto.UploadAttachmentChunkResponse> UploadAttachmentChunk(
        Proto.UploadAttachmentChunkRequest request, ServerCallContext context)
    {
        EnsureAttachmentWriteAllowed();
        var session = await ResolveAttachmentSessionAsync(request.SessionId, context).ConfigureAwait(false);
        ValidateAttachmentMimeType(session.Request.ContentType, context);
        return new Proto.UploadAttachmentChunkResponse
        {
            Session = ToAttachmentSession(await AppendAttachmentChunkAsync(session, request, context).ConfigureAwait(false), context)
        };
    }

    public override async Task<Proto.CommitAttachmentUploadResponse> CommitAttachmentUpload(
        Proto.CommitAttachmentUploadRequest request, ServerCallContext context)
    {
        EnsureAttachmentWriteAllowed();
        var session = await ResolveAttachmentSessionAsync(request.SessionId, context).ConfigureAwait(false);
        if (session.State == AttachmentUploadState.Uploading)
        {
            ValidateAttachmentMimeType(session.Request.ContentType, context);
        }
        var attachment = await AttachmentService<IAttachmentUploadPublisher>(context).PublishAsync(session, context.CancellationToken).ConfigureAwait(false);
        return new Proto.CommitAttachmentUploadResponse { Attachment = await DescribeAttachmentAsync(attachment, context).ConfigureAwait(false) };
    }

    public override async Task<Proto.AbortAttachmentUploadResponse> AbortAttachmentUpload(
        Proto.AbortAttachmentUploadRequest request, ServerCallContext context)
    {
        EnsureAttachmentWriteAllowed();
        var session = await ResolveAttachmentSessionAsync(request.SessionId, context).ConfigureAwait(false);
        await AttachmentService<IAttachmentUploadSessionStore>(context).AbortAsync(
            new AttachmentUploadSessionKey(session.Request.OwnerId, session.SessionId), context.CancellationToken).ConfigureAwait(false);
        return new Proto.AbortAttachmentUploadResponse();
    }

    private async Task<AttachmentUploadSession> BeginAttachmentSessionAsync(Proto.AttachmentUpload? upload, string operation, ServerCallContext context)
    {
        ValidateAttachmentUpload(upload, context);
        var maxChunkBytes = AttachmentPayloadLimit(context, AttachmentChunkEnvelopeBytes);
        if (maxChunkBytes == 0)
        {
            throw AttachmentError(StatusCode.ResourceExhausted, "The gRPC receive limit cannot accommodate an upload chunk.");
        }
        var target = await ResolveAttachmentParentAsync(upload!.Parent, context, AuthorizationOperation.Update).ConfigureAwait(false);
        await EnsureAttachmentOwnerEditAccessAsync(target, context, AuthorizationOperation.Update).ConfigureAwait(false);
        return await AttachmentService<IAttachmentUploadSessionStore>(context).BeginAsync(new AttachmentUploadRequest
        {
            OwnerId = AttachmentOwner(context),
            ServiceId = upload.Parent.ServiceId,
            LayerId = target.Layer.StorageLayerId,
            PublishedLayerId = upload.Parent.LayerId,
            FeatureId = target.FeatureId,
            Operation = operation,
            IdempotencyKey = upload.IdempotencyKey,
            Filename = FileUploadSecurity.SanitizeFileName(upload.Name),
            ContentType = upload.ContentType,
            Keywords = upload.Keywords.ToArray(),
            ExpectedSize = upload.SizeBytes,
            Sha256 = upload.Sha256.ToByteArray(),
            ReplaceAttachmentId = upload.HasReplaceAttachmentId ? upload.ReplaceAttachmentId : null,
            MaxChunkBytes = maxChunkBytes,
            Lifetime = AttachmentSessionLifetime
        }, context.CancellationToken).ConfigureAwait(false);
    }

    private static void ValidateAttachmentUpload(Proto.AttachmentUpload? upload, ServerCallContext context)
    {
        var limits = AttachmentUploadLimits(context);
        if (upload is null || upload.Parent is null || string.IsNullOrWhiteSpace(upload.Name) ||
            upload.Name.Length > 1024 || string.IsNullOrWhiteSpace(upload.ContentType) || upload.ContentType.Length > 256 ||
            string.IsNullOrWhiteSpace(upload.IdempotencyKey) || System.Text.Encoding.UTF8.GetByteCount(upload.IdempotencyKey) > 256 ||
            upload.Sha256.Length != SHA256.HashSizeInBytes || upload.SizeBytes < 0 ||
            upload.HasReplaceAttachmentId && upload.ReplaceAttachmentId <= 0 ||
            upload.CalculateSize() > AttachmentUnaryEnvelopeBytes - 10 ||
            upload.Keywords.Count > 100 || upload.Keywords.Any(value => value.Length > 1024 || value.Contains('\0')))
        {
            throw AttachmentError(StatusCode.InvalidArgument, "Valid attachment metadata and an idempotency key are required.");
        }
        if (upload.Name.Contains('/') || upload.Name.Contains('\\') || !FileUploadSecurity.ValidateFileName(upload.Name).IsValid)
        {
            throw AttachmentError(StatusCode.InvalidArgument, "The attachment file name is invalid.");
        }
        ValidateAttachmentMimeType(upload.ContentType, context);
        if (upload.SizeBytes > Math.Min(limits.MaxUploadSizeBytes, limits.Attachments.MaxAttachmentSize))
        {
            throw AttachmentError(StatusCode.ResourceExhausted, "The attachment exceeds the configured upload limit.");
        }
    }

    private static void ValidateAttachmentMimeType(string contentType, ServerCallContext context)
    {
        var limits = AttachmentUploadLimits(context);
        var mediaType = contentType.Split(';', 2)[0].Trim();
        var allowed = limits.Attachments.AllowedMimeTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (mediaType.Length == 0 || AttachmentContentValidation.IsBlockedMimeType(mediaType) ||
            !allowed.Any(value => value.EndsWith("/*", StringComparison.Ordinal)
                ? mediaType.StartsWith(value[..^1], StringComparison.OrdinalIgnoreCase)
                : mediaType.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            throw AttachmentError(StatusCode.InvalidArgument, "The attachment content type is not allowed.");
        }
    }

    private static void ValidateAttachmentContentPrefix(ReadOnlySpan<byte> prefix, string fileName, string contentType)
    {
        var result = AttachmentContentValidation.ValidatePrefix(prefix, fileName, contentType);
        if (!result.IsValid)
        {
            throw AttachmentError(StatusCode.InvalidArgument, result.ErrorMessage ?? "The attachment content is invalid.");
        }
    }

    private static async Task<AttachmentUploadSession> AppendUnaryAttachmentAsync(
        AttachmentUploadSession session, Proto.UploadAttachmentChunkRequest request, ServerCallContext context)
    {
        try
        {
            return await AppendAttachmentChunkAsync(session, request, context).ConfigureAwait(false);
        }
        catch (AttachmentUploadException exception) when (exception.Failure == AttachmentUploadFailure.InvalidState)
        {
            // Another identical unary request may have committed after Begin returned.
            var current = await AttachmentService<IAttachmentUploadSessionStore>(context).GetAsync(
                new AttachmentUploadSessionKey(session.Request.OwnerId, session.SessionId), context.CancellationToken).ConfigureAwait(false);
            if (current.State == AttachmentUploadState.Committed)
            {
                return current;
            }
            throw;
        }
    }

    private static async Task<AttachmentUploadSession> AppendAttachmentChunkAsync(
        AttachmentUploadSession session, Proto.UploadAttachmentChunkRequest request, ServerCallContext context)
    {
        if (request.Content.Length == 0 || request.Content.Length > session.Request.MaxChunkBytes ||
            request.OffsetBytes < 0 || request.Sha256.Length != SHA256.HashSizeInBytes)
        {
            throw AttachmentError(StatusCode.InvalidArgument, "The upload chunk is invalid or exceeds its limit.");
        }
        if (request.OffsetBytes == 0)
        {
            ValidateAttachmentContentPrefix(request.Content.Span, session.Request.Filename, session.Request.ContentType);
        }
        try
        {
            return await AttachmentService<IAttachmentUploadSessionStore>(context).AppendAsync(new AttachmentUploadChunk
            {
                Key = new AttachmentUploadSessionKey(session.Request.OwnerId, session.SessionId),
                OffsetBytes = request.OffsetBytes,
                Content = request.Content.ToByteArray(),
                Sha256 = request.Sha256.ToByteArray()
            }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException exception) when (exception.Failure == AttachmentUploadFailure.Conflict)
        {
            throw AttachmentError(StatusCode.FailedPrecondition, "The upload chunk conflicts with the accepted content.");
        }
    }

    private static Proto.AttachmentUploadSession ToAttachmentSession(AttachmentUploadSession session, ServerCallContext context)
        => new()
        {
            SessionId = session.SessionId.ToString("D"),
            ExpiresAtUtcMs = session.ExpiresAt.ToUnixTimeMilliseconds(),
            NextOffsetBytes = session.NextOffsetBytes,
            MaxChunkBytes = Math.Min(session.Request.MaxChunkBytes, AttachmentPayloadLimit(context, AttachmentChunkEnvelopeBytes))
        };
}
