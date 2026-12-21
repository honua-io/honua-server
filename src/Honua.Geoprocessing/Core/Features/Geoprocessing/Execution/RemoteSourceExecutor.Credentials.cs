// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed partial class RemoteSourceExecutor
{
    private readonly record struct SourceSecretContext(StepInputReader Inputs, IServiceProvider Services, Uri? Destination);

    private static Uri? ServiceUrlDestination(string? serviceUrl)
        => Uri.TryCreate(serviceUrl, UriKind.Absolute, out var destination) ? destination : null;

    private static async Task<GeoservicesCredentialDescriptor?> ResolveFeatureServiceCredentialsAsync(
        SourceSecretContext context,
        CancellationToken cancellationToken)
    {
        var token = await ResolveSecretOrInlineAsync(context, ("token", "tokenSecretReference"), cancellationToken)
            .ConfigureAwait(false);
        var username = context.Inputs.TryGet("username", out var user) ? user : null;
        var password = await ResolveSecretOrInlineAsync(context, ("password", "passwordSecretReference"), cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(token.Value) && string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        return new GeoservicesCredentialDescriptor
        {
            Mode = !string.IsNullOrWhiteSpace(token.Value)
                ? GeoservicesAuthenticationModes.Token
                : GeoservicesAuthenticationModes.Basic,
            AccessToken = token.Value,
            Username = username,
            Password = password.Value,
            ResolvedSecretOrigins = token.Origins.Count > 0 ? token.Origins : password.Origins
        };
    }

    private static async Task<(string? Value, IReadOnlyList<Uri> Origins)> ResolveSecretOrInlineAsync(
        SourceSecretContext context,
        (string Inline, string SecretReference) keys,
        CancellationToken cancellationToken)
    {
        if (context.Inputs.TryGet(keys.SecretReference, out var secretReference) && !string.IsNullOrWhiteSpace(secretReference))
        {
            var secret = await ResolveRequestSecretReferenceAsync(context, secretReference!, cancellationToken).ConfigureAwait(false);
            return (secret.RevealFor(context.Destination), secret.Origins);
        }

        return (context.Inputs.TryGet(keys.Inline, out var inline) ? inline : null, []);
    }

    // A secret reference is required because an inline password would be stored in cleartext on the durable job spec.
    private static async Task<DestinationBoundSecret?> ResolveSecretPasswordOnlyAsync(
        SourceSecretContext context,
        CancellationToken cancellationToken)
    {
        if (context.Inputs.TryGet("password", out _))
        {
            throw new TransformInputException(
                "inline 'password' is not accepted for this source type; " +
                "use 'passwordSecretReference' to reference a stored secret.");
        }

        if (!context.Inputs.TryGet("passwordSecretReference", out var secretReference) ||
            string.IsNullOrWhiteSpace(secretReference))
        {
            return null;
        }

        return await ResolveRequestSecretReferenceAsync(context, secretReference!, cancellationToken).ConfigureAwait(false);
    }

    // Step inputs are caller-supplied, so their secret references resolve only through the operator policy
    // and only for the service URL the step reads from.
    private static async Task<DestinationBoundSecret> ResolveRequestSecretReferenceAsync(
        SourceSecretContext context,
        string secretReference,
        CancellationToken cancellationToken)
    {
        var resolver = context.Services.GetService<IRequestSecretReferenceResolver>();
        if (resolver is null)
        {
            throw new TransformInputException("a secret reference was supplied but no secret resolver is configured.");
        }

        if (context.Destination is null)
        {
            throw new TransformInputException("a secret reference requires an absolute serviceUrl to bind it to.");
        }

        try
        {
            return await resolver.ResolveForDestinationsAsync(secretReference, [context.Destination], cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestSecretReferenceException)
        {
            throw new TransformInputException("the secret reference is not permitted or could not be resolved.");
        }
    }
}
