// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class LayerValidationService
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "External storage connection {ConnectionId} for layer {StorageLayerId} could not be resolved.")]
    private partial void LogExternalConnectionResolutionFailed(int storageLayerId, string connectionId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "External storage connection {ConnectionId} for layer {StorageLayerId} is not a supported PostgreSQL connection ({FailureType}).")]
    private partial void LogExternalConnectionUnsupported(int storageLayerId, string connectionId, string failureType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "External storage connection {ConnectionId} for layer {StorageLayerId} could not be opened.")]
    private partial void LogExternalConnectionOpenFailed(int storageLayerId, string connectionId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Tables on external storage connection {ConnectionId} for layer {StorageLayerId} could not be read.")]
    private partial void LogExternalTableReadFailed(int storageLayerId, string connectionId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Mapped SQL query for layer {StorageLayerId} on storage connection {ConnectionId} could not be introspected.")]
    private partial void LogSqlQueryIntrospectionFailed(int storageLayerId, string? connectionId, Exception exception);
}
