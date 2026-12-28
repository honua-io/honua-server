// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.ObjectStorage;
using Honua.FileStorage;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

// A connection to a bucket encrypted with a customer managed KMS key must be able to read what it lists,
// and its test must prove a read rather than only a listing.
public sealed class AwsObjectStoreEncryptedReadTests
{
    private const string KmsDenial =
        "User: arn:aws:sts::123456789012:assumed-role/honua-connection-customer/honua-connection is not authorized to perform: kms:Decrypt on resource: arn:aws:kms:eu-west-1:123456789012:key/0f1e2d3c because no session policy allows the kms:Decrypt action";

    private static readonly ObjectStorageConnection BuiltIn = AwsObjectStoreClientFactoryTests.Customer with
    {
        BuiltIn = true,
        RoleArn = null,
    };

    [UnitTest]
    public void AssumeRoleRequest_SessionPolicy_AllowsKmsDecryptOnlyThroughS3InTheBucketRegionForTheConnectionObjects()
    {
        var request = AwsObjectStoreClientFactory.BuildAssumeRoleRequest(AwsObjectStoreClientFactoryTests.Customer);

        using var policy = JsonDocument.Parse(request.Policy);
        var decrypt = policy.RootElement.GetProperty("Statement").EnumerateArray()
            .Single(statement => statement.GetProperty("Action").GetString() == "kms:Decrypt");
        Assert.Equal("Allow", decrypt.GetProperty("Effect").GetString());
        Assert.Equal("arn:aws:kms:eu-west-1:*:key/*", decrypt.GetProperty("Resource").GetString());
        var condition = decrypt.GetProperty("Condition");
        Assert.Equal("s3.eu-west-1.amazonaws.com", condition.GetProperty("StringEquals").GetProperty("kms:ViaService").GetString());
        Assert.Equal(
            ["arn:aws:s3:::customer-bucket", "arn:aws:s3:::customer-bucket/*"],
            condition.GetProperty("StringLike").GetProperty("kms:EncryptionContext:aws:s3:arn").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain(
            policy.RootElement.GetProperty("Statement").EnumerateArray(),
            statement => statement.GetProperty("Action").GetString() is "kms:GenerateDataKey" or "kms:Encrypt");
    }

    [UnitTest]
    public async Task Test_ListsButCannotReadAnObject_IsUnhealthyWithADistinctMessage()
    {
        using var s3 = new FakeS3();
        using var factory = s3.CreateFactory();
        s3.Objects["layers/parcels.parquet"] = Encoding.ASCII.GetBytes("PAR1rest");
        s3.Unreadable.Add("layers/parcels.parquet");

        var result = await new AwsObjectStoreConnector(factory).TestAsync(BuiltIn, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("can list", result.Message, StringComparison.Ordinal);
        Assert.Contains("cannot read", result.Message, StringComparison.Ordinal);
        Assert.Equal("layers/parcels.parquet", Assert.Single(s3.Reads).Key);
    }

    [UnitTheory]
    [InlineData(KmsDenial, "kms:Decrypt")]
    [InlineData("Access Denied on arn:aws:s3:::kms-exports/layers/parcels.parquet", "s3:GetObject")]
    public async Task Test_ReadDenied_NamesWhetherKmsOrS3Refused(string denial, string missingPermission)
    {
        using var s3 = new FakeS3 { UnreadableMessage = denial };
        using var factory = s3.CreateFactory();
        s3.Objects["layers/parcels.parquet"] = Encoding.ASCII.GetBytes("PAR1rest");
        s3.Unreadable.Add("layers/parcels.parquet");

        var result = await new AwsObjectStoreConnector(factory).TestAsync(BuiltIn, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains(missingPermission, result.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task Test_ReadsARangeOfAnExistingObject_IsHealthy()
    {
        using var s3 = new FakeS3();
        using var factory = s3.CreateFactory();
        s3.Objects["layers/"] = [];
        s3.Objects["layers/parcels.parquet"] = Encoding.ASCII.GetBytes("PAR1rest");

        var result = await new AwsObjectStoreConnector(factory).TestAsync(BuiltIn, CancellationToken.None);

        Assert.True(result.IsHealthy, result.Message);
        var read = Assert.Single(s3.Reads);
        Assert.Equal("layers/parcels.parquet", read.Key);
        Assert.NotNull(read.ByteRange);
    }

    [UnitTest]
    public async Task Import_ReadDeniedByKms_NamesTheKmsKeyAsTheCause()
    {
        using var s3 = new FakeS3 { UnreadableMessage = KmsDenial };
        using var factory = s3.CreateFactory();
        s3.Objects["layers/parcels.parquet"] = Encoding.ASCII.GetBytes("PAR1rest");
        s3.Unreadable.Add("layers/parcels.parquet");

        var refused = await Assert.ThrowsAsync<ImportObjectStoreException>(() => new AwsImportObjectStoreReader(factory).OpenReadAsync(
            new ImportObjectLocation { Connection = BuiltIn, Key = "layers/parcels.parquet" }, "\"etag\"", CancellationToken.None));

        Assert.Equal(ImportObjectStoreProblems.Forbidden, refused.Code);
        Assert.Contains("KMS", refused.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task Head_MissingObjectAnsweredForbidden_IsReportedAsNotFound()
    {
        using var s3 = new FakeS3();
        using var factory = s3.CreateFactory();
        s3.Objects["layers/present.parquet"] = Encoding.ASCII.GetBytes("PAR1rest");

        var refused = await Assert.ThrowsAsync<ImportObjectStoreException>(() => new AwsImportObjectStoreReader(factory).HeadAsync(
            new ImportObjectLocation { Connection = BuiltIn, Key = "layers/missing.parquet" }, CancellationToken.None));

        Assert.Equal(ImportObjectStoreProblems.NotFound, refused.Code);
    }

    [UnitTest]
    public async Task Reader_TransientFailures_ThrowUnavailableNotForbidden()
    {
        using var slowDownS3 = new FailingReadS3(new Amazon.S3.AmazonS3Exception("slow down") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" });
        using var slowDownFactory = new AwsObjectStoreClientFactory(new AwsObjectStoreClientSeams { HostClient = slowDownS3 });
        var location = new ImportObjectLocation { Connection = BuiltIn, Key = "layers/parcels.parquet" };

        var headFailure = await Assert.ThrowsAsync<ImportObjectStoreException>(
            () => new AwsImportObjectStoreReader(slowDownFactory).HeadAsync(location, CancellationToken.None));
        var readFailure = await Assert.ThrowsAsync<ImportObjectStoreException>(
            () => new AwsImportObjectStoreReader(slowDownFactory).OpenReadAsync(location, "\"etag\"", CancellationToken.None));

        using var unreachableS3 = new FailingReadS3(new Amazon.Runtime.AmazonClientException("network down"));
        using var unreachableFactory = new AwsObjectStoreClientFactory(new AwsObjectStoreClientSeams { HostClient = unreachableS3 });
        var unreachableHead = await Assert.ThrowsAsync<ImportObjectStoreException>(
            () => new AwsImportObjectStoreReader(unreachableFactory).HeadAsync(location, CancellationToken.None));
        var unreachableRead = await Assert.ThrowsAsync<ImportObjectStoreException>(
            () => new AwsImportObjectStoreReader(unreachableFactory).OpenReadAsync(location, "\"etag\"", CancellationToken.None));

        Assert.Equal(ImportObjectStoreProblems.Unavailable, headFailure.Code);
        Assert.Equal(ImportObjectStoreProblems.Unavailable, readFailure.Code);
        Assert.Equal(ImportObjectStoreProblems.Unavailable, unreachableHead.Code);
        Assert.Equal(ImportObjectStoreProblems.Unavailable, unreachableRead.Code);
    }

    private sealed class FailingReadS3(Exception error) : Amazon.S3.AmazonS3Client(
        new Amazon.Runtime.BasicAWSCredentials("unit", "unit"),
        new Amazon.S3.AmazonS3Config { RegionEndpoint = Amazon.RegionEndpoint.USEast1 })
    {
        public override Task<Amazon.S3.Model.GetObjectMetadataResponse> GetObjectMetadataAsync(
            Amazon.S3.Model.GetObjectMetadataRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromException<Amazon.S3.Model.GetObjectMetadataResponse>(error);

        public override Task<Amazon.S3.Model.GetObjectResponse> GetObjectAsync(
            Amazon.S3.Model.GetObjectRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromException<Amazon.S3.Model.GetObjectResponse>(error);
    }
}
