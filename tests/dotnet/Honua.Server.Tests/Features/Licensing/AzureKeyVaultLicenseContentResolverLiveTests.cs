// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Licensing;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class AzureKeyVaultLicenseContentResolverLiveTests
{
    private const string KeyVaultRefEnv = "HONUA_LIVE_LICENSE_KEYVAULT_REF";
    private const string KeyIdEnv = "HONUA_LIVE_LICENSE_KEY_ID";
    private const string PublicKeyEnv = "HONUA_LIVE_LICENSE_PUBLIC_KEY";

    [EmulatorTest(KeyVaultRefEnv, KeyIdEnv, PublicKeyEnv)]
    [Trait("Category", "Live")]
    public async Task ResolveAndValidate_LiveSecret_ActivatesPro()
    {
        var secretRef = Environment.GetEnvironmentVariable(KeyVaultRefEnv)!;
        var keyId = Environment.GetEnvironmentVariable(KeyIdEnv)!;
        var publicKey = Environment.GetEnvironmentVariable(PublicKeyEnv)!;

        var resolver = new AzureKeyVaultLicenseContentResolver(
            NullLogger<AzureKeyVaultLicenseContentResolver>.Instance);

        await LicenseSecretLiveAssertions.AssertActivatesProAsync(resolver, secretRef, new(keyId, publicKey));
    }
}
