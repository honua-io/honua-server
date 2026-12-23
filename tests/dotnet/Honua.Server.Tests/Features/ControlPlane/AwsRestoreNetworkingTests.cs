// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.RDS;
using Amazon.RDS.Model;
using Amazon.Runtime;
using Honua.Cloud.Aws.Features.ControlPlane;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.ControlPlane;

public sealed class AwsRestoreNetworkingTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task RestoreNew_PassesAuthorizedSecurityGroups_ToProvider()
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RestoreDBInstanceFromDBSnapshotResponse());
        rds.DescribeDBInstancesAsync(Arg.Any<DescribeDBInstancesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBInstancesResponse
            {
                DBInstances = [new DBInstance { DBInstanceStatus = "available", Endpoint = new Endpoint { Address = "restored.internal" } }]
            });
        using var client = new AwsRdsCellRestoreClient(rds);
        var result = await client.RestoreNewAsync(new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567", "sg-0123456789abcdef0"]), CancellationToken.None);
        Assert.True(result.Available);
        await rds.Received(1).RestoreDBInstanceFromDBSnapshotAsync(
            Arg.Is<RestoreDBInstanceFromDBSnapshotRequest>(request => request.VpcSecurityGroupIds.SequenceEqual(
                new[] { "sg-01234567", "sg-0123456789abcdef0" })), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task RestoreNew_ExistingInstance_DoesNotTreatItAsVerifiedBackup()
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RestoreDBInstanceFromDBSnapshotResponse>(new AmazonRDSException("already exists") { ErrorCode = "DBInstanceAlreadyExists" }));
        using var client = new AwsRdsCellRestoreClient(rds);
        var result = await client.RestoreNewAsync(new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]), CancellationToken.None);
        Assert.False(result.Available);
        await rds.DidNotReceive().DescribeDBInstancesAsync(Arg.Any<DescribeDBInstancesRequest>(), Arg.Any<CancellationToken>());
    }
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task BeginRestore_ReturnsProviderIdentityAndAuthorizedNetworking()
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RestoreDBInstanceFromDBSnapshotResponse { DBInstance = new DBInstance { DbiResourceId = "db-resource-1" } });
        using var client = new AwsRdsCellRestoreClient(rds);
        var start = await client.BeginAsync(new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]), CancellationToken.None);
        Assert.Equal("db-resource-1", start.ResourceId);
        Assert.False(start.RefusedBeforeCreation);
        await rds.Received(1).RestoreDBInstanceFromDBSnapshotAsync(
            Arg.Is<RestoreDBInstanceFromDBSnapshotRequest>(request => request.VpcSecurityGroupIds.SequenceEqual(new[] { "sg-01234567" })),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(ErrorType.Sender, "AccessDenied")]
    [InlineData(ErrorType.Sender, "DBSubnetGroupNotFoundFault")]
    public async Task BeginRestore_CallerSideRejection_ReportsRefusalBeforeCreation(ErrorType errorType, string errorCode)
    {
        var start = await BeginRejectedRestoreAsync(errorType, errorCode);
        Assert.Null(start.ResourceId);
        Assert.True(start.RefusedBeforeCreation);
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(ErrorType.Sender, "DBInstanceAlreadyExists")]
    [InlineData(ErrorType.Receiver, "InternalFailure")]
    public async Task BeginRestore_RejectionWhereAnInstanceCanExist_IsNotTreatedAsRefusal(ErrorType errorType, string errorCode)
    {
        var start = await BeginRejectedRestoreAsync(errorType, errorCode);
        Assert.Null(start.ResourceId);
        Assert.False(start.RefusedBeforeCreation);
    }

    private static async Task<AwsRdsRestoreStart> BeginRejectedRestoreAsync(ErrorType errorType, string errorCode)
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RestoreDBInstanceFromDBSnapshotResponse>(
                new AmazonRDSException("rejected") { ErrorType = errorType, ErrorCode = errorCode }));
        using var client = new AwsRdsCellRestoreClient(rds);
        return await client.BeginAsync(new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]), CancellationToken.None);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task BeginRestore_NetworkFailure_IsNotTreatedAsRefusal()
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RestoreDBInstanceFromDBSnapshotResponse>(new HttpRequestException("connection reset")));
        using var client = new AwsRdsCellRestoreClient(rds);
        var start = await client.BeginAsync(new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]), CancellationToken.None);
        Assert.False(start.RefusedBeforeCreation);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task RestoreNew_CopiesProtectionMultiAzParameterGroupAndLogExportsFromSourceInstance()
    {
        var rds = CreateSourceRdsSubstitute(new ParameterGroupCase("16.4", "postgres16", "postgres16"));
        using var client = new AwsRdsCellRestoreClient(rds);
        var command = new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]);

        var restoreResult = await client.RestoreNewAsync(command, CancellationToken.None);
        var beginResult = await client.BeginAsync(command, CancellationToken.None);

        Assert.True(restoreResult.Available);
        Assert.Equal("db-resource-2", beginResult.ResourceId);
        await rds.Received(2).RestoreDBInstanceFromDBSnapshotAsync(
            Arg.Is<RestoreDBInstanceFromDBSnapshotRequest>(request =>
                request.DeletionProtection == true &&
                request.MultiAZ == true &&
                request.DBParameterGroupName == "honua-custom-pg" &&
                request.EnableCloudwatchLogsExports.SequenceEqual(new[] { "postgresql", "upgrade" })),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task RestoreNew_OmitsParameterGroup_WhenSourceInstanceWasUpgradedToDifferentFamily()
    {
        var rds = CreateSourceRdsSubstitute(new ParameterGroupCase("15.8", "postgres15", "postgres16"));
        using var client = new AwsRdsCellRestoreClient(rds);
        var command = new AwsRdsRestoreCommand(
            "honua-cert-snapshot", "honua-cert-restore-0123456789abcdef", "honua-cert-", "honua-cert-subnet", "cert", 10,
            ["sg-01234567"]);

        var restoreResult = await client.RestoreNewAsync(command, CancellationToken.None);
        var beginResult = await client.BeginAsync(command, CancellationToken.None);

        Assert.True(restoreResult.Available);
        Assert.Equal("db-resource-2", beginResult.ResourceId);
        await rds.Received(2).RestoreDBInstanceFromDBSnapshotAsync(
            Arg.Is<RestoreDBInstanceFromDBSnapshotRequest>(request =>
                request.DeletionProtection == true &&
                request.MultiAZ == true &&
                request.DBParameterGroupName == null &&
                request.EnableCloudwatchLogsExports.SequenceEqual(new[] { "postgresql", "upgrade" })),
            Arg.Any<CancellationToken>());
    }

    private sealed record ParameterGroupCase(
        string SnapshotEngineVersion,
        string SnapshotFamily,
        string LiveGroupFamily);

    private static IAmazonRDS CreateSourceRdsSubstitute(ParameterGroupCase parameterGroup)
    {
        var rds = Substitute.For<IAmazonRDS>();
        StubSnapshotAndSourceInstance(rds, parameterGroup.SnapshotEngineVersion);
        StubParameterGroupCompatibility(rds, parameterGroup);
        rds.DescribeDBInstancesAsync(Arg.Is<DescribeDBInstancesRequest>(r => r.DBInstanceIdentifier != "honua-source-db"), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBInstancesResponse
            {
                DBInstances = [new DBInstance { DBInstanceStatus = "available", Endpoint = new Endpoint { Address = "restored.internal" } }]
            });
        rds.RestoreDBInstanceFromDBSnapshotAsync(Arg.Any<RestoreDBInstanceFromDBSnapshotRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RestoreDBInstanceFromDBSnapshotResponse { DBInstance = new DBInstance { DbiResourceId = "db-resource-2" } });
        return rds;
    }

    private static void StubSnapshotAndSourceInstance(IAmazonRDS rds, string snapshotEngineVersion)
    {
        rds.DescribeDBSnapshotsAsync(Arg.Any<DescribeDBSnapshotsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBSnapshotsResponse
            {
                DBSnapshots =
                [
                    new DBSnapshot
                    {
                        DBSnapshotIdentifier = "honua-cert-snapshot",
                        DBInstanceIdentifier = "honua-source-db",
                        Engine = "postgres",
                        EngineVersion = snapshotEngineVersion,
                    }
                ]
            });
        rds.DescribeDBInstancesAsync(Arg.Is<DescribeDBInstancesRequest>(r => r.DBInstanceIdentifier == "honua-source-db"), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBInstancesResponse
            {
                DBInstances =
                [
                    new DBInstance
                    {
                        DBInstanceIdentifier = "honua-source-db",
                        DeletionProtection = true,
                        MultiAZ = true,
                        DBParameterGroups = [new DBParameterGroupStatus { DBParameterGroupName = "honua-custom-pg" }],
                        EnabledCloudwatchLogsExports = ["postgresql", "upgrade"],
                    }
                ]
            });
    }

    private static void StubParameterGroupCompatibility(IAmazonRDS rds, ParameterGroupCase parameterGroup)
    {
        rds.DescribeDBParameterGroupsAsync(
                Arg.Is<DescribeDBParameterGroupsRequest>(r => r.DBParameterGroupName == "honua-custom-pg"),
                Arg.Any<CancellationToken>())
            .Returns(new DescribeDBParameterGroupsResponse
            {
                DBParameterGroups = [new DBParameterGroup { DBParameterGroupName = "honua-custom-pg", DBParameterGroupFamily = parameterGroup.LiveGroupFamily }]
            });
        rds.DescribeDBEngineVersionsAsync(
                Arg.Is<DescribeDBEngineVersionsRequest>(r => r.Engine == "postgres" && r.EngineVersion == parameterGroup.SnapshotEngineVersion),
                Arg.Any<CancellationToken>())
            .Returns(new DescribeDBEngineVersionsResponse
            {
                DBEngineVersions = [new DBEngineVersion { Engine = "postgres", EngineVersion = parameterGroup.SnapshotEngineVersion, DBParameterGroupFamily = parameterGroup.SnapshotFamily }]
            });
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ObserveRestore_RejectsDifferentProviderResourceIdentity()
    {
        var rds = Substitute.For<IAmazonRDS>();
        rds.DescribeDBInstancesAsync(Arg.Any<DescribeDBInstancesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeDBInstancesResponse
            {
                DBInstances = [new DBInstance { DbiResourceId = "different-resource", DBInstanceStatus = "available", Endpoint = new Endpoint { Address = "other.internal" } }]
            });
        using var client = new AwsRdsCellRestoreClient(rds);
        var result = await client.ObserveAsync("honua-cert-restore-0123456789abcdef", "original-resource", CancellationToken.None);
        Assert.True(result.Failed);
        Assert.False(result.Available);
    }

}
