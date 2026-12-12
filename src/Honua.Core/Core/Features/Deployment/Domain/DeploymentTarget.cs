// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Deployment.Domain;

public sealed record DeploymentTarget
{
    public required string TargetId { get; init; }

    public required DeploymentKind Kind { get; init; }

    public required HostingMode HostingMode { get; init; }

    public string? RoutePrefix { get; init; }

    public string? Environment { get; init; }

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
}
