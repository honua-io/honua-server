// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.SqlServer.Features.Security;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerConnectionSecurityTests
{
    [Theory]
    [InlineData("Server=sql.example;Database=honua;User Id=user;Password=secret")]
    [InlineData("Server=sql.example;Database=honua;Integrated Security=true;Encrypt=false")]
    public void RequireEncryption_ForcesEncryptTrue(string connectionString)
    {
        var secured = SqlServerConnectionSecurity.RequireEncryption(connectionString);

        var builder = new SqlConnectionStringBuilder(secured);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
    }

    [Theory]
    [InlineData("TrustServerCertificate=true")]
    [InlineData("HostNameInCertificate=other.example")]
    [InlineData("ServerCertificate=/tmp/untrusted.pem")]
    public void RequireEncryption_RejectsCertificateOverrides(string option)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            SqlServerConnectionSecurity.RequireEncryption($"Server=sql.example;Password=sensitive;{option}"));
        Assert.DoesNotContain("sensitive", error.ToString());
        Assert.DoesNotContain(option, error.ToString());
    }

    [Fact]
    public void RequireEncryption_PreservesStrictMode()
    {
        var secured = SqlServerConnectionSecurity.RequireEncryption("Server=sql.example;Encrypt=Strict");
        Assert.Equal(SqlConnectionEncryptOption.Strict, new SqlConnectionStringBuilder(secured).Encrypt);
    }

    [Fact]
    public void RequireEncryption_PreservesExplicitCertificateValidationPolicy()
    {
        const string connectionString =
            "Server=sql.example;Database=honua;Integrated Security=true;Encrypt=false;TrustServerCertificate=false";

        var secured = SqlServerConnectionSecurity.RequireEncryption(connectionString);

        var builder = new SqlConnectionStringBuilder(secured);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
        Assert.False(builder.TrustServerCertificate);
    }
}
