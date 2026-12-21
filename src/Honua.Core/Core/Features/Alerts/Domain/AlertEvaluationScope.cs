// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Alerts.Domain;

// The rules background evaluation may run: a licensed trigger and a declared tier within the edition.
public sealed record AlertEvaluationScope(IReadOnlySet<AlertTriggerType> AllowedTriggers, AlertEdition Edition)
{
    public bool Allows(AlertRuleDefinition rule)
        => AllowedTriggers.Contains(rule.TriggerType) && rule.EditionRequired <= Edition;
}
