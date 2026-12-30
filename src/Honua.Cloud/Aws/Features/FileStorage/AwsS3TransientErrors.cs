// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon.Runtime;
using Honua.Core.Exceptions;

namespace Honua.FileStorage;

internal static class AwsS3TransientErrors
{
    internal const int DefaultRetryAfterSeconds = 5;

    internal static async Task<T> ExecuteAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (AmazonServiceException ex) when (IsTransientServiceUnavailable(ex))
        {
            throw WrapUnavailable(ex);
        }
        catch (Exception ex) when (IsNonCallerTimeout(ex, cancellationToken))
        {
            throw WrapUnavailable(ex);
        }
    }

    internal static bool IsTransientOrTimeout(Exception exception, CancellationToken cancellationToken)
        => (exception is AmazonServiceException awsEx && IsTransientServiceUnavailable(awsEx))
            || IsNonCallerTimeout(exception, cancellationToken);

    internal static bool IsTransientServiceUnavailable(AmazonServiceException exception)
        => exception.StatusCode is HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.BadGateway
            or HttpStatusCode.GatewayTimeout
            || IsTransientErrorCode(exception.ErrorCode);

    internal static bool IsNonCallerTimeout(Exception exception, CancellationToken cancellationToken)
        => exception is TimeoutException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    internal static ServiceUnavailableException WrapUnavailable(Exception exception)
        => new(
            "Object storage is temporarily unavailable. Please try again later.",
            DefaultRetryAfterSeconds,
            exception);

    private static bool IsTransientErrorCode(string? errorCode)
        => string.Equals(errorCode, "SlowDown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "ServiceUnavailable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "RequestTimeout", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "Throttling", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "ThrottlingException", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "RequestLimitExceeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "PriorRequestNotComplete", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "TransactionInProgressException", StringComparison.OrdinalIgnoreCase);
}
