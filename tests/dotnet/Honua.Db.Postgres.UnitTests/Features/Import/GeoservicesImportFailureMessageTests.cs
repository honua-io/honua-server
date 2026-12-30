// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeoservicesImportFailureMessageTests
{
    private const string Secret = "s3cr3t-value";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildImportFailureMessage_DependencyFailure_ReportsActualCommitOutcome(bool afterCommit)
    {
        var exception = new PostgresException($"dependency {Secret}", "ERROR", "ERROR", PostgresErrorCodes.DependentObjectsStillExist);
        var stage = afterCommit ? GeoservicesImportService.ImportFailureStage.AfterCommit
            : GeoservicesImportService.ImportFailureStage.Finalizing;

        var message = GeoservicesImportService.BuildImportFailureMessage(exception, stage);

        if (afterCommit)
        {
            message.Should().Contain("Imported rows were already committed");
            message.Should().NotContain("IMPORT_TARGET_HAS_DEPENDENCIES").And.NotContain("Existing data and dependencies were retained");
        }
        else
        {
            message.Should().StartWith("IMPORT_TARGET_HAS_DEPENDENCIES:");
            message.Should().Contain("Existing data and dependencies were retained");
        }
        message.Should().NotContain(Secret);
    }

    [Fact]
    public void BuildImportFailureMessage_GeometryRejectedByDatabase_NamesGeometryAndSqlStateOnly()
    {
        var exception = new PostgresException(
            $"can not mix dimensionality in a geometry near '{Secret}'", "ERROR", "ERROR", "XX000");

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.TransferringFeatures);

        message.Should().StartWith("GEOSERVICES_IMPORT_GEOMETRY_REJECTED:");
        message.Should().Contain("SQLSTATE XX000");
        message.Should().Contain("Z/M");
        message.Should().Contain("No imported data was committed");
        message.Should().NotContain(Secret).And.NotContain("can not mix");
    }

    [Theory]
    [InlineData("22P02", "GEOSERVICES_IMPORT_DATABASE_ERROR:")]
    [InlineData("23505", "GEOSERVICES_IMPORT_DATABASE_ERROR:")]
    [InlineData("42701", "GEOSERVICES_IMPORT_DATABASE_ERROR:")]
    [InlineData("57P01", "GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:")]
    [InlineData("08006", "GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:")]
    [InlineData("53300", "GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:")]
    public void BuildImportFailureMessage_DatabaseError_ReportsSqlStateWithoutMessageText(string sqlState, string expectedPrefix)
    {
        var exception = new PostgresException(
            $"relation \"secret_schema\".\"t\" rejected value '{Secret}'", "ERROR", "ERROR", sqlState);

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.CreatingTable);

        message.Should().StartWith(expectedPrefix);
        message.Should().Contain($"SQLSTATE {sqlState}");
        message.Should().Contain("creating the target table");
        message.Should().NotContain(Secret).And.NotContain("secret_schema");
    }

    [Fact]
    public void BuildImportFailureMessage_LostSessionWrappedByCleanup_ClassifiesTheOriginatingDatabaseFailure()
    {
        // Npgsql reports a terminated session by throwing from the disposed transaction, wrapping the
        // server's FATAL error; the job must report the lost session, not the wrapper.
        var exception = new ObjectDisposedException(
            "NpgsqlTransaction",
            new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", "57P01"));

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.TransferringFeatures);

        message.Should().StartWith("GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:");
        message.Should().Contain("SQLSTATE 57P01");
        message.Should().NotContain("terminating connection").And.NotContain("NpgsqlTransaction");
    }

    [Fact]
    public void BuildImportFailureMessage_ConnectionFailure_DoesNotEchoConnectionDetails()
    {
        var exception = new NpgsqlException($"Failed to connect to db.internal:5432 with Password={Secret}");

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.TransferringFeatures);

        message.Should().StartWith("GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:");
        message.Should().NotContain(Secret).And.NotContain("db.internal");
    }

    [Fact]
    public void BuildImportFailureMessage_SourceHttpFailure_ReportsStatusWithoutUrlOrToken()
    {
        var exception = new HttpRequestException(
            $"Response from https://gis.example/arcgis?token={Secret} was 502", null, HttpStatusCode.BadGateway);

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.TransferringFeatures);

        message.Should().StartWith("GEOSERVICES_SERVICE_ERROR:");
        message.Should().Contain("HTTP 502");
        message.Should().NotContain(Secret).And.NotContain("gis.example");
    }

    [Fact]
    public void BuildImportFailureMessage_ImporterAbort_ReportsTheImportersOwnReason()
    {
        var exception = new GeoservicesImportAbortedException(
            "ArcGIS object-id window 3 exceeded the source transfer limit; the import was not completed.");

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.TransferringFeatures);

        message.Should().Be(
            "GEOSERVICES_IMPORT_ABORTED: ArcGIS object-id window 3 exceeded the source transfer limit; the import was not completed.");
    }

    [Fact]
    public void BuildImportFailureMessage_UnclassifiedFailure_NamesStageButNotExceptionText()
    {
        var exception = new InvalidOperationException($"Host=db;Password={Secret}");

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.DiscoveringLayer);

        message.Should().StartWith("GEOSERVICES_IMPORT_FAILED:");
        message.Should().Contain("discovering source layer metadata");
        message.Should().NotContain(Secret);
    }

    [Fact]
    public void BuildImportFailureMessage_ConnectionLostDuringCommit_DoesNotClaimRollbackOrCommit()
    {
        var exception = new NpgsqlException(
            $"Connection lost after sending COMMIT; Password={Secret}", new IOException("Connection reset"));

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.Committing);

        message.Should().StartWith("GEOSERVICES_IMPORT_DATABASE_UNAVAILABLE:");
        message.Should().Contain("while committing the imported table");
        message.Should().Contain("commit outcome could not be confirmed");
        message.Should().Contain("check the target table and its publication before retrying");
        message.Should().NotContain("No imported data was committed");
        message.Should().NotContain("Imported rows were already committed");
        message.Should().NotContain(Secret).And.NotContain("Connection reset");
    }

    [Fact]
    public void BuildImportFailureMessage_FailureAfterCommit_SaysTheDataWasCommitted()
    {
        var exception = new PostgresException("publish failed", "ERROR", "ERROR", "23505");

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.AfterCommit);

        message.Should().Contain("Imported rows were already committed");
        message.Should().NotContain("No imported data was committed");
    }

    [Theory]
    [InlineData("23503")]
    [InlineData("40001")]
    [InlineData("53200")]
    public void BuildImportFailureMessage_CommitRejectedByDatabase_ReportsNoCommittedData(string sqlState)
    {
        var exception = new ObjectDisposedException("NpgsqlTransaction",
            new PostgresException($"COMMIT rejected: {Secret}", "ERROR", "ERROR", sqlState));

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.Committing);

        message.Should().Contain($"SQLSTATE {sqlState}");
        message.Should().Contain("No imported data was committed");
        message.Should().Contain("any existing target table was left unchanged");
        message.Should().NotContain("commit outcome could not be confirmed");
        message.Should().NotContain("Imported rows were already committed");
        message.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("57P01", "FATAL")]
    [InlineData("08007", "ERROR")]
    [InlineData("40003", "ERROR")]
    public void BuildImportFailureMessage_CommitSessionOrCompletionUnknown_DoesNotClaimRollback(
        string sqlState, string severity)
    {
        var exception = new PostgresException($"Database detail: {Secret}", severity, severity, sqlState);

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.Committing);

        message.Should().Contain("commit outcome could not be confirmed");
        message.Should().NotContain("No imported data was committed");
        message.Should().NotContain("Imported rows were already committed");
        message.Should().NotContain(Secret);
    }

    [UnitTest]
    public void BuildImportFailureMessage_LockNotAvailable_ExplainsAnotherImportOrPublish()
    {
        var exception = new PostgresException($"could not obtain lock: {Secret}", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);

        var message = GeoservicesImportService.BuildImportFailureMessage(
            exception, GeoservicesImportService.ImportFailureStage.Finalizing);

        message.Should().StartWith("GEOSERVICES_IMPORT_DATABASE_ERROR:");
        message.Should().Contain("Another import or publish is currently using the target table");
        message.Should().Contain("SQLSTATE 55P03");
        message.Should().Contain("Wait for the other operation to finish and retry");
        message.Should().Contain("No imported data was committed");
        message.Should().NotContain(Secret);
    }
}
