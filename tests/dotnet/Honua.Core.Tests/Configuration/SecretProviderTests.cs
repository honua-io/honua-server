// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Configuration.Validation;
using Xunit;

namespace Honua.Core.Tests.Configuration;

file static class SecretProviderTestData
{
    internal static readonly string[] SupportedProviders = ["env", "azure", "aws"];
}

public class ConfigurationValidationAttributeTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void RequiredConfigurationAttribute_ValidatesRequired()
    {
        var attribute = new RequiredConfigurationAttribute
        {
            ConfigurationPath = "Test"
        };

        Assert.True(IsValid(attribute, "valid-value"));
        Assert.False(IsValid(attribute, ""));
        Assert.False(IsValid(attribute, null));
        Assert.False(IsValid(attribute, "   "));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ValidUrlAttribute_ValidatesUrls()
    {
        var attribute = new ValidUrlAttribute
        {
            RequiredSchemes = new[] { "https" },
            RequireHttpsInProduction = true
        };

        Assert.True(IsValid(attribute, "https://example.com"));
        Assert.False(IsValid(attribute, "http://example.com"));
        Assert.False(IsValid(attribute, "not-a-url"));
        Assert.True(IsValid(attribute, null));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ValidTtlAttribute_ValidatesTtl()
    {
        var attribute = new ValidTtlAttribute
        {
            MinimumTtl = TimeSpan.FromMinutes(1),
            MaximumTtl = TimeSpan.FromHours(1)
        };

        Assert.True(IsValid(attribute, TimeSpan.FromMinutes(30)));
        Assert.False(IsValid(attribute, TimeSpan.FromSeconds(30)));
        Assert.False(IsValid(attribute, TimeSpan.FromHours(2)));
        Assert.True(IsValid(attribute, 1800));
        Assert.False(IsValid(attribute, double.PositiveInfinity));
        Assert.False(IsValid(attribute, double.NaN));
        Assert.False(IsValid(attribute, 1e12));
        Assert.False(IsValid(attribute, long.MaxValue));
        Assert.False(IsValid(attribute, "invalid"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SecretReferenceAttribute_ValidatesSecretReferences()
    {
        var attribute = new SecretReferenceAttribute
        {
            AllowedProviders = SecretProviderTestData.SupportedProviders,
            AllowPlainTextInDevelopment = false
        };

        Assert.True(IsValid(attribute, "env:MY_SECRET"));
        Assert.True(IsValid(attribute, "azure:keyvault:vault:secret"));
        Assert.True(IsValid(attribute, "aws:secretsmanager:secret"));
        Assert.False(IsValid(attribute, "vault:secret"));
        Assert.False(IsValid(attribute, "plain-text"));
        Assert.True(IsValid(attribute, null));
    }

    private static bool IsValid(ValidationAttribute attribute, object? value)
    {
        var context = new ValidationContext(new object())
        {
            DisplayName = "TestProperty"
        };
        context.Items["IsDevelopment"] = false;

        var result = attribute.GetValidationResult(value, context);
        return result == ValidationResult.Success;
    }
}
