// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;

namespace Honua.Core.Features.Security;

// The value is released only for a request to an origin the policy bound it to.
public sealed class DestinationBoundSecret
{
    private readonly string _value;

    public DestinationBoundSecret(string value, IEnumerable<Uri> destinations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentNullException.ThrowIfNull(destinations);
        _value = value;
        Origins = destinations.Select(RequestSecretDestination.OriginOf).ToArray();
    }

    public IReadOnlyList<Uri> Origins { get; }

    public string RevealFor(Uri? requestUri)
        => RequestSecretDestination.IsAmong(Origins, requestUri)
            ? _value
            : throw new RequestSecretReferenceException(RequestSecretReferenceException.UnboundDestinationMessage);

    public override string ToString() => $"secret bound to {string.Join(", ", Origins)}";
}
