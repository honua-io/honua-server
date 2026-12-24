// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.StagedUploads;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Scene;

// The file an ingest job reads: the one in the request body, or a staged upload the job holds.
internal sealed partial class SceneIngestSource
{
    public const string StagedReferenceField = "stagedReference";

    private readonly IFormFile? _file;
    private readonly HeldStagedArtifact? _staged;
    private readonly ILogger? _logger;

    private SceneIngestSource(IFormFile file)
    {
        _file = file;
        FileName = file.FileName;
    }

    internal SceneIngestSource(HeldStagedArtifact staged, ILogger logger)
    {
        _staged = staged;
        _logger = logger;
        FileName = staged.Artifact.FileName;
    }

    public string FileName { get; }

    // A request body ends with its request. A staged upload is still there when a queued job starts, so
    // the queue holds only its reference.
    public bool IsStaged => _staged is not null;

    public static async Task<(SceneIngestSource? Source, IResult? Error)> ResolveAsync(
        HttpContext context, IFormCollection form, SceneIngestInput input)
    {
        var reference = SceneIngestRequestHelpers.NullIfEmpty(form[StagedReferenceField]);
        var file = SceneIngestRequestHelpers.FindUpload(form);
        if (reference is not null)
        {
            // A browser form sends an empty part for a file input that was left blank.
            return file is null or { Length: 0 }
                ? await HoldAsync(context, reference, input.Limit).ConfigureAwait(false)
                : (null, BadRequest(context, $"Send either a 'file' field or a '{StagedReferenceField}' field, not both."));
        }

        return file is { Length: > 0 }
            ? (new SceneIngestSource(file), null)
            : (null, BadRequest(context, $"A non-empty 'file' field carrying the {input.Description} is required."));
    }

    // A queued job reads a staged upload itself, once it runs. A request body must be read before the request ends.
    public Task<SceneContentReader> OpenForQueuedJobAsync(HttpContext context)
        => IsStaged
            ? Task.FromResult<SceneContentReader>(
                (services, token) => ReadInJobAsync(services.GetRequiredService<SceneJobBudget>(), token))
            : ReadDuringRequestAsync(context);

    public async Task<SceneContentReader> ReadDuringRequestAsync(HttpContext context)
    {
        var budget = context.RequestServices.GetRequiredService<SceneJobBudget>();
        var content = await ReadAsync(budget, context.RequestAborted).ConfigureAwait(false);
        return (_, _) => Task.FromResult(content);
    }

    public Task<byte[]> ReadAsync(SceneJobBudget budget, CancellationToken cancellationToken)
        => _staged is { } staged
            ? budget.PrepareAsync(token => staged.ReadAsync(
                (content, readToken) => ReadExactlyAsync(content, staged.Artifact.Reference.SizeBytes, readToken), token), cancellationToken)
            : SceneIngestRequestHelpers.ReadUploadAsync(_file!, cancellationToken);

    // Reads the source of a job that waited in the queue. Its preparation time starts now.
    public async Task<byte[]> ReadInJobAsync(SceneJobBudget budget, CancellationToken cancellationToken)
    {
        await budget.Admitted.RestartPreparationAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(budget, cancellationToken).ConfigureAwait(false);
    }

    // Only the caller who uploaded the artifact can claim it; to anyone else it does not exist.
    private static async Task<(SceneIngestSource? Source, IResult? Error)> HoldAsync(
        HttpContext context, string reference, SceneUploadLimit limit)
    {
        var services = context.RequestServices;
        if (!services.GetRequiredService<IServiceProviderIsService>().SupportsStagedUploads())
        {
            return (null, BadRequest(context, "Staged uploads are not available on this server."));
        }

        if (IdempotencyCaller.Resolve(context)?.Fingerprint() is not { } owner)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status403Forbidden, "A staged upload can be used only by a caller the server can identify."));
        }

        var budget = services.GetRequiredService<SceneJobBudget>();
        var claim = new StagedArtifactClaim(reference, owner, $"scene-job:{budget.Admitted.JobId:N}");
        var staged = await services.GetRequiredService<StagedArtifactHolds>().HoldAsync(claim, context.RequestAborted).ConfigureAwait(false);
        budget.Admitted.HoldSource(staged);

        var sizeBytes = staged.Artifact.Reference.SizeBytes;
        var maxBytes = Math.Min(limit.MaxFileBytes, budget.MaxSourceBytes);
        if (sizeBytes > maxBytes)
        {
            throw budget.RefuseSource(limit.SourceKind, maxBytes, sizeBytes);
        }

        await budget.RenewAdmittedAsync(new SceneJobSource(limit.SourceKind, sizeBytes), context.RequestAborted).ConfigureAwait(false);
        return (new SceneIngestSource(staged, services.GetRequiredService<ILogger<SceneIngestSource>>()), null);
    }

    private async Task<byte[]> ReadExactlyAsync(Stream content, long sizeBytes, CancellationToken cancellationToken)
    {
        var bytes = new byte[sizeBytes];
        try
        {
            await content.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException exception)
        {
            LogReadFailed(_logger!, exception);
            throw StagedUploadException.ContentLost();
        }
        catch (IOException exception)
        {
            LogReadFailed(_logger!, exception);
            throw new StagedUploadException(StagedUploadFailure.StorageUnavailable, "The staged upload could not be read to its end.");
        }

        return bytes;
    }

    private static IResult BadRequest(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, detail);

    [LoggerMessage(EventId = 8564, Level = LogLevel.Warning, Message = "A staged upload could not be read to its end.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}

internal delegate Task<byte[]> SceneContentReader(IServiceProvider services, CancellationToken cancellationToken);

internal readonly record struct SceneIngestInput(SceneUploadLimit Limit, string Description);
