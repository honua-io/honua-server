// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    // Direct file links are part of a full administrator's view of a job. Server routes and artifact ids stay for every reader.
    private bool IncludesFileLinks(ClaimsPrincipal user) => AdminDataReadAuthority.CoversEveryLayer(user, serviceProvider);

    private static ConsoleJobArtifact[] WithoutFileLinks(ConsoleJobArtifact[] artifacts) => [.. artifacts.Select(WithoutFileLink)];

    private static ConsoleJobStep[] WithoutFileLinks(ConsoleJobStep[] steps)
        => [.. steps.Select(static step => step with
        {
            Artifacts = step.Artifacts?.Select(static artifact => artifact with { Label = WithoutFileLink(artifact.Label) }).ToArray(),
        })];

    private static ConsoleJobArtifact WithoutFileLink(ConsoleJobArtifact artifact)
    {
        var linkWithheld = IsFileLink(artifact.ProviderLink);
        return artifact with
        {
            ArtifactId = WithoutFileLink(artifact.ArtifactId),
            Availability = linkWithheld ? "Redacted" : artifact.Availability,
            ProviderLink = linkWithheld ? null : artifact.ProviderLink,
            Message = linkWithheld ? "The file link is part of a full administrator's view of the job." : artifact.Message,
        };
    }

    private static string WithoutFileLink(string identifier)
        => IsFileLink(identifier) ? RedactedIdentifier(identifier) : identifier;

    private static bool IsFileLink(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https");
}
