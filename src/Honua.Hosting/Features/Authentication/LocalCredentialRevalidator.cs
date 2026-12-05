// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Authentication;

internal static class LocalCredentialRevalidator
{
    public static async Task<ManagedUser?> ValidateAsync(
        IServiceProvider services,
        LocalCredentialBinding binding,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(binding.UserId) || string.IsNullOrWhiteSpace(binding.PasswordVersion))
        {
            return null;
        }

        var store = services.GetService<ILocalUserStore>();
        if (store is null)
        {
            return null;
        }

        var credential = await store
            .FindLocalUserWithPasswordAsync(binding.UserId, cancellationToken)
            .ConfigureAwait(false);
        if (credential is null || !credential.User.IsActive)
        {
            return null;
        }

        var currentVersion = PortalCredentialSourceVersion.ForAdminPassword(credential.PasswordHash);
        var currentBytes = Encoding.UTF8.GetBytes(currentVersion);
        var expectedBytes = Encoding.UTF8.GetBytes(binding.PasswordVersion);
        return CryptographicOperations.FixedTimeEquals(currentBytes, expectedBytes)
            ? credential.User
            : null;
    }

    public static AdminAuthSessionClaim[] ReplaceRoleClaims(
        IReadOnlyList<AdminAuthSessionClaim> claims,
        IReadOnlyList<string> roles)
    {
        var filtered = claims
            .Where(static claim =>
                !string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var role in roles
            .Where(static role => !string.IsNullOrWhiteSpace(role))
            .Select(static role => role.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            filtered.Add(new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = role });
        }

        return filtered.ToArray();
    }
}
