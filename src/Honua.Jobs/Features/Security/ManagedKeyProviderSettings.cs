// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Configuration;

namespace Honua.ControlPlane.Security;

internal enum ManagedKeyRequirement
{
    ManagedOnly,
    AllowEphemeral
}

internal enum ManagedKeyUse
{
    Server,
    Worker
}

internal sealed class ManagedKeyProviderSettings
{
    private readonly record struct AwsKeySelection(string KeyArn, IReadOnlyList<string>? AllowedDecryptKeyArns);

    private const string Section = "Operations:SecretChannel";
    private AwsKeySelection? _awsRingKey;
    private AwsKeySelection? _awsConnectionKey;
    private VaultTransitSettings? _vault;

    public bool IsManaged => _awsRingKey is not null || _vault is not null;

    public static ManagedKeyProviderSettings ReadServer(IConfiguration configuration, ManagedKeyRequirement requirement)
        => Read(configuration, requirement, ManagedKeyUse.Server);

    public static ManagedKeyProviderSettings ReadWorker(IConfiguration configuration, ManagedKeyRequirement requirement)
        => Read(configuration, requirement, ManagedKeyUse.Worker);

    private static ManagedKeyProviderSettings Read(
        IConfiguration configuration, ManagedKeyRequirement requirement, ManagedKeyUse use)
    {
        var section = configuration.GetSection(Section);
        return section["KeyRingProvider"]?.Trim() switch
        {
            null or "" when requirement == ManagedKeyRequirement.AllowEphemeral => new(),
            "AwsKms" => ReadAws(section, use),
            "VaultTransit" => new() { _vault = VaultTransitSettings.Read(section, use) },
            _ => throw new InvalidOperationException(
                $"'{Section}:KeyRingProvider' must select AwsKms or VaultTransit.")
        };
    }

    public IManagedWrappingKey CreateKeyRingKey(Func<string, IEnumerable<string>?, IManagedWrappingKey> createAwsKey)
        => Create(_awsRingKey, _vault?.RingKey, createAwsKey);

    public IManagedWrappingKey CreateConnectionKey(Func<string, IEnumerable<string>?, IManagedWrappingKey> createAwsKey)
    {
        if (IsManaged && _awsConnectionKey is null && _vault?.ConnectionKey is null)
        {
            throw new InvalidOperationException("Saved connection wrapping requires a managed connection key.");
        }

        return Create(_awsConnectionKey, _vault?.ConnectionKey, createAwsKey);
    }

    private IManagedWrappingKey Create(
        AwsKeySelection? awsKey,
        string? vaultKey,
        Func<string, IEnumerable<string>?, IManagedWrappingKey> createAwsKey)
    {
        if (awsKey is { } aws)
        {
            return createAwsKey(aws.KeyArn, aws.AllowedDecryptKeyArns);
        }

        return _vault is not null && vaultKey is not null
            ? new VaultTransitWrappingKey(_vault, vaultKey)
            : new EphemeralWrappingKey();
    }

    private static ManagedKeyProviderSettings ReadAws(IConfigurationSection section, ManagedKeyUse use)
    {
        var ring = ReadKeyArn(section, "AwsKmsKeyArn");
        var ringAllowed = ReadKeyArnList(section, "AwsKmsAllowedDecryptKeyArns", ring);
        var connection = use == ManagedKeyUse.Server ? ReadKeyArn(section, "AwsKmsConnectionKeyArn") : null;
        var connectionAllowed = connection is not null
            ? ReadKeyArnList(section, "AwsKmsConnectionAllowedDecryptKeyArns", connection)
            : [];
        if (connection is not null)
        {
            foreach (var ringKey in new[] { ring }.Concat(ringAllowed))
            {
                foreach (var connectionKey in new[] { connection }.Concat(connectionAllowed))
                {
                    EnsureDistinct(AwsKeyIdentity(ringKey), AwsKeyIdentity(connectionKey));
                }
            }
        }

        return new ManagedKeyProviderSettings
        {
            _awsRingKey = new AwsKeySelection(ring, ringAllowed.Count > 0 ? ringAllowed : null),
            _awsConnectionKey = connection is not null
                ? new AwsKeySelection(connection, connectionAllowed.Count > 0 ? connectionAllowed : null)
                : null
        };
    }

    private static string AwsKeyIdentity(string arn)
    {
        var keyId = arn[(arn.LastIndexOf('/') + 1)..];
        // KMS multi-Region replicas share the same key ID and cryptographic key material.
        return keyId.StartsWith("mrk-", StringComparison.OrdinalIgnoreCase) ? keyId : arn;
    }

    private static string ReadKeyArn(IConfigurationSection section, string setting)
    {
        var value = Require(section, setting);
        ValidateKeyArn(value, $"{Section}:{setting}");
        return value;
    }

    private static List<string> ReadKeyArnList(IConfigurationSection section, string setting, string activeKeyArn)
    {
        var listSection = section.GetSection(setting);
        var values = new List<string>();
        var children = listSection.GetChildren().ToArray();
        if (children.Length > 0)
        {
            foreach (var child in children)
            {
                if (!string.IsNullOrWhiteSpace(child.Value))
                {
                    values.Add(child.Value.Trim());
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(listSection.Value))
        {
            foreach (var item in listSection.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                values.Add(item);
            }
        }

        var activeRegion = activeKeyArn.Split(':')[3];
        var fullSettingName = $"{Section}:{setting}";
        foreach (var arn in values)
        {
            ValidateKeyArn(arn, fullSettingName);
            if (!string.Equals(arn.Split(':')[3], activeRegion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"'{fullSettingName}' requires all key ARNs to be in the same AWS region as the active key.");
            }
        }

        return values;
    }

    private static void ValidateKeyArn(string value, string fullSettingName)
    {
        var parts = value.Split(':');
        if (parts.Length != 6 || parts[0] != "arn" || !IsName(parts[1]) || parts[2] != "kms"
            || !IsName(parts[3]) || parts[4].Length != 12 || !parts[4].All(char.IsAsciiDigit)
            || !parts[5].StartsWith("key/", StringComparison.Ordinal) || !IsName(parts[5][4..]))
        {
            throw new InvalidOperationException($"'{fullSettingName}' must be an AWS KMS key ARN.");
        }
    }

    internal static void EnsureDistinct(string ringKey, string connectionKey)
    {
        if (string.Equals(ringKey, connectionKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Data Protection key ring and saved connections require distinct managed wrapping keys.");
        }
    }

    internal static string Require(IConfigurationSection section, string setting)
        => section[setting]?.Trim() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"'{Section}:{setting}' must be configured.");

    internal static bool IsName(string value)
        => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
