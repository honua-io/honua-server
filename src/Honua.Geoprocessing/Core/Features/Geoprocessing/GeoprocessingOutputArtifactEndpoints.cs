// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Security;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal static class GeoprocessingOutputArtifactEndpoints
{
    private const string Tag = "Geoprocessing";
    private const int VerifyBufferBytes = 81920;
    private const long InMemorySpoolThresholdBytes = 1_048_576;

    public static IEndpointRouteBuilder MapGeoprocessingOutputArtifactEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/api/geoprocessing/jobs/{jobId}/artifacts/{artifactIndex:int}/content",
                GetArtifactContent)
            .WithTags(Tag)
            .WithName("GeoprocessingOutputArtifactContent")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Download a staged geoprocessing output artifact")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ExcludeFromDescription();

        return endpoints;
    }

    private static async Task<IResult> GetArtifactContent(
        string jobId,
        int artifactIndex,
        HttpContext context,
        IGeoprocessingJobService jobService)
    {
        try
        {
            return await GetArtifactContentCore(jobId, artifactIndex, context, jobService).ConfigureAwait(false);
        }
        catch (GeoprocessingOutputStoreUnavailableException exception)
        {
            return GeoprocessingProblemDetailsHelpers.StoreUnavailable(
                context, new GeoprocessingStoreUnavailableException(exception.Message));
        }
    }

    private static async Task<IResult> GetArtifactContentCore(
        string jobId,
        int artifactIndex,
        HttpContext context,
        IGeoprocessingJobService jobService)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "geoprocessing.getoutputartifactcontent");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, "Geoprocessing");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "GetOutputArtifactContent");
        activity?.SetTag(HonuaTelemetry.Tags.JobId, jobId);

        var gate = context.RequestServices.GetRequiredService<OperatorApprovalGate>();
        var authDecision = await gate.CheckAuthorizationAsync(
            context.User,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Job,
                Operation = OperatorOperation.Read
            },
            context.RequestAborted).ConfigureAwait(false);
        if (!authDecision.IsAllowed)
        {
            return AuthorizationError(authDecision.RequiresAuthentication);
        }

        ExecutionJobRecord job;
        try
        {
            job = await jobService.GetJobAsync(jobId, context.User, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (GeoprocessingNotFoundException)
        {
            return JobNotFound(jobId);
        }
        catch (GeoprocessingAuthorizationException exception)
        {
            return AuthorizationError(exception.RequiresAuthentication);
        }
        catch (GeoprocessingStoreUnavailableException exception)
        {
            return GeoprocessingProblemDetailsHelpers.StoreUnavailable(context, exception);
        }

        if (job.Spec.Kind != ExecutionJobKind.Geoprocessing)
        {
            return JobNotFound(jobId);
        }

        authDecision = await gate.CheckAuthorizationAsync(
            context.User,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Job,
                ResourceId = job.OperationId,
                Operation = OperatorOperation.Read
            },
            context.RequestAborted).ConfigureAwait(false);
        if (!authDecision.IsAllowed)
        {
            return AuthorizationError(authDecision.RequiresAuthentication);
        }

        if (job.Status != ExecutionJobStatus.Succeeded)
        {
            return ArtifactNotAvailable(jobId, artifactIndex);
        }

        try
        {
            _ = await jobService.GetJobResultsAsync(jobId, context.User, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (GeoprocessingNotFoundException)
        {
            return JobNotFound(jobId);
        }
        catch (GeoprocessingStoreUnavailableException exception)
        {
            return GeoprocessingProblemDetailsHelpers.StoreUnavailable(context, exception);
        }

        if (artifactIndex >= 0
            && artifactIndex < job.ArtifactReferences.Count
            && FeatureStreamArtifact.IsStreamReference(job.ArtifactReferences[artifactIndex]))
        {
            return await ServeFeatureStreamAsync(context, job, artifactIndex).ConfigureAwait(false);
        }

        if (artifactIndex < 0
            || artifactIndex >= job.ArtifactReferences.Count
            || !RasterOutputJson.TryDeserialize(job.ArtifactReferences[artifactIndex], out var descriptor)
            || descriptor is not StagedObjectRasterOutputDescriptor staged
            || !RasterOutputDescriptorValidator.Validate(staged).IsValid
            || !string.Equals(staged.JobId, job.OperationId, StringComparison.Ordinal)
            || staged.AttemptNumber != job.AttemptCount)
        {
            return ArtifactNotAvailable(jobId, artifactIndex);
        }

        var store = context.RequestServices.GetService<IGeoprocessingOutputObjectStore>();
        if (store is null
            || store.Provider != staged.Provider
            || !string.Equals(store.StoreReference, staged.StoreReference, StringComparison.Ordinal))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Artifact store unavailable",
                detail: "The staged output store for this artifact is not configured on this host.");
        }

        var stagingOptions = context.RequestServices
            .GetService<IOptionsMonitor<GeoprocessingOutputStagingOptions>>();
        var leaseDuration = stagingOptions?.CurrentValue.ReadLeaseDuration ?? TimeSpan.FromMinutes(15);
        if (!await store.TryAcquireReadLeaseAsync(
                staged.ObjectKey, leaseDuration, context.RequestAborted).ConfigureAwait(false))
        {
            return ArtifactNotAvailable(jobId, artifactIndex);
        }

        var stream = await store.OpenReadAsync(staged.ObjectKey, context.RequestAborted)
            .ConfigureAwait(false);
        return stream is null
            ? ArtifactNotAvailable(jobId, artifactIndex)
            : await ServeVerifiedArtifactAsync(context, staged, stream).ConfigureAwait(false);
    }

    private static async Task<IResult> ServeFeatureStreamAsync(
        HttpContext context,
        ExecutionJobRecord job,
        int artifactIndex)
    {
        var reference = job.ArtifactReferences[artifactIndex];
        var store = context.RequestServices.GetService<IGeoprocessingOutputObjectStore>();
        if (!GeoprocessingFeatureStreamResults.CanServe(reference, store))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Artifact store unavailable",
                detail: "The staged output store for this artifact is not configured on this host.");
        }

        var (outSrid, outSrError) = ParseFeatureStreamOutSr(context, job);
        if (outSrError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid outSR", detail: outSrError);
        }

        var artifact = new FeatureStreamArtifactRef(job, artifactIndex);
        var result = await SpoolFeatureStreamAsGeoJsonAsync(
            context, new FeatureStreamSpoolTarget(artifact, outSrid)).ConfigureAwait(false);
        if (result.ReprojectError is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "outSR could not be applied", detail: result.ReprojectError);
        }

        if (result.Spool is null)
        {
            return SpoolFailureResult(job.OperationId, artifactIndex, result.ErrorStatusCode);
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Stream(result.Spool, GeoprocessingFeatureStreamResults.MediaType, enableRangeProcessing: true);
    }

    private static IResult SpoolFailureResult(string jobId, int artifactIndex, int errorStatusCode)
        => errorStatusCode == StatusCodes.Status500InternalServerError
            ? Results.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Artifact integrity check failed",
                detail: "The feature stream artifact could not be read or verified.")
            : ArtifactNotAvailable(jobId, artifactIndex);

    private static (int? OutSrid, string? Error) ParseFeatureStreamOutSr(HttpContext context, ExecutionJobRecord job)
    {
        if (context.Request.Query.TryGetValue("outSR", out var queryValues))
        {
            var rawQuery = queryValues.ToString().Trim();
            if (!string.IsNullOrEmpty(rawQuery))
            {
                return int.TryParse(rawQuery, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? (parsed, null)
                    : (null, $"Query parameter 'outSR' value '{rawQuery}' must be a positive integer WKID.");
            }
        }

        var jobOutSr = job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerOutSr);
        return int.TryParse(jobOutSr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var jobSrid) && jobSrid > 0
            ? (jobSrid, null)
            : (null, null);
    }

    private static async Task<FeatureStreamSpoolResult> SpoolFeatureStreamAsGeoJsonAsync(
        HttpContext context,
        FeatureStreamSpoolTarget target)
    {
        var spool = CreateDeleteOnCloseSpool();
        try
        {
            await WriteFeatureStreamToSpoolAsync(context, target, spool).ConfigureAwait(false);
        }
        catch (FeatureStreamOutSrException exception)
        {
            await spool.DisposeAsync().ConfigureAwait(false);
            return new FeatureStreamSpoolResult(null, exception.Message, StatusCodes.Status400BadRequest);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            await spool.DisposeAsync().ConfigureAwait(false);
            var logger = context.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(GeoprocessingOutputArtifactEndpoints));
            if (logger is not null)
            {
                GeoprocessingOutputArtifactEndpointsLog.FeatureStreamSpoolFailed(
                    logger, target.Artifact.Job.OperationId, target.Artifact.Index, exception);
            }

            var statusCode = IsStreamUnavailable(exception)
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status500InternalServerError;
            return new FeatureStreamSpoolResult(null, null, statusCode);
        }
        catch
        {
            await spool.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        spool.Position = 0;
        return new FeatureStreamSpoolResult(spool, null);
    }

    private static bool IsStreamUnavailable(Exception exception)
        => exception is InvalidOperationException
            && string.Equals(exception.Message, "The shared feature stream is unavailable.", StringComparison.Ordinal);

    private static Task WriteFeatureStreamToSpoolAsync(
        HttpContext context,
        FeatureStreamSpoolTarget target,
        Stream spool)
    {
        var reader = context.RequestServices.GetService<IGeoprocessingFeatureStreamReader>();
        if (target.OutSrid is not { } outSrid)
        {
            return GeoprocessingImportArtifactWriter.WriteAsync(
                target.Artifact.Reference, target.Artifact.Job, spool, reader,
                DurableFeatureStream.MaximumBytes, DurableFeatureStream.MaximumBytes, context.RequestAborted);
        }

        var workingRaw = target.Artifact.Job.Spec.Parameters.GetValueOrDefault(GeoprocessingProtocolMetadataKeys.GPServerWorkingSr);
        var workingSrid = int.TryParse(workingRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        return FeatureStreamReprojectionWriter.WriteAsync(
            new FeatureStreamReprojectRequest
            {
                Reference = target.Artifact.Reference,
                Job = target.Artifact.Job,
                Destination = spool,
                Reader = reader,
                Services = context.RequestServices,
                OutSrid = outSrid,
                WorkingSrid = workingSrid,
            },
            context.RequestAborted);
    }

    private readonly record struct FeatureStreamArtifactRef(ExecutionJobRecord Job, int Index)
    {
        public string Reference => Job.ArtifactReferences[Index];
    }

    private readonly record struct FeatureStreamSpoolTarget(FeatureStreamArtifactRef Artifact, int? OutSrid);

    private readonly record struct FeatureStreamSpoolResult(Stream? Spool, string? ReprojectError, int ErrorStatusCode = 0);

    private static async Task<IResult> ServeVerifiedArtifactAsync(
        HttpContext context,
        StagedObjectRasterOutputDescriptor staged,
        Stream stream)
    {
        var checksum = staged.Content.Checksum!;
        var verifiedStream = await VerifyChecksumAndRewindAsync(
                stream, staged.Content, context.RequestAborted)
            .ConfigureAwait(false);
        if (verifiedStream is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Artifact integrity check failed",
                detail: "The staged output artifact failed checksum verification.");
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentDisposition = "attachment";

        var mediaType = RasterDescriptorChecks.ResolveSafeDownloadMediaType(staged.Content.MediaType);
        var entityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
            $"\"{checksum.Algorithm}:{checksum.Value}\"");
        return Results.Stream(
            verifiedStream,
            mediaType,
            fileDownloadName: null,
            lastModified: null,
            entityTag: entityTag,
            enableRangeProcessing: true);
    }

    private static async Task<Stream?> VerifyChecksumAndRewindAsync(
        Stream source,
        RasterContentIdentity content,
        CancellationToken cancellationToken)
    {
        var expected = ParseExpectedChecksum(content.Checksum!);
        if (expected is null)
        {
            await source.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        return source is FileStream or MemoryStream
            ? await VerifySeekableStreamAsync(source, expected.Value, cancellationToken).ConfigureAwait(false)
            : await SpoolAndVerifyStreamAsync(source, (expected.Value, content.SizeBytes), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Stream?> VerifySeekableStreamAsync(
        Stream source,
        ExpectedChecksum expected,
        CancellationToken cancellationToken)
    {
        try
        {
            var actual = await ComputeHashAsync(source, (expected.Algorithm, null, null), cancellationToken)
                .ConfigureAwait(false);
            if (actual is null || !CryptographicOperations.FixedTimeEquals(actual, expected.Digest))
            {
                await source.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            source.Position = 0;
            return source;
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<Stream?> SpoolAndVerifyStreamAsync(
        Stream source,
        (ExpectedChecksum Expected, long SizeBytes) target,
        CancellationToken cancellationToken)
    {
        if (target.SizeBytes < 0)
        {
            await source.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        Stream spool = target.SizeBytes <= InMemorySpoolThresholdBytes
            ? new MemoryStream((int)target.SizeBytes)
            : CreateDeleteOnCloseSpool();
        try
        {
            var actual = await ComputeHashAsync(source, (target.Expected.Algorithm, spool, target.SizeBytes), cancellationToken)
                .ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
            if (actual is null || !CryptographicOperations.FixedTimeEquals(actual, target.Expected.Digest))
            {
                await spool.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            spool.Position = 0;
            return spool;
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            await spool.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<byte[]?> ComputeHashAsync(
        Stream source,
        (HashAlgorithmName Algorithm, Stream? Destination, long? MaxBytes) target,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(target.Algorithm);
        var buffer = new byte[VerifyBufferBytes];
        long totalRead = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (target.MaxBytes is { } maxBytes && totalRead > maxBytes)
            {
                return null;
            }

            hash.AppendData(buffer, 0, read);
            if (target.Destination is not null)
            {
                await target.Destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        if (target.Destination is not null)
        {
            await target.Destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return hash.GetHashAndReset();
    }

    private static ExpectedChecksum? ParseExpectedChecksum(RasterChecksum checksum)
    {
        var algorithm = checksum.Algorithm switch
        {
            "sha256" => HashAlgorithmName.SHA256,
            "sha512" => HashAlgorithmName.SHA512,
            _ => default,
        };
        if (string.IsNullOrEmpty(algorithm.Name))
        {
            return null;
        }

        try
        {
            return new ExpectedChecksum(algorithm, Convert.FromHexString(checksum.Value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private readonly record struct ExpectedChecksum(HashAlgorithmName Algorithm, byte[] Digest);

    private static FileStream CreateDeleteOnCloseSpool()
        => new(
            PrivateTempFile.NewPath("honua-gp-dl-", ".spool"),
            PrivateTempFile.ApplyPrivateCreateNew(new FileStreamOptions
            {
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
            }));

    private static IResult AuthorizationError(bool requiresAuthentication)
        => Results.Problem(
            statusCode: requiresAuthentication
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status403Forbidden,
            title: requiresAuthentication ? "Authentication required" : "Permission denied",
            detail: requiresAuthentication
                ? "Authentication is required for this operation."
                : "You do not have permission to perform this operation.");

    private static IResult JobNotFound(string jobId)
        => Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Job not found",
            detail: $"Job '{jobId}' was not found.");

    private static IResult ArtifactNotAvailable(string jobId, int artifactIndex)
        => Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Artifact not available",
            detail: $"Job '{jobId}' has no downloadable staged artifact at index {artifactIndex}.");

}

internal static partial class GeoprocessingOutputArtifactEndpointsLog
{
    [LoggerMessage(
        EventId = 9920,
        Level = LogLevel.Warning,
        Message = "Failed to spool feature stream artifact {ArtifactIndex} for job {OperationId}")]
    public static partial void FeatureStreamSpoolFailed(
        ILogger logger,
        string operationId,
        int artifactIndex,
        Exception exception);
}
