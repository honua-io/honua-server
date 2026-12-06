// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Licensing;

internal static class LicenseSecretLiveAssertions
{
    internal static async Task AssertActivatesProAsync(
        ILicenseContentSecretResolver resolver, string secretRef, KeyValuePair<string, string> trustedKey)
    {
        resolver.CanResolve(secretRef).Should().BeTrue();
        using var service = new FileBackedLicenseService(
            Options.Create(new LicenseOptions
            {
                LicenseContentSecretRef = secretRef,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [trustedKey.Key] = trustedKey.Value
                }
            }),
            new MlDsaLicenseSignatureVerifier(),
            NullLogger<FileBackedLicenseService>.Instance,
            [resolver]);

        await service.StartAsync(CancellationToken.None);

        var snapshot = service.GetSnapshot();
        snapshot.ValidationState.Should().Be(LicenseValidationState.Valid);
        snapshot.Edition.Should().Be(HonuaEdition.Pro);
        snapshot.KeyId.Should().Be(trustedKey.Key);
        snapshot.HasEntitlement("editing.featureserver-edits").Should().BeTrue();
    }
}
