// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.StagedUploads;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static class StagedUploadEndpoints
{
    private const string PublicPath = "/api/v1/admin/upload-sessions";
    private const string ContentDigestHeader = "Content-Digest";
    private const string Sha256DigestPrefix = "sha-256=:";
    private const string AuditSessionIdDetail = "uploadSessionId";
    private const string PartMediaType = "application/octet-stream";

    public static void MapStagedUploadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().SupportsStagedUploads())
        {
            return;
        }

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/upload-sessions")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Import")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority()
            .AddEndpointFilter(TranslateFailuresAsync);

        MapSessionRoutes(group);
        group.MapPut("/{sessionId:guid}/parts/{partNumber:int}", HandleUploadPartAsync)
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .Accepts<Stream>(PartMediaType)
            .WithName("PutUploadSessionPart")
            .WithSummary("Upload one part of a file.")
            .Produces<UploadPartResponse>();
        group.MapPost("/{sessionId:guid}/complete", HandleCompleteAsync)
            .WithName("CompleteUploadSession")
            .WithSummary("Publish the uploaded parts as one immutable staged artifact.")
            .Produces<StagedArtifactReference>();
    }

    private static void MapSessionRoutes(IEndpointRouteBuilder group)
    {
        group.MapPost("", HandleCreateAsync)
            .WithName("CreateUploadSession")
            .WithSummary("Create a resumable upload session, or return the one this Idempotency-Key created.")
            .Produces<UploadSessionResponse>(StatusCodes.Status201Created)
            .Produces<UploadSessionResponse>();
        group.MapGet("/{sessionId:guid}", HandleGetAsync)
            .WithName("GetUploadSession")
            .WithSummary("Get an upload session and the parts it already holds.")
            .Produces<UploadSessionResponse>();
        group.MapDelete("/{sessionId:guid}", HandleAbortAsync)
            .WithName("AbortUploadSession")
            .WithSummary("Abort an upload session and discard its parts.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> HandleCreateAsync(
        CreateUploadSessionRequest request, HttpContext context, StagedUploadService uploads)
    {
        var keys = context.Request.Headers["Idempotency-Key"];
        var beginning = await uploads.BeginAsync(new StagedUploadRequest
        {
            OwnerId = Owner(context),
            IdempotencyKey = keys.Count == 1 ? keys[0]! : string.Empty,
            FileName = request.FileName ?? string.Empty,
            MediaType = request.MediaType ?? string.Empty,
            SizeBytes = request.SizeBytes,
            Sha256 = ParseHexDigest(request.Sha256),
        }, context.RequestAborted).ConfigureAwait(false);
        context.Items[HttpAuditEventFactory.ExtraDetailsItemKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AuditSessionIdDetail] = beginning.Session.SessionId.ToString(),
        };
        context.Response.Headers.Location = $"{context.Request.PathBase}{PublicPath}/{beginning.Session.SessionId}";
        return SessionResult(beginning.Session, beginning.IsReplay ? StatusCodes.Status200OK : StatusCodes.Status201Created);
    }

    private static async Task<IResult> HandleGetAsync(Guid sessionId, HttpContext context, StagedUploadService uploads)
        => SessionResult(
            await uploads.GetAsync(Key(context, sessionId), context.RequestAborted).ConfigureAwait(false), StatusCodes.Status200OK);

    private static async Task<IResult> HandleUploadPartAsync(
        Guid sessionId, int partNumber, HttpContext context, StagedUploadService uploads)
    {
        var upload = new StagedPartUpload
        {
            PartNumber = partNumber,
            Sha256 = ParseContentDigest(context.Request),
            DeclaredBytes = context.Request.ContentLength,
            Content = context.Request.Body,
        };
        var part = await uploads.UploadPartAsync(Key(context, sessionId), upload, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(UploadPartResponse.From(part), StagedUploadJsonContext.Default.UploadPartResponse);
    }

    // Joining a large file can outlast a proxy timeout. The work continues after the client has gone, so a retry finds the result.
    private static async Task<IResult> HandleCompleteAsync(
        Guid sessionId, HttpContext context, StagedUploadCompleter completer, IHostApplicationLifetime lifetime)
        => Results.Json(
            await completer.CompleteAsync(Key(context, sessionId), lifetime.ApplicationStopping).ConfigureAwait(false),
            StagedUploadJsonContext.Default.StagedArtifactReference);

    private static async Task<IResult> HandleAbortAsync(Guid sessionId, HttpContext context, StagedUploadService uploads)
    {
        await uploads.AbortAsync(Key(context, sessionId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async ValueTask<object?> TranslateFailuresAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        if (IdempotencyCaller.Resolve(context) is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status403Forbidden, IdempotencyCaller.UnbindableCallerMessage);
        }

        try
        {
            return await next(invocation).ConfigureAwait(false);
        }
        catch (StagedUploadException exception)
        {
            return StagedUploadProblems.From(context, exception);
        }
    }

    private static string Owner(HttpContext context)
        => IdempotencyCaller.Resolve(context)?.Fingerprint()
            ?? throw new InvalidOperationException(IdempotencyCaller.UnbindableCallerMessage);

    private static StagedUploadSessionKey Key(HttpContext context, Guid sessionId) => new(Owner(context), sessionId);

    private static IResult SessionResult(StagedUploadSession session, int statusCode)
        => Results.Json(
            UploadSessionResponse.From(session), StagedUploadJsonContext.Default.UploadSessionResponse, statusCode: statusCode);

    private static byte[] ParseHexDigest(string? value)
        => value is { Length: SHA256.HashSizeInBytes * 2 } && value.All(char.IsAsciiHexDigit)
            ? Convert.FromHexString(value)
            : throw new StagedUploadException(StagedUploadFailure.InvalidRequest, "sha256 must be 64 hexadecimal characters.");

    // Content-Digest is a structured dictionary (RFC 9530) that may also carry digests this server does not check.
    private static byte[] ParseContentDigest(HttpRequest request)
    {
        var encoded = request.Headers[ContentDigestHeader]
            .SelectMany(header => (header ?? string.Empty).Split(',', StringSplitOptions.TrimEntries))
            .FirstOrDefault(member => member.StartsWith(Sha256DigestPrefix, StringComparison.Ordinal) && member.EndsWith(':'));
        var digest = new byte[SHA256.HashSizeInBytes];
        return encoded is { } member
            && member.Length > Sha256DigestPrefix.Length
            && Convert.TryFromBase64String(member[Sha256DigestPrefix.Length..^1], digest, out var written)
            && written == digest.Length
                ? digest
                : throw new StagedUploadException(
                    StagedUploadFailure.InvalidRequest, "A Content-Digest header with the part's sha-256 digest is required.");
    }
}
