// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Tier", "Fast")]
public sealed class TileOperationRequestHardeningTests
{
    [UnitTest]
    public void BuildVectorFields_MaskedField_IsLeftOutOfTheArchiveMetadata()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "Owner_SSN", Type = MetadataV2FieldType.String },
            ],
        };

        var fields = TileOperationExecutionCore.BuildVectorFields(resource, ["owner_ssn"]);

        fields.Keys.Should().Equal("name");
    }

    [UnitTheory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("...")]
    public void BuildPublishObjectKey_DotOnlySegment_CannotClimbOutOfThePrefix(string segment)
    {
        var key = TileOperationExecutionCore.BuildPublishObjectKey(new TileOperationExecutionCore.TilePublishObjectKeySpec
        {
            ProviderKeyPrefix = "provider",
            PublishKeyPrefix = "tiles",
            TenantId = segment,
            SchemaName = segment,
            ServiceId = segment,
            LayerId = 3,
            TileMatrixSetId = segment
        });

        key.Split('/').Should().NotContain(part => part.Trim('.').Length == 0);
    }

    [UnitTest]
    public void BuildPublishObjectKey_IsolatesTenantsSchemasAndCollidingServiceNames()
    {
        var tenantA = BuildPublishKey("tenant-a", "schema_a", "parcels");
        var tenantB = BuildPublishKey("tenant-b", "schema_a", "parcels");
        var otherSchema = BuildPublishKey("tenant-a", "schema_b", "parcels");
        var slashService = BuildPublishKey("tenant-a", null, "team/alpha");
        var underscoreService = BuildPublishKey("tenant-a", null, "team_alpha");

        tenantA.Should().NotBe(tenantB);
        tenantA.Should().NotBe(otherSchema);
        slashService.Should().NotBe(underscoreService);
    }

    private static string BuildPublishKey(string? tenantId, string? schemaName, string serviceId) =>
        TileOperationExecutionCore.BuildPublishObjectKey(new TileOperationExecutionCore.TilePublishObjectKeySpec
        {
            PublishKeyPrefix = "tiles",
            TenantId = tenantId,
            SchemaName = schemaName,
            ServiceId = serviceId,
            LayerId = 1,
            TileMatrixSetId = "WebMercatorQuad"
        });

    [UnitTest]
    public void ValidateStartRequest_UnknownOperation_ReturnsTheKnownOperationsList()
    {
        var problem = TileOperationsEndpoints.ValidateStartRequest(
            PlatformAdminContext(Substitute.For<ITileCacheJobService>()), new TileOperationStartRequest { Operation = "reticulate" });

        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Detail.Should().Be(TileCacheExecutionSpecBuilder.KnownOperationsMessage);
    }

    [UnitTest]
    public async Task HandleStartJob_SubmissionRejectsAnArgument_ReturnsAStaticMessage()
    {
        var jobs = Substitute.For<ITileCacheJobService>();
        jobs.SubmitAsync(Arg.Any<TileOperationSubmission>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArgumentException("Bucket internal-bucket-7 rejected key prefix /var/tiles."));

        var result = await TileOperationsEndpoints.HandleStartJob(
            new TileOperationStartRequest { Operation = "purge" }, PlatformAdminContext(jobs), jobs, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<JsonHttpResult<ProblemDetailsResponse>>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value!.Detail.Should().Be("The tile operation request is invalid.");
    }

    private static DefaultHttpContext PlatformAdminContext(ITileCacheJobService jobs)
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(TwoTenantGraphFixture.BuildSnapshot("\"tile-request-hardening\""));
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(TwoTenantGraphFixture.TenantA);
        tenant.Source.Returns(TenantContextSource.Default);

        return new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddLogging()
                .AddSingleton(graphProvider)
                .AddSingleton(jobs)
                .AddSingleton(tenant)
                .AddSingleton(Options.Create(new LimitsOptions()))
                .AddSingleton(Options.Create(new TenantContextOptions { Enabled = false, DefaultTenantId = "public" }))
                .BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "operator"), new Claim(ClaimTypes.Role, "platform_admin")],
                "Test")),
        };
    }
}
