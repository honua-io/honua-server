// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane.Security;
using Honua.Server.Features.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.TestKit;

internal static class ManagedKeyCustodyFixtureExtensions
{
    internal static IReadOnlyDictionary<string, string?> BootstrapSettings { get; } = new Dictionary<string, string?>
    {
        ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
        ["Operations:SecretChannel:AwsKmsKeyArn"] =
            "arn:aws:kms:us-east-1:123456789012:key/11111111-1111-4111-8111-111111111111",
        ["Operations:SecretChannel:AwsKmsConnectionKeyArn"] =
            "arn:aws:kms:us-east-1:123456789012:key/22222222-2222-4222-8222-222222222222",
    };

    // Validate only this fixture's key ring and protected records during startup.
    internal static WebAppFixture UseInProcessTestKeyCustody(this WebAppFixture fixture)
        => fixture.UsePrivateDatabase().WithBootstrapConfiguration(BootstrapSettings).ConfigureServices(ConfigureServices);

    internal static void ConfigureServices(IServiceCollection services)
    {
        // Exercise the Production host and its PostgreSQL key ring in tests of unrelated policies.
        // Cloud integration tests exercise the real AWS and Vault wrapping operations separately.
        services.AddSingleton(_ => new ManagedKeyRingProtection(new EphemeralWrappingKey()));
        services.AddSingleton(_ => new ManagedConnectionEncryptionService(new EphemeralWrappingKey()));
    }
}
