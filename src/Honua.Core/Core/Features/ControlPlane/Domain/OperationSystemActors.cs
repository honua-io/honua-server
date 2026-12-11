// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.ControlPlane.Domain;

/// <summary>The server components that resolve proposals on their own, audited as the system rather than a person.</summary>
public static class OperationSystemActors
{
    /// <summary>Rejects a publish proposal whose target service or folder changed after it was proposed.</summary>
    public const string PublicationTargetGuard = "system:publication-target-guard";

    /// <summary>Whether <paramref name="actor"/> is one of the server's own components.</summary>
    /// <param name="actor">The resolving actor.</param>
    /// <returns>True for a system actor.</returns>
    public static bool IsSystem(string? actor) => string.Equals(actor, PublicationTargetGuard, StringComparison.Ordinal);
}
