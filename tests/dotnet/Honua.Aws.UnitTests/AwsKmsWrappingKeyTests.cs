// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Amazon;
using Amazon.KeyManagementService.Model;
using Honua.Aws.Security;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class AwsKmsWrappingKeyTests
{
    [UnitTheory]
    [InlineData("us-west-2", "aws")]
    [InlineData("us-gov-west-1", "aws-us-gov")]
    [InlineData("cn-north-1", "aws-cn")]
    public void CreateIfConfigured_WithProjectedIdentity_SelectsRegionalSts(string region, string partition)
    {
        using var credentials = AwsKmsWrappingKey.RegionalWebIdentityCredentials.CreateIfConfigured(
            RegionEndpoint.GetBySystemName(region), new AwsKmsWrappingKey.ProjectedRole(Path.GetFullPath("projected.jwt"),
            $"arn:{partition}:iam::123456789012:role/honua", null));

        Assert.NotNull(credentials);
        Assert.Equal(region, credentials.Sts.Config.RegionEndpoint.SystemName);
        Assert.Equal(region, credentials.Sts.Config.AuthenticationRegion);
    }

    [UnitTheory]
    [InlineData("projected.jwt", null)]
    [InlineData(null, "arn:aws:iam::123456789012:role/honua")]
    public void CreateIfConfigured_WithPartialIdentity_RefusesFallback(string? token, string? role)
    {
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var credentials = AwsKmsWrappingKey.RegionalWebIdentityCredentials.CreateIfConfigured(
                RegionEndpoint.USWest2, new AwsKmsWrappingKey.ProjectedRole(token, role, null));
        });
    }

    [UnitTest]
    public void CreateIfConfigured_WithoutProjectedIdentity_UsesDefaultCredentialChain()
    {
        using var credentials = AwsKmsWrappingKey.RegionalWebIdentityCredentials.CreateIfConfigured(
            RegionEndpoint.USWest2, new AwsKmsWrappingKey.ProjectedRole("", "", null));
        Assert.Null(credentials);
    }

    [UnitTest]
    public void DecryptKeyAllowlist_SingleKey_PinsRequestKeyIdAndAllowsAliasMode()
    {
        const string aliasArn = "arn:aws:kms:us-west-2:123456789012:alias/honua";
        var allowed = AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(aliasArn, null);

        var requestKeyId = AwsKmsWrappingKey.ResolveDecryptKeyId(aliasArn, allowed);

        Assert.Equal(aliasArn, requestKeyId);
        // KMS already enforced requestKeyId, so canonical response KeyId differs for aliases.
        AwsKmsWrappingKey.EnsureAllowedDecryptKey(
            requestKeyId, "arn:aws:kms:us-west-2:123456789012:key/11111111-1111-1111-1111-111111111111", allowed);
    }

    [UnitTest]
    public void DecryptKeyAllowlist_MultiKeyRotation_OmitsRequestKeyIdAndEnforcesResponseAllowlist()
    {
        const string activeKey = "arn:aws:kms:us-west-2:123456789012:key/new-key";
        const string previousKey = "arn:aws:kms:us-west-2:123456789012:key/old-key";
        const string foreignKey = "arn:aws:kms:us-west-2:123456789012:key/foreign-key";
        var allowed = AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [previousKey, " "]);

        var requestKeyId = AwsKmsWrappingKey.ResolveDecryptKeyId(activeKey, allowed);

        Assert.Null(requestKeyId);
        AwsKmsWrappingKey.EnsureAllowedDecryptKey(requestKeyId, activeKey, allowed);
        AwsKmsWrappingKey.EnsureAllowedDecryptKey(requestKeyId, previousKey, allowed);
        Assert.Throws<CryptographicException>(() =>
            AwsKmsWrappingKey.EnsureAllowedDecryptKey(requestKeyId, foreignKey, allowed));
        Assert.Throws<CryptographicException>(() =>
            AwsKmsWrappingKey.EnsureAllowedDecryptKey(requestKeyId, null, allowed));
    }

    [UnitTheory]
    [InlineData("arn:aws:kms:us-west-2:123456789012:alias/honua", "arn:aws:kms:us-west-2:123456789012:key/old-key")]
    [InlineData("arn:aws:kms:us-west-2:123456789012:key/new-key", "arn:aws:kms:us-west-2:123456789012:alias/old")]
    [InlineData("arn:aws:kms:us-west-2:123456789012:key/new-key", "old-key-id")]
    public void BuildAllowedDecryptKeyArns_MultiKeyWithNonCanonicalArn_ThrowsArgumentException(
        string activeKey, string previousKey)
    {
        Assert.Throws<ArgumentException>(() =>
            AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [previousKey]));
    }

    [UnitTest]
    public void BuildAllowedDecryptKeyArns_CrossRegionPreviousArn_ThrowsArgumentException()
    {
        const string activeKey = "arn:aws:kms:us-west-2:123456789012:key/new-key";
        const string crossRegionKey = "arn:aws:kms:us-east-1:123456789012:key/old-key";

        Assert.Throws<ArgumentException>(() =>
            AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [crossRegionKey]));
    }

    [UnitTest]
    public void ExtractVerifiedPlaintext_WhenKeyRejected_ZeroesAndDisposesPlaintextBuffer()
    {
        const string activeKey = "arn:aws:kms:us-west-2:123456789012:key/new-key";
        const string previousKey = "arn:aws:kms:us-west-2:123456789012:key/old-key";
        const string foreignKey = "arn:aws:kms:us-west-2:123456789012:key/foreign-key";
        var allowed = AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [previousKey]);
        var backing = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        var plaintext = new MemoryStream(backing, 0, backing.Length, writable: true, publiclyVisible: true);
        var response = new DecryptResponse { KeyId = foreignKey, Plaintext = plaintext };

        Assert.Throws<CryptographicException>(() =>
            AwsKmsWrappingKey.ExtractVerifiedPlaintext(requestKeyId: null, response, allowed));

        Assert.All(backing, static b => Assert.Equal(0, b));
        Assert.False(plaintext.CanRead);
    }

    [UnitTest]
    public void ExtractVerifiedPlaintext_WhenKeyAllowed_ReturnsCopyAndZeroesAndDisposesStream()
    {
        const string activeKey = "arn:aws:kms:us-west-2:123456789012:key/new-key";
        const string previousKey = "arn:aws:kms:us-west-2:123456789012:key/old-key";
        var allowed = AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [previousKey]);
        var expected = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
        var backing = expected.ToArray();
        var plaintext = new MemoryStream(backing, 0, backing.Length, writable: true, publiclyVisible: true);
        var response = new DecryptResponse { KeyId = previousKey, Plaintext = plaintext };

        var result = AwsKmsWrappingKey.ExtractVerifiedPlaintext(requestKeyId: null, response, allowed);

        Assert.Equal(expected, result);
        Assert.All(backing, static b => Assert.Equal(0, b));
        Assert.False(plaintext.CanRead);
    }

    [UnitTest]
    public void BuildAllowedDecryptKeyArns_SameRegionKeyArns_Succeeds()
    {
        const string activeKey = "arn:aws:kms:us-west-2:123456789012:key/new-key";
        const string previousKey = "arn:aws:kms:us-west-2:123456789012:key/old-key";

        var allowed = AwsKmsWrappingKey.BuildAllowedDecryptKeyArns(activeKey, [previousKey]);

        Assert.Equal(2, allowed.Count);
        Assert.Contains(activeKey, (IReadOnlySet<string>)allowed);
        Assert.Contains(previousKey, (IReadOnlySet<string>)allowed);
    }
}
