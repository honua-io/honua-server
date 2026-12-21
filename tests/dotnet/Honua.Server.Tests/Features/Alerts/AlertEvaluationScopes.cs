// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Server.Tests.Features.Alerts;

internal static class AlertEvaluationScopes
{
    public static AlertEvaluationScope EveryRule { get; } =
        new(Enum.GetValues<AlertTriggerType>().ToHashSet(), AlertEdition.Enterprise);
}
