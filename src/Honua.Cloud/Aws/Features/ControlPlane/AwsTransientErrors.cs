// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon.Runtime;

namespace Honua.Cloud.Aws.Features.ControlPlane;

internal static class AwsTransientErrors
{
    // AmazonClientException is raised before a request is sent, such as when the credential endpoint does not answer.
    public static bool IsUnreachable(Exception ex)
        => ex is AmazonClientException || IsConnectionFailure(ex) || IsConnectionFailure(ex.InnerException);

    // HttpClient reports its own timeout as a cancellation whose inner exception is a TimeoutException;
    // a cancellation requested by the caller has no such inner exception.
    public static bool IsConnectionFailure(Exception? ex)
        => ex is HttpRequestException or IOException or TimeoutException or
            OperationCanceledException { InnerException: TimeoutException };

    public static bool IsTransient(Exception ex)
        => IsUnreachable(ex) || ex is AmazonServiceException service && (HasRetryableStatus(service) || IsThrottled(service));

    private static bool HasRetryableStatus(AmazonServiceException ex)
        => ex.StatusCode is HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.TooManyRequests;

    private static bool IsThrottled(AmazonServiceException ex)
        => ex.ErrorCode is "Throttling" or "ThrottlingException" or "RequestLimitExceeded" or "TooManyRequestsException";
}
