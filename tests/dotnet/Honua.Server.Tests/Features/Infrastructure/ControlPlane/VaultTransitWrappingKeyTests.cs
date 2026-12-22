// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class VaultTransitWrappingKeyTests
{
    [UnitTheory]
    [InlineData(int.MinValue)]
    [InlineData(int.MinValue + 29)]
    [InlineData(-60)]
    [InlineData(30)]
    public async Task WrapAsync_NonPositiveOrShortLeaseDuration_DoesNotCacheTokenAcrossCalls(int leaseDuration)
    {
        var jwtFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(jwtFile, "workload-jwt");
            var settings = CreateSettings(jwtFile);
            var handler = new StubVaultHandler(leaseDuration);
            using var key = new VaultTransitWrappingKey(settings, "ring", handler);
            var context = new ManagedKeyContext("ring");

            await key.WrapAsync([1, 2, 3], context, CancellationToken.None);
            await key.WrapAsync([4, 5, 6], context, CancellationToken.None);

            handler.LoginCalls.Should().Be(2);
        }
        finally
        {
            File.Delete(jwtFile);
        }
    }

    private static VaultTransitSettings CreateSettings(string jwtFile)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vault:VaultAddress"] = "https://vault.example.test",
                ["Vault:VaultTransitKey"] = "ring",
                ["Vault:VaultRole"] = "honua-worker",
                ["Vault:VaultJwtFile"] = jwtFile
            })
            .Build();
        return VaultTransitSettings.Read(config.GetSection("Vault"), ManagedKeyUse.Worker);
    }

    private sealed class StubVaultHandler(int leaseDuration) : HttpMessageHandler
    {
        public int LoginCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                LoginCalls++;
                return Task.FromResult(JsonResponse(
                    $"{{\"auth\":{{\"client_token\":\"tok-{LoginCalls}\",\"lease_duration\":{leaseDuration}}}}}"));
            }

            return Task.FromResult(JsonResponse("""{"data":{"ciphertext":"vault:v1:abc"}}"""));
        }

        private static HttpResponseMessage JsonResponse(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
