// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Data.Common;
using System.Reflection;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Snowflake.Features.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Snowflake.Data.Client;

namespace Honua.Db.Snowflake.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class SnowflakeConnectionDriverTests
{
    [Theory]
    [InlineData("plain-password")]
    [InlineData("pa;ss=word")]
    [InlineData("x;host=other.example;insecuremode=true")]
    [InlineData("{braced};value")]
    [InlineData("quote\"and'apostrophe")]
    public void BuildConnectionString_PasswordWithSeparators_ParsesBackToTheSameFourKeys(string password)
    {
        var connectionString = CreateDriver().BuildConnectionString(
            new ConnectionTarget("acme-xy12345", 443, "ANALYTICS", "loader", password, SslMode.Require));

        var parsed = new DbConnectionStringBuilder { ConnectionString = connectionString };
        Assert.Equal(
            ["account", "db", "password", "user"],
            parsed.Keys.Cast<string>().Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("acme-xy12345", parsed["account"]);
        Assert.Equal("loader", parsed["user"]);
        Assert.Equal(password, parsed["password"]);
        Assert.Equal("ANALYTICS", parsed["db"]);
    }

    [Theory]
    [InlineData("account=acme")]
    [InlineData("account=org_account.us-east-1")]
    [InlineData("account=org-account.us-east-1.aws")]
    [InlineData("ACCOUNT=Acme_Prod")]
    [InlineData("account=acme;host=acme.privatelink.snowflakecomputing.com")]
    [InlineData("account=acme;host=")]
    [InlineData("account=acme;host=other.example")]
    [InlineData("account=acme;HOST=other.example")]
    [InlineData("host=other.example;account=acme")]
    [InlineData("account=acme;host=first.example;host=second.example")]
    [InlineData("account=acme;h ost=other.example")]
    [InlineData("account=acme; host = other.example ")]
    public void InspectConnectionString_AcceptedString_ReportsTheHostTheDriverConnectsTo(string endpoint)
    {
        var connectionString = $"{endpoint};user=loader;password=secret";

        var security = CreateDriver().InspectConnectionString(connectionString);

        Assert.Equal([HostTheDriverConnectsTo(connectionString)], security.Hosts);
        Assert.True(security.RequiresTls);
    }

    [Theory]
    [InlineData("account=acme;\"host\"=other.example")]
    [InlineData("account=acme;host=\"\"")]
    [InlineData("account=acme;host=acme.snowflakecomputing.com/other.example")]
    [InlineData("account=acme;host=acme.snowflakecomputing.com@other.example")]
    [InlineData("account=acme;host=acme.snowflakecomputing.com:8443")]
    [InlineData("account=acme;host=other.example#.snowflakecomputing.com")]
    [InlineData("account=other.example/")]
    [InlineData("account=other.example#")]
    [InlineData("account=user@other.example:443/")]
    [InlineData("account=")]
    [InlineData("user=loader")]
    [InlineData("account=acme;allowUnderscoresInHost=true")]
    [InlineData("account=acme;useProxy=true;proxyHost=other.example;proxyPort=443")]
    [InlineData("account=acme;insecuremode=true")]
    [InlineData("account=acme;certRevocationCheckMode=disabled")]
    [InlineData("account=acme;scheme=http")]
    [InlineData("account=acme;authenticator=https://other.example")]
    [InlineData("account=acme;authenticator=externalbrowser")]
    [InlineData("account=acme;authenticator=workload_identity")]
    [InlineData("account=acme;authenticator=workload_identity;workload_identity_provider=aws")]
    [InlineData("account=acme;authenticator=oauth_client_credentials;oauthTokenRequestUrl=https://other.example")]
    public void InspectConnectionString_EndpointOrAuthenticatorBypass_IsRefused(string settings)
    {
        Assert.Throws<ArgumentException>(
            () => CreateDriver().InspectConnectionString($"{settings};password=secret"));
    }

    private static SnowflakeConnectionDriver CreateDriver()
        => new(NullLogger<SnowflakeConnectionDriver>.Instance);

    // The driver exposes no public view of the host it derives, so read it from its own parser: an
    // upgrade that changes the derivation then fails here instead of slipping past the host policy.
    private static string HostTheDriverConnectsTo(string connectionString)
    {
        var assembly = typeof(SnowflakeDbConnection).Assembly;
        var contextType = assembly.GetType("Snowflake.Data.Core.Session.SessionPropertiesContext", throwOnError: true)!;
        var parse = assembly.GetType("Snowflake.Data.Core.SFSessionProperties", throwOnError: true)!
            .GetMethod("ParseConnectionString", BindingFlags.Static | BindingFlags.NonPublic, [typeof(string), contextType])!;
        var properties = (IDictionary)parse.Invoke(
            null, [connectionString, Activator.CreateInstance(contextType, nonPublic: true)])!;
        var hostKey = Enum.Parse(assembly.GetType("Snowflake.Data.Core.SFSessionProperty", throwOnError: true)!, "HOST");
        return (string)properties[hostKey]!;
    }
}
