// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Guardrails.Domain;

public static class BuiltInGuardrailActions
{
    public static bool TryGetTier(string action, out GuardrailTier tier)
    {
        tier = GuardrailTier.Blocked;
        return false;
    }
}
