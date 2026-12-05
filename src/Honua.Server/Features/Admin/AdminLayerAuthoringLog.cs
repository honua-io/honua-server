// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin;

internal sealed class AdminLayerAuthoringEndpointsLog;

internal static partial class AdminLayerAuthoringLog
{
    [LoggerMessage(EventId = 9690, Level = LogLevel.Warning, Message = "Reading foreign keys for layer {StorageLayerId} failed")]
    public static partial void ForeignKeyIntrospectionFailed(ILogger logger, int storageLayerId, Exception exception);
}
