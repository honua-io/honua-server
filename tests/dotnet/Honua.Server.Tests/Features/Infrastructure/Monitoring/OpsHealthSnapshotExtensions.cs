// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

internal static class OpsHealthSnapshotExtensions
{
    internal static OpsHealthSnapshotResponse WithUnmeasuredErrorRate(this OpsHealthSnapshotResponse snapshot)
    {
        var typeInfo = OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse;
        var json = JsonSerializer.SerializeToNode(snapshot, typeInfo)!;
        json["database"]!["errorRate"] = null;
        return json.Deserialize(typeInfo)!;
    }
}
