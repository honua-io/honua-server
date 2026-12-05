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

    private static IConfiguration AwsConfiguration(string connectionKeyId)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/mrk-0123456789abcdef0123456789abcdef",
            ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = $"arn:aws:kms:us-west-2:123456789012:key/{connectionKeyId}"
        }).Build();
}
