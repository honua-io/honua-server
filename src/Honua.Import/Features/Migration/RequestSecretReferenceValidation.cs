// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Configuration;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Migration;

internal static class RequestSecretReferenceValidation
{
    public static string? Validate(IServiceProvider serviceProvider, string? secretReference, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (string.IsNullOrWhiteSpace(secretReference))
        {
            return null;
        }

        var resolver = serviceProvider.GetService<IRequestSecretReferenceResolver>();
        if (resolver is null)
        {
            return $"{fieldName}: {RequestSecretReferenceException.ClientSafeMessage}";
        }

        var decision = resolver.Evaluate(secretReference);
        return decision.IsPermitted ? null : $"{fieldName}: {decision.Reason}";
    }

    public static async Task<DestinationBoundSecret> ResolveRequiredAsync(
        IServiceProvider serviceProvider,
        RequiredRequestSecret secret,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var resolver = serviceProvider.GetService<IRequestSecretReferenceResolver>() ?? throw NotResolved(secret);

        try
        {
            return await resolver.ResolveForDestinationsAsync(secret.Reference, secret.Destinations, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestSecretReferenceException)
        {
            throw NotResolved(secret);
        }
    }

    private static SecretNotFoundException NotResolved(RequiredRequestSecret secret)
        => new(secret.Reference, $"{secret.Description} secret reference could not be resolved.");
}

internal readonly record struct RequiredRequestSecret(string Reference, string Description, IReadOnlyList<Uri> Destinations);
