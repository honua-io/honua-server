// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.CloudFront.Model;
using Amazon.Runtime;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;

namespace Honua.Cloud.Aws.Features.Cdn;

internal sealed partial class CloudFrontCdnInvalidator(
    Func<CreateInvalidationRequest, CancellationToken, Task<CreateInvalidationResponse>> createInvalidation,
    string distributionId,
    ILogger<CloudFrontCdnInvalidator> logger) : ICdnInvalidator
{
    // CloudFront accepts at most this many paths in one invalidation request.
    internal const int MaxPathsPerRequest = 3000;

    private static readonly HashSet<string> BusyErrorCodes =
        new(StringComparer.Ordinal) { "TooManyInvalidationsInProgress", "Throttling", "ThrottlingException" };

    public async Task<CdnInvalidationResult> InvalidateAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var distinctPaths = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (distinctPaths.Length == 0)
        {
            return new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, string.Empty);
        }

        var invalidationIds = new List<string>();
        try
        {
            foreach (var batch in distinctPaths.Chunk(MaxPathsPerRequest))
            {
                var response = await createInvalidation(RequestFor(batch), cancellationToken).ConfigureAwait(false);
                invalidationIds.Add(response.Invalidation.Id);
            }
        }
        catch (Exception exception) when (exception is AmazonServiceException or AmazonClientException or HttpRequestException or TimeoutException)
        {
            var errorCode = (exception as AmazonServiceException)?.ErrorCode ?? exception.GetType().Name;
            var detail = invalidationIds.Count == 0
                ? errorCode
                : $"{errorCode};submitted={string.Join(',', invalidationIds)}";
            Log.InvalidationFailed(logger, exception, distributionId, distinctPaths.Length, detail);
            return new CdnInvalidationResult(
                BusyErrorCodes.Contains(errorCode) ? CdnInvalidationOutcome.Busy : CdnInvalidationOutcome.Failed,
                detail);
        }

        var submittedIds = string.Join(',', invalidationIds);
        var submittedPaths = string.Join(' ', distinctPaths);
        Log.InvalidationSubmitted(logger, distributionId, submittedIds, submittedPaths);
        return new CdnInvalidationResult(CdnInvalidationOutcome.Submitted, submittedIds);
    }

    private CreateInvalidationRequest RequestFor(string[] batch) => new()
    {
        DistributionId = distributionId,
        InvalidationBatch = new InvalidationBatch
        {
            CallerReference = Guid.NewGuid().ToString("N"),
            Paths = new Paths { Quantity = batch.Length, Items = [.. batch] },
        },
    };

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 10300,
            Level = LogLevel.Information,
            Message = "CloudFront invalidation submitted. distribution={DistributionId} invalidation={InvalidationIds} paths={Paths}")]
        public static partial void InvalidationSubmitted(ILogger logger, string distributionId, string invalidationIds, string paths);

        [LoggerMessage(
            EventId = 10301,
            Level = LogLevel.Error,
            Message = "CloudFront invalidation failed. distribution={DistributionId} paths={PathCount} error={ErrorCode}")]
        public static partial void InvalidationFailed(
            ILogger logger, Exception exception, string distributionId, int pathCount, string errorCode);
    }
}
