// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Features.Identity.Domain;

namespace Honua.Core.Features.Identity.Abstractions;

public sealed record CreateLocalUserInput(
    string Username,
    string DisplayName,
    string? Email,
    string PasswordHash,
    IReadOnlyList<string> Roles);

public sealed record LocalUserCredential(
    ManagedUser User,
    string PasswordHash);

public interface ILocalUserStore
{
    Task<ManagedUser?> CreateLocalUserAsync(
        CreateLocalUserInput input,
        CancellationToken cancellationToken = default);

    Task<ManagedUser?> UpdateLocalUserPasswordHashAsync(
        string userId,
        string passwordHash,
        CancellationToken cancellationToken = default);

    Task<LocalUserCredential?> FindLocalUserWithPasswordAsync(
        string username,
        CancellationToken cancellationToken = default);
}

public static class LocalUserPasswordHasher
{
    private const string FormatPrefix = "pbkdf2-sha512";
    private const int DefaultIterations = 210_000;
    private const int SaltSizeBytes = 16;
    private const int KeySizeBytes = 32;

    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA512,
            KeySizeBytes);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{FormatPrefix}${DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(derived)}");
    }

    public static bool Verify(string password, string? encodedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
        {
            return false;
        }

        var parts = encodedHash.Split('$');
        if (parts.Length != 4
            || !string.Equals(parts[0], FormatPrefix, StringComparison.Ordinal)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)
            || iterations is < 10_000 or > 2_000_000)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length < 8 || expected.Length is < 16 or > 128)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA512,
            expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
