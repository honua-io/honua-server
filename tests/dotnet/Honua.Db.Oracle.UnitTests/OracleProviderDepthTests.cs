// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Oracle.Features.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Oracle.Tests;

[Trait("Tier", "Fast")]
public sealed class OracleProviderDepthTests
{
    [Theory]
    [InlineData("db.example)(PORT=1521))(SECURITY=(SSL_SERVER_DN_MATCH=NO))(x=1")]
    [InlineData("db.example;foo=bar")]
    [InlineData("db example")]
    public void BuildConnectionString_SecureModeWithUnsafeHost_ThrowsArgumentException(string host)
    {
        var driver = new OracleConnectionDriver(NullLogger<OracleConnectionDriver>.Instance);

        Assert.Throws<ArgumentException>(() => driver.BuildConnectionString(
            new ConnectionTarget(host, 1521, "ORCLPDB1", "app", "secret", SslMode.Require)));
    }

    [Theory]
    [InlineData("ORCLPDB1))(SECURITY=(SSL_SERVER_DN_MATCH=NO))(x=1")]
    [InlineData("ORCL=PDB1")]
    [InlineData("ORCL PDB1")]
    public void BuildConnectionString_SecureModeWithUnsafeServiceName_ThrowsArgumentException(string serviceName)
    {
        var driver = new OracleConnectionDriver(NullLogger<OracleConnectionDriver>.Instance);

        Assert.Throws<ArgumentException>(() => driver.BuildConnectionString(
            new ConnectionTarget("db.example", 1521, serviceName, "app", "secret", SslMode.VerifyFull)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildConnectionString_SecureModeWithInvalidPort_ThrowsArgumentException(int port)
    {
        var driver = new OracleConnectionDriver(NullLogger<OracleConnectionDriver>.Instance);

        Assert.Throws<ArgumentException>(() => driver.BuildConnectionString(
            new ConnectionTarget("db.example", port, "ORCLPDB1", "app", "secret", SslMode.Require)));
    }
}
