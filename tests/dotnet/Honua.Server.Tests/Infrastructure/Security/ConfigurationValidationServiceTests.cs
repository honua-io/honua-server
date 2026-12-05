// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Server.Tests.Infrastructure.Security;

[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class ConfigurationValidationServiceTests
{
    [Theory]
    [InlineData(null, "disabled (preview, default)")]
    [InlineData("Capabilities:Experimental:alerts.geofence:Enabled", "preview (opted in; workers require Alerts:Enabled)")]
    [InlineData("Capabilities:Experimental:Enabled", "preview (opted in; workers require Alerts:Enabled)")]
    public void ValidateConfiguration_AlertingLifecycle_UsesExistingStartupStatusEvent(string? flag, string expectedStatus)
    {
        var values = new Dictionary<string, string?>();
        if (flag != null)
        {
            values[flag] = "true";
        }

        var logger = new Mock<ILogger>();
        logger.Setup(instance => instance.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        ConfigurationValidationService.ValidateConfiguration(
            BuildConfiguration(values), logger.Object, isDevelopment: false);

        logger.Invocations.Should().ContainSingle(invocation =>
            invocation.Method.Name == nameof(ILogger.Log)
            && (LogLevel)invocation.Arguments[0] == LogLevel.Information
            && ((EventId)invocation.Arguments[1]).Id == 4010
            && invocation.Arguments[2].ToString()!.Contains("Customer alerting")
            && invocation.Arguments[2].ToString()!.Contains(expectedStatus));
    }

    [UnitTest]
    public void ValidateConfiguration_RemovedRateLimitSettings_WarnOncePerKeyNamingTheReplacement()
    {
        var logger = new Mock<ILogger>();
        logger.Setup(instance => instance.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var errors = ConfigurationValidationService.ValidateConfiguration(
            BuildConfiguration(new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "true",
                ["RateLimiting:StatusCode"] = "503",
                ["RateLimiting:General:Enabled"] = "false",
            }),
            logger.Object,
            isDevelopment: false);

        errors.Should().BeEmpty();
        var warnings = logger.Invocations
            .Where(invocation => invocation.Method.Name == nameof(ILogger.Log)
                && (LogLevel)invocation.Arguments[0] == LogLevel.Warning
                && invocation.Arguments[2].ToString()!.Contains("no longer read"))
            .Select(invocation => invocation.Arguments[2].ToString()!)
            .ToList();
        warnings.Should().HaveCount(2);
        warnings.Should().ContainSingle(warning => warning.Contains("RateLimiting:Enabled ")
            && warning.Contains("RateLimiting:General:Enabled instead"));
        warnings.Should().ContainSingle(warning => warning.Contains("RateLimiting:StatusCode ")
            && warning.Contains("RateLimiting:Throttles:*"));
    }

    [Fact]
    public void ValidateConfiguration_NonDevelopment_WithStrictHostValidationAndNoAllowlist_ReturnsError()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HostValidation:RequireExplicitHosts"] = "true"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().Contain(error =>
            error.Contains("Host validation is enabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateConfiguration_NonDevelopment_WithStrictHostValidationAndPublicBaseUrl_DoesNotReturnHostValidationError()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HostValidation:RequireExplicitHosts"] = "true",
            ["Public:BaseUrl"] = "https://api.honua.test"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().NotContain(error =>
            error.Contains("Host validation is enabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateConfiguration_NonDevelopment_WithStrictHostValidationAndAllowedHosts_DoesNotReturnHostValidationError()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HostValidation:RequireExplicitHosts"] = "true",
            ["HostValidation:AllowedHosts:0"] = "api.honua.test"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration,
            NullLogger.Instance,
            isDevelopment: false);

        errors.Should().NotContain(error =>
            error.Contains("Host validation is enabled", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null, "https://alias.honua.test", false)]
    [InlineData("", "https://alias.honua.test", false)]
    [InlineData(" \t ", "https://alias.honua.test", false)]
    [InlineData("https://primary.honua.test", "not-a-url", false)]
    [InlineData("not-a-url", "https://alias.honua.test", true)]
    [InlineData("", "ftp://alias.honua.test", true)]
    public void ValidateConfiguration_StrictHostValidation_PublicUrlAliasPreservesResolutionContract(
        string? primaryUrl, string aliasUrl, bool expectedError)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HostValidation:RequireExplicitHosts"] = "true",
            ["Public:BaseUrl"] = primaryUrl,
            ["PUBLIC_BASE_URL"] = aliasUrl
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Any(error => error.Contains("Host validation is enabled", StringComparison.OrdinalIgnoreCase))
            .Should().Be(expectedError);
    }

    [Fact]
    public void ValidateConfiguration_Development_WithDevAuthEnabled_ReturnsError()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HONUA_DEV_AUTH"] = "true"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration,
            NullLogger.Instance,
            isDevelopment: true,
            isTest: false);

        errors.Should().Contain(error =>
            error.Contains("HONUA_DEV_AUTH", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("test environment", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("quickstart-admin-password")]
    [InlineData("scale-test-admin-password")]
    [InlineData("CiteAdminPassword123!")]
    public void ValidateConfiguration_NonDevelopment_WithShippedAdminPasswordLiteral_ReturnsError(string literal)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HONUA_ADMIN_PASSWORD"] = literal
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Should().Contain(error =>
            error.Contains("HONUA_ADMIN_PASSWORD", StringComparison.Ordinal) &&
            error.Contains("placeholder", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Twelve-Char1")]
    [InlineData("Fifteen-Chars-1")]
    [InlineData("sixteen-or-more-chars-no-upper-1")]
    public void ValidateConfiguration_NonDevelopment_WithWeakAdminPassword_ReportsTheStartupRule(string password)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HONUA_ADMIN_PASSWORD"] = password
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Should().ContainSingle(error => error.StartsWith("Admin password must", StringComparison.Ordinal))
            .Which.Should().Be(AdminPasswordValidation.ComplexityViolation(password));
    }

    [Fact]
    public void ValidateConfiguration_NonDevelopment_WithSecretsManagerAdminPasswordReference_IsNotCheckedAsALiteral()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HONUA_ADMIN_PASSWORD"] = "aws:secretsmanager:honua/admin"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Should().NotContain(error => error.StartsWith("Admin password must", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Security:ConnectionEncryption:MasterKey", "honua-compose-dev-master-key-0123456789")]
    [InlineData("Security:ConnectionEncryption:MasterKey", "test-master-key-that-is-at-least-32-characters-long-for-security")]
    [InlineData("Security:ConnectionEncryption:Salt", "aG9udWEtY29tcG9zZS1kZXYtc2FsdC0yMDI2")]
    [InlineData("ConnectionStrings:DefaultConnection", "Host=postgres;Database=honua;Username=honua;Password=studio_receipt_password")]
    [InlineData("ConnectionStrings:honua", "Host=postgres;Database=honua;Username=honua;Password=studio_receipt_password")]
    [InlineData("Operations:SecretChannel:KeyRingCertificatePassword", "StudioReceiptKeyRing")]
    [InlineData("Oidc:TokenValidation:SymmetricSigningKey", "studio-dashboard-receipt-signing-key-2026-1")]
    public void ValidateConfiguration_NonDevelopment_WithShippedSecretLiteral_ReturnsError(string path, string literal)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [path] = literal
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Should().Contain(error =>
            error.Contains(path.Replace(":", "__", StringComparison.Ordinal), StringComparison.Ordinal) &&
            error.Contains("placeholder", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ValidateConfiguration_RelaxedEnvironment_WithShippedSecretLiteral_IsPermitted(bool isDevelopment, bool isTest)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["HONUA_ADMIN_PASSWORD"] = "quickstart-admin-password",
            ["Security:ConnectionEncryption:MasterKey"] = "honua-compose-dev-master-key-0123456789",
            ["Security:ConnectionEncryption:Salt"] = "aG9udWEtY29tcG9zZS1kZXYtc2FsdC0yMDI2"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment, isTest);

        errors.Should().NotContain(error =>
            error.Contains("placeholder", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void KnownPlaceholderSecrets_CoversCredentialLiteralsInShippedFiles()
    {
        var root = FindRepositoryRoot();

        var undenied = ShippedSecretLiteralScanner
            .Scan(root)
            .Where(finding => !ConfigurationValidationService.KnownPlaceholderSecrets.Contains(finding.Value))
            .OrderBy(finding => finding.Value, StringComparer.Ordinal)
            .ThenBy(finding => finding.Location, StringComparer.Ordinal)
            .ToList();

        undenied.Should().BeEmpty(
            "every credential literal shipped in this repository must be listed in " +
            "ConfigurationValidationService.KnownPlaceholderSecrets so production startup refuses it. " +
            "Undenied: " + string.Join("; ", undenied.Select(finding =>
                $"'{finding.Value}' ({finding.Key} at {finding.Location})")));
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void ValidateConfiguration_NonDevelopment_WithoutAdminPasswordAndOidcSignIn_Passes()
    {
        var errors = ValidateWithoutAdminPassword(new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = "https://idp.example.com",
            ["Oidc:Generic:ClientId"] = "honua-console"
        });

        errors.Should().NotContain(error => error.StartsWith("HONUA_ADMIN_PASSWORD is required", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("false", "https://idp.example.com")]
    [InlineData("true", null)]
    public void ValidateConfiguration_NonDevelopment_WithoutAdminPasswordOrUsableOidc_ReturnsError(string oidcEnabled, string? authority)
    {
        var errors = ValidateWithoutAdminPassword(new Dictionary<string, string?>
        {
            ["Oidc:Enabled"] = oidcEnabled,
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = authority,
            ["Oidc:Generic:ClientId"] = "honua-console"
        });

        errors.Should().Contain(error => error.StartsWith("HONUA_ADMIN_PASSWORD is required", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Tier", "Fast")]
    public void ValidateConfiguration_LoopbackOnlyOnLambda_ReturnsError()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Authentication:AdminPassword:LoopbackOnly"] = "true",
            ["AWS_LAMBDA_RUNTIME_API"] = "127.0.0.1:9001"
        });

        var errors = ConfigurationValidationService.ValidateConfiguration(
            configuration, NullLogger.Instance, isDevelopment: false);

        errors.Should().Contain(error => error.StartsWith("Authentication:AdminPassword:LoopbackOnly cannot be used on AWS Lambda", StringComparison.Ordinal));
    }

    private static List<string> ValidateWithoutAdminPassword(Dictionary<string, string?> oidc)
    {
        oidc["HONUA_ADMIN_PASSWORD"] = null;
        return ConfigurationValidationService.ValidateConfiguration(
            BuildConfiguration(oidc), NullLogger.Instance, isDevelopment: false);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            // False positive: "Honua.sln" is a fixed relative literal, never absolute.
            if (File.Exists(Path.Join(directory.FullName, "Honua.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }

    // The PKCS#12 material holds the private key that decrypts the data-protection key
    // ring. Before this rule existed a literal bundle in appsettings*.json passed startup
    // validation silently, while the password for that same certificate was rejected - so
    // the key itself could reach source control and the password could not.
    //
    // The value has to arrive through a JSON file: IsExternalConfigurationValue treats
    // anything a non-file provider supplies as already external, so an environment
    // variable or an in-memory value is legitimately exempt. appsettings*.json is the
    // case the rule exists for.
    [UnitTheory]
    [InlineData("MIIKnQIBAzCCClcGCSqGSIb3DQEHAaCCCkgEggpEMIIKQDCCBK")]
    [InlineData("{\"pkcs12\":\"MIIKnQIBAzCCClcGCSqGSIb3DQEHAaCCCkgEggpEMIIKQDCCBK\"}")]
    public void ValidateConfiguration_NonDevelopment_WithLiteralKeyRingMaterialInAFile_ReturnsError(string literal)
    {
        var file = WriteKeyRingMaterialJson(literal);
        try
        {
            var errors = ConfigurationValidationService.ValidateConfiguration(
                BuildConfigurationFromJsonFile(file), NullLogger.Instance, isDevelopment: false);

            errors.Should().Contain(error =>
                error.Contains("Operations:SecretChannel:KeyRingCertificatePkcs12", StringComparison.Ordinal) &&
                error.Contains("secret reference", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The same file, carrying a reference instead of the bundle, is what the Lambda
    // deployment actually ships - so it must not be an error.
    [UnitTheory]
    [InlineData("aws:secretsmanager:honua/operations/keyring")]
    [InlineData("env:HONUA_OPERATION_KEYRING_PKCS12")]
    public void ValidateConfiguration_NonDevelopment_WithKeyRingMaterialReferenceInAFile_IsPermitted(string reference)
    {
        var file = WriteKeyRingMaterialJson(reference);
        try
        {
            var errors = ConfigurationValidationService.ValidateConfiguration(
                BuildConfigurationFromJsonFile(file), NullLogger.Instance, isDevelopment: false);

            errors.Should().NotContain(error =>
                error.Contains("Operations:SecretChannel:KeyRingCertificatePkcs12", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string WriteKeyRingMaterialJson(string material)
    {
        var file = Path.Join(
            Path.GetTempPath(), $"honua-keyring-validation-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Operations = new { SecretChannel = new { KeyRingCertificatePkcs12 = material } }
        }));
        return file;
    }

    // Mirrors BuildConfiguration's baseline so unrelated rules stay quiet, but layers the
    // key under test on top through a real file provider.
    private static IConfiguration BuildConfigurationFromJsonFile(string filePath)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=honua;Password=Sh1pp3d-Nowhere",
                ["HONUA_ADMIN_PASSWORD"] = "StrongAdminPassword123!",
                ["Security:ConnectionEncryption:MasterKey"] = "unit-test-master-key-not-a-shipped-literal-0001",
                ["HostValidation:Enabled"] = "true"
            })
            .AddJsonFile(filePath, optional: false)
            .Build();

    private static IConfiguration BuildConfiguration(IDictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua;Username=honua;Password=Sh1pp3d-Nowhere",
            ["HONUA_ADMIN_PASSWORD"] = "StrongAdminPassword123!",
            ["Security:ConnectionEncryption:MasterKey"] = "unit-test-master-key-not-a-shipped-literal-0001",
            ["HostValidation:Enabled"] = "true"
        };

        if (overrides != null)
        {
            foreach (var (key, value) in overrides)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }
}
