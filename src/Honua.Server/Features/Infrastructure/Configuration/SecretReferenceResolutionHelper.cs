// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Helpers;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal readonly record struct SecretResolutionContext(
    ISecretProvider? SecretProvider,
    string SettingName);

internal static class SecretReferenceResolutionHelper
{
    private static readonly FrozenSet<string> KnownReferencePrefixes = new[]
    {
        "env",
        "aws",
        "azure",
        "gcp",
        "vault",
        "file",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsSecretReference(string? value, ISecretProvider? secretProvider = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (secretProvider?.IsSecretReference(value) == true)
        {
            return true;
        }

        var colonIndex = value.IndexOf(':', StringComparison.Ordinal);
        return colonIndex > 0 && KnownReferencePrefixes.Contains(value[..colonIndex]);
    }

    internal static string? TryResolveSync(string? value, string settingName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (SecretReferenceResolver.IsEnvironmentReference(value))
        {
            return TryResolveEnvironment(value, settingName);
        }

        return IsSecretReference(value) ? null : value;
    }

    internal static async Task<string?> ResolveAsync(
        string? value,
        SecretResolutionContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!IsSecretReference(value, context.SecretProvider))
        {
            return value;
        }

        if (context.SecretProvider is { } provider && provider.IsSecretReference(value))
        {
            return await TryResolveViaProviderAsync(provider, value, cancellationToken).ConfigureAwait(false);
        }

        return SecretReferenceResolver.IsEnvironmentReference(value)
            ? TryResolveEnvironment(value, context.SettingName)
            : null;
    }

    private static async Task<string?> TryResolveViaProviderAsync(
        ISecretProvider provider,
        string secretRef,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolved = await provider.GetSecretAsync(secretRef, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? TryResolveEnvironment(string value, string settingName)
    {
        try
        {
            var resolved = SecretReferenceResolver.ResolveEnvironmentReference(value, settingName);
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
