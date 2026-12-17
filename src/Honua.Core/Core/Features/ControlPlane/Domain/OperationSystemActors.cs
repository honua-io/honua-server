// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.ControlPlane.Domain;

public static class OperationSystemActors
{
    public const string PublicationTargetGuard = "system:publication-target-guard";

    public const string StyleTargetGuard = "system:style-target-guard";

    public static bool IsSystem(string? actor)
        => string.Equals(actor, PublicationTargetGuard, StringComparison.Ordinal)
            || string.Equals(actor, StyleTargetGuard, StringComparison.Ordinal);
}
