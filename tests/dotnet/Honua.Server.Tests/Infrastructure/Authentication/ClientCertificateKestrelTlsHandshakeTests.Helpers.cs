// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed partial class ClientCertificateKestrelTlsHandshakeTests
{
    private static Task<KestrelMtlsHost> StartTlsEnforcingServerAsync(
        X509Certificate2 trustedCa,
        X509Certificate2 serverCert,
        ILogger observationLogger)
    {
        var caPublicBytes = trustedCa.RawData.ToArray();
        return StartKestrelHostAsync(trustedCa, serverCert, https =>
            https.ClientCertificateValidation = (cert, _, _) =>
                ValidateWithObservedChain(cert, caPublicBytes, observationLogger));
    }

    private static Task<KestrelMtlsHost> StartAppEnforcingServerAsync(
        X509Certificate2 trustedCa,
        X509Certificate2 serverCert,
        ILogger observationLogger)
    {
        return StartKestrelHostAsync(trustedCa, serverCert, https =>
        {
            https.ClientCertificateValidation = static (_, _, _) => true;
            ClientCertificateTlsObservation.Configure(https, observationLogger);
        });
    }

    private static async Task<KestrelMtlsHost> StartDirectPrivateCaServerAsync(
        X509Certificate2? configuredCa,
        X509Certificate2 serverCert,
        ILogger observationLogger)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(BuildDirectPrivateCaConfiguration(configuredCa));
        builder.Services.AddHonuaClientCertificateAuthentication(builder.Configuration);
        ConfigureDirectPrivateCaHttps(builder.Services, observationLogger);
        builder.WebHost.UseKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(https =>
                https.ServerCertificate = serverCert)));

        var app = builder.Build();
        app.UseHonuaClientCertificateAuthentication();
        app.MapGet("/api/v1/admin/ping", (HttpContext context) => Results.Ok(new
        {
            principalId = context.User.FindFirstValue("honua:principal_id"),
            isAdmin = context.User.IsInRole("admin"),
        }));

        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        return new KestrelMtlsHost(app, baseUrl);
    }

    private static Dictionary<string, string?> BuildDirectPrivateCaConfiguration(X509Certificate2? configuredCa)
        => configuredCa is not null
            ? BuildMtlsConfiguration(configuredCa)
            : new Dictionary<string, string?>
            {
                ["Capabilities:Experimental:Enabled"] = "false",
                ["Capabilities:Experimental:security.mtls:Enabled"] = "true",
                ["Authentication:ClientCertificates:Mode"] = "RequiredForAdmin",
                ["Authentication:ClientCertificates:EnvironmentId"] = "prod",
            };

    private static void ConfigureDirectPrivateCaHttps(IServiceCollection services, ILogger observationLogger)
    {
        services.AddOptions<KestrelServerOptions>()
            .Configure<IOptionsMonitor<ClientCertificateAuthenticationOptions>, IClientCertificateTrustStore>(
                (kestrel, certOptions, trustStore) => kestrel.ConfigureHttpsDefaults(https =>
                {
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    ClientCertificateTlsObservation.Configure(
                        https,
                        observationLogger,
                        new ClientCertificateTlsValidationContext(certOptions, trustStore));
                }));
    }

    private static ClientCertificateTrustProfile BuildRuntimeTrustProfile(X509Certificate2 privateCa)
        => ClientCertificateTrustProfile.FromOptions(new ClientCertificateTrustProfileOptions
        {
            ProfileId = "kestrel-runtime-prod",
            EnvironmentId = "prod",
            Enabled = true,
            AcceptedIssuerSubjects = [privateCa.Subject],
            CustomTrustAnchorCertificates = [privateCa.ExportCertificatePem()],
            RequireChainTrust = true,
            RequireClientAuthenticationEku = true,
            AllowedSanTypes = [ClientCertificateIdentityType.SanUri],
            PrincipalMappings =
            [
                new ClientCertificatePrincipalMappingOptions
                {
                    MappingId = "kestrel-runtime-admin",
                    MatchType = ClientCertificateIdentityType.SanUri,
                    MatchValue = AdminSanUri,
                    PrincipalId = AdminPrincipalId,
                    DisplayName = "Kestrel Runtime Admin",
                    Roles = ["admin"],
                },
            ],
        });

    private static async Task<KestrelMtlsHost> StartKestrelHostAsync(
        X509Certificate2 trustedCa,
        X509Certificate2 serverCert,
        Action<HttpsConnectionAdapterOptions> configureValidation)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(BuildMtlsConfiguration(trustedCa));
        builder.WebHost.UseKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = serverCert;
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                configureValidation(https);
            })));
        builder.Services.AddHonuaClientCertificateAuthentication(builder.Configuration);

        var app = builder.Build();
        app.UseHonuaClientCertificateAuthentication();
        app.MapGet("/api/v1/admin/ping", (HttpContext context) => Results.Ok(new
        {
            principalId = context.User.FindFirstValue("honua:principal_id"),
            isAdmin = context.User.IsInRole("admin"),
        }));

        await app.StartAsync();
        var baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        return new KestrelMtlsHost(app, baseUrl);
    }

    private static Dictionary<string, string?> BuildMtlsConfiguration(X509Certificate2 trustedCa) => new()
    {
        ["Capabilities:Experimental:Enabled"] = "false",
        ["Capabilities:Experimental:security.mtls:Enabled"] = "true",
        ["Authentication:ClientCertificates:Mode"] = "RequiredForAdmin",
        ["Authentication:ClientCertificates:EnvironmentId"] = "prod",
        ["Authentication:ClientCertificates:TrustProfiles:0:ProfileId"] = "kestrel-prod",
        ["Authentication:ClientCertificates:TrustProfiles:0:EnvironmentId"] = "prod",
        ["Authentication:ClientCertificates:TrustProfiles:0:Enabled"] = "true",
        ["Authentication:ClientCertificates:TrustProfiles:0:AcceptedIssuerSubjects:0"] = trustedCa.Subject,
        ["Authentication:ClientCertificates:TrustProfiles:0:CustomTrustAnchorCertificates:0"] = trustedCa.ExportCertificatePem(),
        ["Authentication:ClientCertificates:TrustProfiles:0:RequireChainTrust"] = "true",
        ["Authentication:ClientCertificates:TrustProfiles:0:RequireClientAuthenticationEku"] = "true",
        ["Authentication:ClientCertificates:TrustProfiles:0:AllowedSanTypes:0"] = "SanUri",
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MappingId"] = "kestrel-admin",
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MatchType"] = "SanUri",
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:MatchValue"] = AdminSanUri,
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:PrincipalId"] = AdminPrincipalId,
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:DisplayName"] = "Kestrel Admin",
        ["Authentication:ClientCertificates:TrustProfiles:0:PrincipalMappings:0:Roles:0"] = "admin",
    };

    private static bool ValidateWithObservedChain(
        X509Certificate2 cert,
        byte[] caPublicBytes,
        ILogger observationLogger)
    {
        using var chain = new X509Chain();
        using var anchor = X509CertificateLoader.LoadCertificate(caPublicBytes);
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(anchor);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        var valid = chain.Build(cert);
        var errors = valid ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
        var observedOptions = new HttpsConnectionAdapterOptions
        {
            ClientCertificateMode = ClientCertificateMode.AllowCertificate,
            ClientCertificateValidation = static (_, _, policyErrors) => policyErrors == SslPolicyErrors.None,
        };
        ClientCertificateTlsObservation.Configure(observedOptions, observationLogger);
        return observedOptions.ClientCertificateValidation!(cert, chain, errors);
    }

    private static HttpClient CreateTlsClient(
        X509Certificate2 expectedServerCert,
        X509Certificate2? clientCertificate)
    {
        var expectedHash = expectedServerCert.GetCertHashString(HashAlgorithmName.SHA256);
        SocketsHttpHandler? handler = null;
        try
        {
            handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        cert is not null &&
                        string.Equals(
                            cert.GetCertHashString(HashAlgorithmName.SHA256),
                            expectedHash,
                            StringComparison.OrdinalIgnoreCase),
                },
            };

            if (clientCertificate is not null)
            {
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };
            }

            var client = new HttpClient(handler, disposeHandler: true);
            handler = null;
            return client;
        }
        finally
        {
            handler?.Dispose();
        }
    }

    private static X509Certificate2 CreateCertificateAuthority(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            critical: true));
        var now = DateTimeOffset.UtcNow;
        using var ca = request.CreateSelfSigned(now.AddDays(-30), now.AddDays(30));
        return ReloadAsPkcs12(ca);
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 ca)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            critical: false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var issued = request.Create(ca, now.AddDays(-2), now.AddDays(10), Guid.NewGuid().ToByteArray());
        using var withKey = issued.CopyWithPrivateKey(key);
        return ReloadAsPkcs12(withKey);
    }

    private static X509Certificate2 CreateValidClientCertificate(
        X509Certificate2 ca,
        string subject,
        string sanUri)
    {
        var now = DateTimeOffset.UtcNow;
        var identity = new ClientCertificateIdentity(subject, sanUri);
        return IssueClientCertificate(new ClientCertificateSpec(ca, identity, new CertificateValidity(now.AddDays(-2), now.AddDays(10))));
    }

    private static X509Certificate2 CreateExpiredClientCertificate(
        X509Certificate2 ca,
        string subject,
        string sanUri)
    {
        var now = DateTimeOffset.UtcNow;
        var identity = new ClientCertificateIdentity(subject, sanUri);
        return IssueClientCertificate(new ClientCertificateSpec(ca, identity, new CertificateValidity(now.AddDays(-10), now.AddDays(-1))));
    }

    private static X509Certificate2 IssueClientCertificate(ClientCertificateSpec spec)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(spec.Identity.Subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") },
            critical: false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri(spec.Identity.SanUri));
        request.CertificateExtensions.Add(san.Build());
        using var issued = request.Create(spec.Ca, spec.Validity.NotBefore, spec.Validity.NotAfter, Guid.NewGuid().ToByteArray());
        using var withKey = issued.CopyWithPrivateKey(key);
        return ReloadAsPkcs12(withKey);
    }

    private sealed record ClientCertificateIdentity(string Subject, string SanUri);

    private sealed record CertificateValidity(DateTimeOffset NotBefore, DateTimeOffset NotAfter);

    private sealed record ClientCertificateSpec(
        X509Certificate2 Ca,
        ClientCertificateIdentity Identity,
        CertificateValidity Validity);

    private static X509Certificate2 ReloadAsPkcs12(X509Certificate2 certificate)
    {
        var pfx = certificate.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null);
    }

    private sealed class KestrelMtlsHost(WebApplication app, string baseUrl) : IAsyncDisposable
    {
        public string BaseUrl { get; } = baseUrl;

        public IServiceProvider Services => app.Services;

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
