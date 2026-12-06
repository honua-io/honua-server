// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

internal static class AdminPasswordValidation
{
    internal const string TooShortMessage =
        "Admin password must be at least 16 characters outside Development and Test environments";

    internal const string MissingCharacterClassMessage =
        "Admin password must contain uppercase, lowercase, digit, and special characters outside Development and Test environments";

    private const int MinimumLength = 16;

    // The one rule every startup path applies to a literal admin password outside Development and Test.
    public static string? ComplexityViolation(string adminPassword)
    {
        if (adminPassword.Length < MinimumLength)
        {
            return TooShortMessage;
        }

        var hasUpper = adminPassword.Any(char.IsUpper);
        var hasLower = adminPassword.Any(char.IsLower);
        var hasDigit = adminPassword.Any(char.IsDigit);
        var hasSpecial = adminPassword.Any(static character => !char.IsLetterOrDigit(character));

        return hasUpper && hasLower && hasDigit && hasSpecial ? null : MissingCharacterClassMessage;
    }

    private static void ValidatePasswordComplexity(string adminPassword)
    {
        if (ComplexityViolation(adminPassword) is { } violation)
        {
            throw new InvalidOperationException(violation);
        }
    }

    public static bool IsAwsSecretsManagerReference(string? value) =>
        value?.StartsWith("aws:secretsmanager:", StringComparison.OrdinalIgnoreCase) == true;

    public static void ValidateForEnvironment(string? adminPassword, string? environmentName)
    {
        if (!string.IsNullOrEmpty(adminPassword) &&
            !string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase))
        {
            ValidatePasswordComplexity(adminPassword);
        }
    }
}
