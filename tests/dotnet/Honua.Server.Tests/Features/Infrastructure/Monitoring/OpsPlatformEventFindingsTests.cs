// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Infrastructure.Monitoring.OpsExternalEventResourceConditionTests;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsPlatformEventFindingsTests
{
    private const string TaskEvent = "ECS Task State Change";
    private const string ErrorExit = """{"lastStatus":"STOPPED","stopCode":"EssentialContainerExited","stoppedReason":"Essential container in task exited","taskArn":"TASK","containers":[{"name":"honua","exitCode":139}]}""";

    [UnitTheory]
    [InlineData(TaskEvent, ErrorExit, "Essential container in task exited; container honua: exit code 139")]
    [InlineData(TaskEvent, """{"lastStatus":"STOPPED","containers":[{"name":"honua","exitCode":137,"reason":"OutOfMemoryError: container killed due to memory usage"}]}""", "container honua: exit code 137, OutOfMemoryError: container killed due to memory usage")]
    [InlineData(TaskEvent, """{"lastStatus":"STOPPED","stoppedReason":"CannotPullContainerError: manifest unknown"}""", "CannotPullContainerError: manifest unknown")]
    [InlineData("ECS Deployment State Change", """{"eventName":"SERVICE_DEPLOYMENT_FAILED","reason":"ECS deployment circuit breaker: task failed to start."}""", "ECS deployment circuit breaker: task failed to start.")]
    [InlineData("Batch Job State Change", """{"status":"FAILED","statusReason":"Host EC2 terminated","container":{"exitCode":1,"reason":"killed"}}""", "Host EC2 terminated; container: exit code 1, killed")]
    [InlineData("Backup Job State Change", """{"state":"FAILED","statusMessage":"The backup vault does not exist"}""", "The backup vault does not exist")]
    [InlineData("RDS DB Instance Event", """{"EventCategories":["failure"],"Message":"The DB instance has invalid parameters"}""", "The DB instance has invalid parameters")]
    [InlineData("CloudWatch Alarm State Change", """{"state":{"value":"ALARM","reason":"Threshold Crossed: 3 datapoints"}}""", "Threshold Crossed: 3 datapoints")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_EventWithAReason_ShowsTheReason(string type, string detail, string reason)
        => Findings(Start.AddMinutes(1), Report(SourceOf(type), type, detail))
            .Should().ContainSingle().Which.Explanation.Should().Contain($"AWS reported: {reason}");

    private static string SourceOf(string type) => type.Split(' ')[0] switch
    {
        "ECS" => "aws.ecs",
        "Batch" => "aws.batch",
        "Backup" => "aws.backup",
        "RDS" => "aws.rds",
        _ => "aws.cloudwatch",
    };

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReasonWithACredentialOrOfAnyLength_IsRedactedOnOneShortLine()
    {
        var detail = """{"lastStatus":"STOPPED","containers":[{"exitCode":1}],"stoppedReason":"bad setting\nHost=db;Password=hunter2; PADDING"}"""
            .Replace("PADDING", new string('x', 4000), StringComparison.Ordinal);

        var explanation = Findings(Start.AddMinutes(1), Report("aws.ecs", TaskEvent, detail)).Should().ContainSingle().Which.Explanation;

        explanation.Should().Contain("bad setting Host=db;Password=").And.NotContain("hunter2").And.NotContain("\n");
        explanation.Length.Should().BeLessThan(800);
    }
}
