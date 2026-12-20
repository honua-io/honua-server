// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.OperationsToolset;

internal sealed class PermitAllSecretReferences : IRequestSecretReferenceResolver
{
    public RequestSecretReferenceDecision Evaluate(string? reference) => RequestSecretReferenceDecision.Permitted();

    public Task<DestinationBoundSecret> ResolveForDestinationsAsync(
        string reference, IReadOnlyList<Uri> destinations, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Operation executor tests never resolve a secret.");

    public Task<string> ResolveDataConnectionSecretAsync(string reference, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Operation executor tests never resolve a secret.");
}

internal static class ConnectImportTestDependencies
{
    public static AdminConnectImportDependencies Create(
        IHttpClientFactory factory, IHttpContextAccessor accessor, IAdminApiKeyStore? keys = null) => new()
        {
            HttpClientFactory = factory,
            HttpContextAccessor = accessor,
            AdminApiKeyStore = keys ?? new InMemoryAdminApiKeyStore(TimeProvider.System),
            Clock = TimeProvider.System,
            LineageAttestationStore = new OperationLineageAttestationStore(TimeProvider.System),
            SecretReferences = new PermitAllSecretReferences(),
        };
}
