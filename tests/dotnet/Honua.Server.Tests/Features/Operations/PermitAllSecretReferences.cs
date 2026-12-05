// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;

namespace Honua.Server.Tests.Features.OperationsToolset;

internal sealed class PermitAllSecretReferences : IRequestSecretReferenceResolver
{
    public RequestSecretReferenceDecision Evaluate(string? reference) => RequestSecretReferenceDecision.Permitted();

    public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Operation executor tests never resolve a secret.");
}
