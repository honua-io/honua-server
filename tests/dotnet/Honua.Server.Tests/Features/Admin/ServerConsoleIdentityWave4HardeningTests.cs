// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Console.Domain;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Models;
using Honua.Server.Features.Console.Services;
using Honua.Server.Features.Identity.Saml;
using Honua.Server.Features.Operations.Status;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ServerConsoleIdentityWave4HardeningTests
{
    [UnitTest]
    public void ConsoleContent_RejectsNullAndControlTags_AndSearchSkipsNullTagEntries()
    {
        ConsoleContentEndpoints.ValidateTagsError([null!]).Should().NotBeNull();
        ConsoleContentEndpoints.ValidateTagsError(["  "]).Should().NotBeNull();
        ConsoleContentEndpoints.ValidateTagsError(["bad\ntag"]).Should().NotBeNull();
        ConsoleContentEndpoints.ValidateTagsError(["valid-tag"]).Should().BeNull();

        var item = new ConsoleContentItem
        {
            Id = "item-null-tag",
            Name = "parcels",
            Title = "Parcels",
            ItemType = ConsoleContentItemType.Layer,
            Tags = [null!],
            Visibility = ConsoleVisibility.Organization,
            OwnerId = "owner",
        };
        var result = ConsoleContentSelection.Page([item], new ConsoleContentQuery { SearchTerm = "needle" });

        result.Items.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("http://idp.example/slo")]
    [InlineData("not-a-uri")]
    public void SamlAuthenticationOptionsValidator_RejectsInvalidIdpSingleLogoutServiceUrl(string sloUrl)
    {
        ValidateSamlSlo(sloUrl).Failed.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("https://idp.example/slo")]
    [InlineData(null)]
    public void SamlAuthenticationOptionsValidator_AcceptsHttpsOrUnsetIdpSingleLogoutServiceUrl(string? sloUrl)
    {
        ValidateSamlSlo(sloUrl).Failed.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void OperateSloOptionsValidator_RejectsNonFiniteAvailabilityTargets(double target)
    {
        ValidateSloTarget(target).Failed.Should().BeTrue();
    }

    [UnitTest]
    public void OperateSloOptionsValidator_AcceptsFiniteAvailabilityTarget()
    {
        ValidateSloTarget(0.999).Failed.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("https://app.example/callback")]
    [InlineData("http://localhost:8080/callback")]
    [InlineData("http://127.0.0.1:8080/callback")]
    [InlineData("http://[::1]:8080/callback")]
    public void OAuthClientEndpoints_IsValidRedirectUri_AcceptsHttpsAndLoopbackHttp(string uri)
    {
        OAuthClientEndpoints.IsValidRedirectUri(uri).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("http://app.example/callback")]
    [InlineData("http://evil.test/callback")]
    public void OAuthClientEndpoints_IsValidRedirectUri_RejectsRemoteHttp(string uri)
    {
        OAuthClientEndpoints.IsValidRedirectUri(uri).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("*")]
    [InlineData("prod/east")]
    [InlineData("prod\0")]
    public void ConsoleAccessEndpoints_EnvironmentIdValidation_RejectsWildcardsAndControlChars(string environmentId)
    {
        InvokeTryNormalizeEnvironmentId(environmentId).Should().BeFalse();
    }

    [UnitTest]
    public void ConsoleAccessEndpoints_EnvironmentIdValidation_AcceptsValidIdentifier()
    {
        InvokeTryNormalizeEnvironmentId("prod-1.east_a").Should().BeTrue();
    }

    [UnitTest]
    public void ConsoleAccessEndpoints_RoleWriteTextValidation_RejectsControlChars()
    {
        var method = typeof(ConsoleAccessEndpoints).GetMethod(
            "FindRoleWriteTextError",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        method.Invoke(null, [new ConsoleRoleWriteRequest { Name = "role\0name" }]).Should().NotBeNull();
        method.Invoke(null, [new ConsoleRoleWriteRequest { Name = "role\r\nname" }]).Should().NotBeNull();
        method.Invoke(null, [new ConsoleRoleWriteRequest { Name = "editor", Description = "bad\0desc" }]).Should().NotBeNull();
        method.Invoke(null, [new ConsoleRoleWriteRequest { Name = "editor", Description = "line1\nline2" }]).Should().BeNull();
    }

    private static ValidateOptionsResult ValidateSamlSlo(string? sloUrl)
        => new SamlAuthenticationOptionsValidator().Validate(
            null,
            new SamlAuthenticationOptions
            {
                Enabled = true,
                EntityId = "https://sp.example",
                IdpEntityId = "https://idp.example",
                AssertionConsumerServiceUrl = "https://sp.example/saml/acs",
                IdpSingleSignOnServiceUrl = "https://idp.example/sso",
                IdpSingleLogoutServiceUrl = sloUrl,
            });

    private static ValidateOptionsResult ValidateSloTarget(double target)
        => new OperateSloOptionsValidator().Validate(
            null,
            new OperateSloOptions
            {
                Availability = new AvailabilityOptions { Target = target, RollingWindowSeconds = 300 },
            });

    private static bool InvokeTryNormalizeEnvironmentId(string environmentId)
    {
        var method = typeof(ConsoleAccessEndpoints).GetMethod(
            "TryNormalizeEnvironmentId",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [environmentId, null, null];
        return (bool)method.Invoke(null, args)!;
    }
}
