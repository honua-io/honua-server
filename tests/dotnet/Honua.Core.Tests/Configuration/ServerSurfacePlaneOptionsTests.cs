// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Core.Tests.Configuration;

public sealed class ServerSurfacePlaneOptionsTests
{
    [UnitTest]
    public void Resolve_WhenUnset_DefaultsToAll()
    {
        var config = BuildConfig();

        var selection = ServerSurfacePlaneSelection.Resolve(config);

        selection.Plane.Should().Be(ServerSurfacePlane.All);
        selection.IncludesPublic.Should().BeTrue();
        selection.IncludesAdmin.Should().BeTrue();
        selection.IsPublicOnly.Should().BeFalse();
        selection.IsAdminOnly.Should().BeFalse();
        selection.WireName.Should().Be("all");
    }

    [UnitTheory]
    [InlineData("All", ServerSurfacePlane.All, "all")]
    [InlineData("public", ServerSurfacePlane.Public, "public")]
    [InlineData("  PUBLIC  ", ServerSurfacePlane.Public, "public")]
    [InlineData("Admin", ServerSurfacePlane.Admin, "admin")]
    [InlineData("ADMIN", ServerSurfacePlane.Admin, "admin")]
    public void Resolve_ValidServerSurfacePlaneValue_ParsesCaseInsensitively(
        string configuredValue,
        ServerSurfacePlane expectedPlane,
        string expectedWireName)
    {
        var config = BuildConfig((ServerSurfacePlaneOptions.ConfigurationKey, configuredValue));

        var selection = ServerSurfacePlaneSelection.Resolve(config);

        selection.Plane.Should().Be(expectedPlane);
        selection.IncludesPublic.Should().Be(expectedPlane is ServerSurfacePlane.All or ServerSurfacePlane.Public);
        selection.IncludesAdmin.Should().Be(expectedPlane is ServerSurfacePlane.All or ServerSurfacePlane.Admin);
        selection.WireName.Should().Be(expectedWireName);
    }

    [UnitTest]
    public void Resolve_EnvironmentVariableFallback_AppliesWhenPrimaryKeyIsUnset()
    {
        var config = BuildConfig((ServerSurfacePlaneOptions.EnvironmentVariable, "Public"));

        var selection = ServerSurfacePlaneSelection.Resolve(config);

        selection.Plane.Should().Be(ServerSurfacePlane.Public);
        selection.IsPublicOnly.Should().BeTrue();
    }

    [UnitTest]
    public void Resolve_PrimaryKey_TakesPrecedenceOverEnvironmentVariableFallback()
    {
        var config = BuildConfig(
            (ServerSurfacePlaneOptions.ConfigurationKey, "Admin"),
            (ServerSurfacePlaneOptions.EnvironmentVariable, "Public"));

        var selection = ServerSurfacePlaneSelection.Resolve(config);

        selection.Plane.Should().Be(ServerSurfacePlane.Admin);
        selection.IsAdminOnly.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("dmz")]
    [InlineData("99")]
    [InlineData("public,admin")]
    public void ResolveResult_InvalidValue_FailsWithAllowedValuesMessage(string invalidValue)
    {
        var config = BuildConfig((ServerSurfacePlaneOptions.ConfigurationKey, invalidValue));

        var result = ServerSurfacePlaneSelection.ResolveResult(config);

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain(ServerSurfacePlaneOptions.ConfigurationKey);
        result.Error.Should().Contain(invalidValue);
        result.Error.Should().Contain("All, Public, Admin");

        var resolve = () => ServerSurfacePlaneSelection.Resolve(config);
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*All, Public, Admin*");
    }

    [UnitTest]
    public void For_UnsupportedEnumValue_ThrowsArgumentOutOfRangeException()
    {
        var act = () => ServerSurfacePlaneSelection.For((ServerSurfacePlane)42);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static IConfiguration BuildConfig(params (string Key, string? Value)[] entries)
    {
        var data = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            data[key] = value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(data)
            .Build();
    }
}
