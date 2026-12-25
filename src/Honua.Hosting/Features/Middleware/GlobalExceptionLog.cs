// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Middleware;

internal static partial class GlobalExceptionLog
{
    [LoggerMessage(
        EventId = 5020,
        Level = LogLevel.Information,
        Message = "Fast-path exception {ExceptionType} handled in {RequestPath} [CorrelationId: {CorrelationId}]: {ErrorMessage}")]
    public static partial void FastPathExceptionHandled(
        ILogger logger,
        string exceptionType,
        string requestPath,
        string correlationId,
        string errorMessage,
        Exception exception);

    [LoggerMessage(
        EventId = 5021,
        Level = LogLevel.Warning,
        Message = "Database unavailable for {RequestPath} [CorrelationId: {CorrelationId}]: {FailureClass}")]
    public static partial void DatabaseUnavailable(
        ILogger logger,
        string requestPath,
        string correlationId,
        string failureClass,
        Exception exception);

    [LoggerMessage(
        EventId = 5032,
        Level = LogLevel.Warning,
        Message = "No database connection became free in this server's pool for {RequestPath} [CorrelationId: {CorrelationId}]")]
    public static partial void ConnectionPoolExhausted(
        ILogger logger,
        string requestPath,
        string correlationId,
        Exception exception);

    [LoggerMessage(
        EventId = 5033,
        Level = LogLevel.Warning,
        Message = "The database accepted the connection but did not answer in time for {RequestPath} [CorrelationId: {CorrelationId}]")]
    public static partial void DatabaseAnswerTimedOut(
        ILogger logger,
        string requestPath,
        string correlationId,
        Exception exception);
}
