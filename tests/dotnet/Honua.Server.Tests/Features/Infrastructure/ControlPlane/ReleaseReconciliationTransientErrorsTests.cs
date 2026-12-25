// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ReleaseReconciliationTransientErrorsTests
{
    public static TheoryData<Exception> ConnectionErrors =>
    [
        new IOException("The executor closed the connection."),
        new IOException("read failed", new SocketException((int)SocketError.ConnectionReset)),
        new HttpRequestException("connection refused"),
        new TimeoutException()
    ];

    public static TheoryData<Exception> MissingFiles =>
    [
        new FileNotFoundException("release.json"),
        new DirectoryNotFoundException("releases"),
        new InvalidOperationException("The release could not be read.", new FileNotFoundException("release.json"))
    ];

    [UnitTheory]
    [MemberData(nameof(ConnectionErrors))]
    public void IsTransient_LostConnectionOrTimeout_IsRetried(Exception error)
        => ReleaseReconciliationTransientErrors.IsTransient(error).Should().BeTrue();

    [UnitTheory]
    [MemberData(nameof(MissingFiles))]
    public void IsTransient_MissingFile_IsNotRetried(Exception error)
        => ReleaseReconciliationTransientErrors.IsTransient(error).Should().BeFalse();
}
