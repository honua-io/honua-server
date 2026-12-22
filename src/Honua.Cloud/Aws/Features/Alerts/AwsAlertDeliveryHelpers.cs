// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon.Runtime;

namespace Honua.Alerts;

internal static class AwsAlertDeliveryHelpers
{
    // Permanent client errors are not retried, because retrying a 4xx only loops the alert pipeline.
    internal static bool IsRetryable(Exception ex)
    {
        // AmazonClientException covers SDK-side failures that never reached AWS
        // (DNS, sockets, credential resolution); the request was not rejected, so
        // a retry is worthwhile. It is a sibling of AmazonServiceException in the
        // SDK v4 hierarchy, so check it before the service-exception branch.
        if (ex is not AmazonServiceException serviceEx)
        {
            return true;
        }

        return IsRetryableStatus(serviceEx.StatusCode);
    }

    internal static bool IsRetryableStatus(HttpStatusCode statusCode)
        => (int)statusCode == 0
            || statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;
}
