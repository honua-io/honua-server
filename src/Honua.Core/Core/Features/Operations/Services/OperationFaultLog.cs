// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Operations.Services;

// An operation handle tells its caller the exception type only. The log keeps the exception itself, under the ids the
// handle carries.
internal sealed partial class OperationFaultLog(ILogger logger)
{
    internal void Record(OperationHandle envelope, string stage, Exception exception)
        => OperationFaulted(logger, envelope.OperationId, stage, envelope.OperationInstanceId, envelope.CorrelationId, exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Operation {OperationId} failed during {OperationStage}. Operation instance {OperationInstanceId}, correlation {CorrelationId}")]
    private static partial void OperationFaulted(
        ILogger logger, string operationId, string operationStage, string operationInstanceId, string? correlationId, Exception exception);
}
