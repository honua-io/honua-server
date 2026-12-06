// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Security;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SecretValueExtractorTests
{
    [Fact]
    public void ExtractValue_AwsFormatSecretWithoutDatabase_BuildsStringForPostgresDatabaseWithoutSslMode()
    {
        const string secret = """{"username":"app","password":"p;w=d","host":"db.example.com","port":5432,"engine":"postgres"}""";

        var builder = new NpgsqlConnectionStringBuilder(SecretValueExtractor.ExtractValue(secret));

        builder.Host.Should().Be("db.example.com");
        builder.Port.Should().Be(5432);
        builder.Username.Should().Be("app");
        builder.Password.Should().Be("p;w=d");
        builder.Database.Should().Be("postgres");
        SecretValueExtractor.ExtractValue(secret).Should().NotContainEquivalentOf("ssl mode",
            "the connection's own SSL mode applies when the secret names none");
    }

    [Theory]
    [InlineData("verify-full", SslMode.VerifyFull)]
    [InlineData("require", SslMode.Require)]
    [InlineData("VerifyCA", SslMode.VerifyCA)]
    public void ExtractValue_SecretNamingSslMode_KeepsIt(string sslMode, SslMode expected)
    {
        var secret = $$"""{"username":"app","password":"pw","host":"db.example.com","port":"6432","dbname":"gis","sslmode":"{{sslMode}}"}""";

        var builder = new NpgsqlConnectionStringBuilder(SecretValueExtractor.ExtractValue(secret));

        builder.SslMode.Should().Be(expected);
        builder.Port.Should().Be(6432);
        builder.Database.Should().Be("gis");
    }

    [Theory]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","sslmode":"sometimes"}""")]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":"not-a-port"}""")]
    public void ExtractValue_SecretWithInvalidSslModeOrPort_IsNotTurnedIntoAConnectionString(string secret)
    {
        SecretValueExtractor.ExtractValue(secret).Should().Be(secret);
    }
}
