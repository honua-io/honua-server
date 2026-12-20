// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security;

// Binds references that start with ReferencePrefix to the origins (scheme, host and port) they may be sent to.
public sealed class RequestSecretDestinationBinding
{
    public string ReferencePrefix { get; init; } = string.Empty;

    public IReadOnlyList<string> Destinations { get; init; } = [];

    internal bool Covers(RequestSecretReference reference)
        => RequestSecretReference.TryParse(ReferencePrefix, out var prefix)
           && string.Equals(prefix.Provider, reference.Provider, StringComparison.Ordinal)
           && reference.Identifier.StartsWith(prefix.Identifier, StringComparison.Ordinal);

    internal bool Permits(Uri destination)
        => Destinations.Any(entry =>
            RequestSecretDestination.TryParseOrigin(entry, out var origin)
            && RequestSecretDestination.IsAmong([origin], destination));

    internal IEnumerable<string> Validate(string path)
    {
        if (!RequestSecretReference.TryParse(ReferencePrefix, out _))
        {
            yield return $"{path}:ReferencePrefix must be '<provider>:<identifier-prefix>'.";
        }

        if (Destinations.Count == 0)
        {
            yield return $"{path}:Destinations is empty, so the binding permits no destination.";
        }

        for (var index = 0; index < Destinations.Count; index++)
        {
            if (!RequestSecretDestination.TryParseOrigin(Destinations[index], out _))
            {
                yield return $"{path}:Destinations:{index} must be an absolute http or https origin with no path, query or credentials.";
            }
        }
    }
}
