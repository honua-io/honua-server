// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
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
}
