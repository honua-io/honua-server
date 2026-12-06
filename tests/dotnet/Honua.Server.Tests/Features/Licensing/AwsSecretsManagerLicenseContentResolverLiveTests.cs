// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Cloud.Aws.Features.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Licensing;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class AwsSecretsManagerLicenseContentResolverLiveTests
{
    private const string SecretArnEnv = "HONUA_LIVE_LICENSE_SECRET_ARN";
    private const string KeyIdEnv = "HONUA_LIVE_LICENSE_KEY_ID";
    private const string PublicKeyEnv = "HONUA_LIVE_LICENSE_PUBLIC_KEY";

    [EmulatorTest(SecretArnEnv, KeyIdEnv, PublicKeyEnv)]
    [Trait("Category", "Live")]
    public async Task ResolveAndValidate_LiveSecret_ActivatesPro()
    {
        var secretRef = Environment.GetEnvironmentVariable(SecretArnEnv)!;
        var keyId = Environment.GetEnvironmentVariable(KeyIdEnv)!;
        var publicKey = Environment.GetEnvironmentVariable(PublicKeyEnv)!;

        var resolver = new AwsSecretsManagerLicenseContentResolver(
            NullLogger<AwsSecretsManagerLicenseContentResolver>.Instance);

        await LicenseSecretLiveAssertions.AssertActivatesProAsync(resolver, secretRef, new(keyId, publicKey));
    }
}
