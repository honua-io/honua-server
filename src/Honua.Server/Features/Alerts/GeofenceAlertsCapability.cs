// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Capabilities;
using Microsoft.Extensions.Configuration;

namespace Honua.Alerts;

// Customer alerting (zones, rules and the Operate alert list) is served only when this Preview capability is on.
internal static class GeofenceAlertsCapability
{
    public const string Id = "alerts.geofence";

    public static bool IsEnabled(IConfiguration configuration)
        => CapabilityFlagOptions.IsExperimentalEnabled(configuration, Id);
}
