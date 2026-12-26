// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Configuration;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Honua.Core.Features.FileImport.Domain;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public sealed class GeoservicesCredentialResolutionTests
{
    [Theory]
    [InlineData(GeoservicesAuthenticationModes.Token, "Token and OAuth GeoServices discovery requires accessToken or accessTokenSecretReference.")]
    [InlineData(GeoservicesAuthenticationModes.OAuth, "Token and OAuth GeoServices discovery requires accessToken or accessTokenSecretReference.")]
    [InlineData(GeoservicesAuthenticationModes.Basic, "Basic GeoServices credentials require username.")]
    public void ValidateDiscoveryCredentialRequest_WithModeOnlyCredentials_ReturnsValidationError(
        string mode,
        string expectedError)
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateDiscoveryCredentialRequest(
            new GeoservicesCredentialDescriptor { Mode = mode },
            services);

        error.Should().Be(expectedError);
    }

    [Theory]
    [InlineData(GeoservicesAuthenticationModes.Token, "Token and OAuth GeoServices imports require accessTokenSecretReference.")]
    [InlineData(GeoservicesAuthenticationModes.OAuth, "Token and OAuth GeoServices imports require accessTokenSecretReference.")]
    [InlineData(GeoservicesAuthenticationModes.Basic, "Basic GeoServices credentials require username.")]
    public void ValidateQueuedCredentialRequest_WithModeOnlyCredentials_ReturnsValidationError(
        string mode,
        string expectedError)
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor { Mode = mode },
            services);

        error.Should().Be(expectedError);
    }

    [Fact]
    public void ValidateDiscoveryCredentialRequest_WithAnonymousModeOnly_ReturnsSuccess()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateDiscoveryCredentialRequest(
            new GeoservicesCredentialDescriptor { Mode = GeoservicesAuthenticationModes.Anonymous },
            services);

        error.Should().BeNull();
    }

    [Fact]
    public void ValidateDiscoveryCredentialRequest_WithTokenMaterial_ReturnsSuccess()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateDiscoveryCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessToken = "fixture-token"
            },
            services);

        error.Should().BeNull();
    }

    [Fact]
    public void ValidateQueuedCredentialRequest_WithPermittedTokenSecretReference_ReturnsSuccess()
    {
        using var services = CreateServices(allowedEnvironmentVariable: "HONUA_FIXTURE_ARCGIS_TOKEN");

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessTokenSecretReference = "env:HONUA_FIXTURE_ARCGIS_TOKEN"
            },
            services);

        error.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("HONUA_FIXTURE_OTHER_TOKEN")]
    public void ValidateQueuedCredentialRequest_WithSecretReferenceOutsideThePolicy_ReturnsError(string? allowedEnvironmentVariable)
    {
        using var services = CreateServices(allowedEnvironmentVariable);

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessTokenSecretReference = "env:HONUA_FIXTURE_ARCGIS_TOKEN"
            },
            services);

        error.Should().StartWith("AccessTokenSecretReference");
        error.Should().NotContain("HONUA_FIXTURE_ARCGIS_TOKEN");
    }

    [Fact]
    public void ValidateQueuedCredentialRequest_WithoutRequestSecretReferenceServices_ReturnsError()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Basic,
                Username = "fixture-user",
                PasswordSecretReference = "env:HONUA_FIXTURE_ARCGIS_PASSWORD"
            },
            services);

        error.Should().StartWith("PasswordSecretReference");
    }

    [Fact]
    public async Task ResolveSecretReferencesAsync_WithSecretReferenceOutsideThePolicy_DoesNotReadTheVariable()
    {
        const string variable = "HONUA_FIXTURE_UNLISTED_TOKEN";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "unlisted-value");
        try
        {
            using var services = CreateServices(allowedEnvironmentVariable: "HONUA_FIXTURE_ARCGIS_TOKEN");
            var request = new GeoservicesDiscoveryRequest
            {
                ServiceUrl = "https://services.example.com/arcgis/rest/services/Parcels/FeatureServer",
                Credentials = new GeoservicesCredentialDescriptor
                {
                    Mode = GeoservicesAuthenticationModes.Token,
                    AccessTokenSecretReference = $"env:{variable}"
                }
            };

            var act = () => GeoservicesCredentialResolution.ResolveSecretReferencesAsync(request, services, CancellationToken.None);

            var thrown = await act.Should().ThrowAsync<SecretNotFoundException>();
            thrown.Which.Message.Should().NotContain(variable).And.NotContain("unlisted-value");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [UnitTheory]
    [InlineData(null, new[] { "https://services.example.com" })]
    [InlineData("https://portal.example.com/tokens", new[] { "https://services.example.com", "https://portal.example.com" })]
    public async Task ResolveSecretReferencesAsync_WithBindingsForTheServiceAndTheTokenUrl_ResolvesTheSecret(
        string? tokenUrl, string[] destinations)
    {
        using var variable = BoundPasswordVariable.Set();
        using var services = CreateServices(BoundPasswordVariable.Name, destinations);

        var resolved = (await ResolveGeneratedTokenRequestAsync(services, tokenUrl)).Credentials!;

        resolved.Password.Should().Be(BoundPasswordVariable.Value);
        resolved.ResolvedSecretOrigins.Should().Equal(destinations.Select(static origin => new Uri(origin)));
    }

    [UnitTheory]
    [InlineData(null, new[] { "https://portal.example.com" })]
    [InlineData("https://portal.example.com/tokens", new[] { "https://services.example.com" })]
    [InlineData("https://portal.example.com/tokens", new[] { "https://portal.example.com" })]
    public async Task ResolveSecretReferencesAsync_WithoutABindingForTheServiceOrTheTokenUrl_IsRefused(
        string? tokenUrl, string[] destinations)
    {
        using var variable = BoundPasswordVariable.Set();
        using var services = CreateServices(BoundPasswordVariable.Name, destinations);

        var act = () => ResolveGeneratedTokenRequestAsync(services, tokenUrl);

        (await act.Should().ThrowAsync<SecretNotFoundException>()).Which.Message.Should().NotContain(BoundPasswordVariable.Value);
    }

    private static Task<GeoservicesDiscoveryRequest> ResolveGeneratedTokenRequestAsync(IServiceProvider services, string? tokenUrl)
        => GeoservicesCredentialResolution.ResolveSecretReferencesAsync(
            new GeoservicesDiscoveryRequest
            {
                ServiceUrl = "https://services.example.com/server/rest/services/Parcels/FeatureServer",
                Credentials = new GeoservicesCredentialDescriptor
                {
                    Mode = GeoservicesAuthenticationModes.GeneratedToken,
                    Username = "reader",
                    PasswordSecretReference = $"env:{BoundPasswordVariable.Name}",
                    TokenUrl = tokenUrl
                }
            },
            services,
            CancellationToken.None);

    private sealed class BoundPasswordVariable : IDisposable
    {
        public const string Name = "HONUA_FIXTURE_BOUND_PASSWORD";
        public const string Value = "bound-value";

        private readonly string? _previous = Environment.GetEnvironmentVariable(Name);

        private BoundPasswordVariable() => Environment.SetEnvironmentVariable(Name, Value);

        public static BoundPasswordVariable Set() => new();

        public void Dispose() => Environment.SetEnvironmentVariable(Name, _previous);
    }

    [UnitTest]
    public void ValidateQueuedCredentialRequest_WithInlineTokenAndAvailableSecretStore_ReturnsSuccess()
    {
        using var services = CreateServicesWithOperationSecretStore();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessToken = "console-inline-token"
            },
            services);

        error.Should().BeNull();
    }

    [UnitTest]
    public void ValidateQueuedCredentialRequest_WithInlineGeneratedTokenAndAvailableSecretStore_ReturnsSuccess()
    {
        using var services = CreateServicesWithOperationSecretStore();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.GeneratedToken,
                Username = "editor",
                Password = "inline-password"
            },
            services);

        error.Should().BeNull();
    }

    [UnitTest]
    public void ValidateQueuedCredentialRequest_WithInlineTokenAndNoSecretStore_FailsClosed()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessToken = "inline-secret"
            },
            services);

        error.Should().Contain("secret references");
        error.Should().NotContain("inline-secret");
    }

    [UnitTest]
    public void ValidateQueuedCredentialRequest_WithForgedOperationSecretId_ReturnsError()
    {
        using var services = CreateServicesWithOperationSecretStore();

        var error = GeoservicesCredentialResolution.ValidateQueuedCredentialRequest(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessTokenOperationSecretId = "opsecret-forged"
            },
            services);

        error.Should().Contain("Internal operation secret references");
    }

    [UnitTest]
    public async Task ProtectAndResolveInlineSecrets_BindsToJobAndRetainsUntilScrubbed()
    {
        using var services = CreateServicesWithOperationSecretStore();
        var scope = new GeoservicesSecretScope("job-abc123", "user-42", "tenant-a");
        var protectedCredentials = ProtectTestCredentials(scope, services);
        protectedCredentials.Password.Should().BeNull();
        protectedCredentials.PasswordOperationSecretId.Should().NotBeNullOrWhiteSpace();
        protectedCredentials.SecretPrincipalId.Should().Be("user-42");

        var request = new GeoservicesImportRequest
        {
            JobId = "job-abc123",
            TenantId = "tenant-a",
            ServiceUrl = "https://services.example.com/arcgis/rest/services/Parcels/FeatureServer",
            LayerId = 0,
            TableName = "parcels",
            Credentials = protectedCredentials
        };

        var resolved = await GeoservicesCredentialResolution.ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        resolved.Credentials!.Password.Should().Be("super-secret-password");
        resolved.Credentials.PasswordOperationSecretId.Should().BeNull();

        var secondRead = await GeoservicesCredentialResolution.ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        secondRead.Credentials!.Password.Should().Be("super-secret-password");

        GeoservicesCredentialResolution.TryScrubQueuedSecrets(protectedCredentials, scope, services);
        var readAfterScrub = () => GeoservicesCredentialResolution.ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        await readAfterScrub.Should().ThrowAsync<SecretNotFoundException>();
    }

    private static GeoservicesCredentialDescriptor ProtectTestCredentials(
        GeoservicesSecretScope scope,
        IServiceProvider services)
        => GeoservicesCredentialResolution.ProtectInlineSecretsForJob(
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.GeneratedToken,
                Username = "alice",
                Password = "super-secret-password"
            },
            scope,
            services)!;

    private static ServiceProvider CreateServicesWithOperationSecretStore()
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOperationSecretStore>(new VolatileOperationSecretStore())
            .BuildServiceProvider();

    private static ServiceProvider CreateServices(string? allowedEnvironmentVariable, params string[] destinations)
    {
        var settings = destinations.Select(static (destination, index) => (destination, index)).ToDictionary(
            static entry => $"Security:RequestSecretReferences:DestinationBindings:0:Destinations:{entry.index}",
            static entry => (string?)entry.destination);
        settings["Security:RequestSecretReferences:DestinationBindings:0:ReferencePrefix"] = "env:HONUA_FIXTURE_";
        if (allowedEnvironmentVariable is not null)
        {
            settings["Security:RequestSecretReferences:AllowedEnvironmentVariables:0"] = allowedEnvironmentVariable;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConnectionSecretResolver>(new EnvironmentOnlySecretResolver())
            .AddRequestSecretReferenceResolution(configuration)
            .BuildServiceProvider();
    }

    private sealed class EnvironmentOnlySecretResolver : IConnectionSecretResolver
    {
        public string ProviderName => "env";

        public Task<string?> ResolveSecretAsync(string secretKey, CancellationToken cancellationToken = default)
            => Task.FromResult(Environment.GetEnvironmentVariable(secretKey["env:".Length..]));

        public bool CanResolve(string secretKey) => secretKey.StartsWith("env:", StringComparison.Ordinal);

        public Task<string> ResolveConnectionStringAsync(string connectionStringTemplate, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Request-supplied references must not use template resolution.");
    }
}
