// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Hosting;

public sealed class ManagedKeyProviderSettingsTests
{
    [UnitTest]
    public void ReadServer_MultiRegionReplicasOfTheSameKey_RejectsCustodyConfiguration()
    {
        var configuration = AwsConfiguration("mrk-0123456789abcdef0123456789abcdef");

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage("*require distinct managed wrapping keys*");
    }

    [UnitTest]
    public void ReadServer_DistinctMultiRegionKeys_AcceptsCustodyConfiguration()
    {
        var configuration = AwsConfiguration("mrk-0123456789abcdef0123456789abcdee");

        var settings = ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        settings.IsManaged.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("AwsKmsKeyArn")]
    [InlineData("AwsKmsConnectionKeyArn")]
    public void ReadServer_ManagedKeyIsNotSet_RefusesTheConfiguration(string setting)
    {
        var configuration = AwsConfiguration(DistinctConnectionKeyId);
        configuration[$"Operations:SecretChannel:{setting}"] = " ";

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage($"*{setting}' must be configured.");
    }

    [UnitTheory]
    [InlineData("mrk-0123456789abcdef0123456789abcdef")]
    [InlineData("arn:aws:kms:us-east-1:123456789012:alias/honua")]
    [InlineData("arn:aws:kms:us-east-1:1234:key/0123456789abcdef")]
    [InlineData("arn:aws:s3:us-east-1:123456789012:key/0123456789abcdef")]
    [InlineData("arn:aws:kms::123456789012:key/0123456789abcdef")]
    [InlineData("arn:aws:kms:us-east-1:123456789012:key/")]
    public void ReadServer_KeyIsNotAKeyArn_RefusesTheConfiguration(string keyArn)
    {
        var configuration = AwsConfiguration(DistinctConnectionKeyId);
        configuration["Operations:SecretChannel:AwsKmsKeyArn"] = keyArn;

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage("*AwsKmsKeyArn' must be an AWS KMS key ARN.");
    }

    [UnitTheory]
    [InlineData("VaultAddress")]
    [InlineData("VaultTransitKey")]
    [InlineData("VaultTransitConnectionKey")]
    [InlineData("VaultRole")]
    [InlineData("VaultJwtFile")]
    public void ReadServer_VaultSelectionIsIncomplete_RefusesTheConfiguration(string missingSetting)
    {
        var configuration = Configuration(CompleteVaultSettings());
        configuration[$"Operations:SecretChannel:{missingSetting}"] = null;

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage($"*{missingSetting}' must be configured.");
    }

    [UnitTest]
    public void ReadServer_VaultSelectionIsComplete_AcceptsTheConfiguration()
    {
        var settings = ManagedKeyProviderSettings.ReadServer(
            Configuration(CompleteVaultSettings()), ManagedKeyRequirement.ManagedOnly);

        settings.IsManaged.Should().BeTrue();
    }

    [UnitTest]
    public void ReadServer_AwsAllowedDecryptKeyArns_WiresIndexedAndCommaSeparatedLists()
    {
        const string ringPrevious = "arn:aws:kms:us-east-1:123456789012:key/aaaa1111-1111-4111-8111-111111111111";
        const string connPrevious1 = "arn:aws:kms:us-west-2:123456789012:key/bbbb2222-2222-4222-8222-222222222222";
        const string connPrevious2 = "arn:aws:kms:us-west-2:123456789012:key/cccc3333-3333-4333-8333-333333333333";
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsAllowedDecryptKeyArns:0"] = ringPrevious,
            ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = $"arn:aws:kms:us-west-2:123456789012:key/{DistinctConnectionKeyId}",
            ["Operations:SecretChannel:AwsKmsConnectionAllowedDecryptKeyArns"] = $"{connPrevious1}, {connPrevious2}"
        });

        var settings = ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);
        string[]? capturedRingAllowed = null;
        string[]? capturedConnAllowed = null;
        settings.CreateKeyRingKey((_, allowed) =>
        {
            capturedRingAllowed = allowed?.ToArray();
            return new EphemeralWrappingKey();
        });
        settings.CreateConnectionKey((_, allowed) =>
        {
            capturedConnAllowed = allowed?.ToArray();
            return new EphemeralWrappingKey();
        });

        capturedRingAllowed.Should().Equal(ringPrevious);
        capturedConnAllowed.Should().Equal(connPrevious1, connPrevious2);
    }

    [UnitTest]
    public void ReadWorker_AwsAllowedDecryptKeyArns_WiresIntoKeyRingFactory()
    {
        const string previous = "arn:aws:kms:us-east-1:123456789012:key/aaaa1111-1111-4111-8111-111111111111";
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsAllowedDecryptKeyArns:0"] = previous
        });

        var settings = ManagedKeyProviderSettings.ReadWorker(configuration, ManagedKeyRequirement.ManagedOnly);
        string[]? capturedAllowed = null;
        settings.CreateKeyRingKey((_, allowed) =>
        {
            capturedAllowed = allowed?.ToArray();
            return new EphemeralWrappingKey();
        });

        capturedAllowed.Should().Equal(previous);
    }

    [UnitTest]
    public void ReadServer_AwsAllowedDecryptKeyArnInDifferentRegion_RefusesTheConfiguration()
    {
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsAllowedDecryptKeyArns:0"] = "arn:aws:kms:eu-west-1:123456789012:key/aaaa1111-1111-4111-8111-111111111111",
            ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = $"arn:aws:kms:us-west-2:123456789012:key/{DistinctConnectionKeyId}"
        });

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage("*same AWS region*");
    }

    [UnitTest]
    public void ReadServer_AwsAllowedDecryptKeyArnReusingOtherCustodyKey_RefusesTheConfiguration()
    {
        const string connectionArn = $"arn:aws:kms:us-east-1:123456789012:key/{DistinctConnectionKeyId}";
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsAllowedDecryptKeyArns:0"] = connectionArn,
            ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = connectionArn
        });

        var read = () => ManagedKeyProviderSettings.ReadServer(configuration, ManagedKeyRequirement.ManagedOnly);

        read.Should().Throw<InvalidOperationException>().WithMessage("*require distinct managed wrapping keys*");
    }

    private static Dictionary<string, string?> CompleteVaultSettings() => new()
    {
        ["Operations:SecretChannel:KeyRingProvider"] = "VaultTransit",
        ["Operations:SecretChannel:VaultAddress"] = "https://vault.example.test",
        ["Operations:SecretChannel:VaultTransitKey"] = "key-ring",
        ["Operations:SecretChannel:VaultTransitConnectionKey"] = "connections",
        ["Operations:SecretChannel:VaultRole"] = "server",
        ["Operations:SecretChannel:VaultJwtFile"] = "/run/secrets/vault-jwt"
    };

    private const string DistinctConnectionKeyId = "mrk-0123456789abcdef0123456789abcdee";

    private static IConfiguration AwsConfiguration(string connectionKeyId)
        => Configuration(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = $"arn:aws:kms:us-west-2:123456789012:key/{connectionKeyId}"
        });

    private static IConfiguration Configuration(Dictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
}
