// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Npgsql;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ConfigurationDocumentRevisionTests
{
    [IntegrationTheory]
    [InlineData("key = key")]
    [InlineData("payload = payload")]
    [InlineData("revision = revision + 1")]
    public async Task FindAsync_AfterAnUpdateThatLeavesThePayloadAlone_ReadsTheSameRevision(string assignment)
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var policy = await new PostgresRateLimitPolicyStore(documents).CreatePolicyAsync(Policy(10));
        var before = (await documents.FindAsync(RateCollection(), Key(policy), default))!;

        await harness.ExecuteAsync($"UPDATE {harness.Table("configuration_documents")} SET {assignment}");

        (await documents.FindAsync(RateCollection(), Key(policy), default)).Should().BeEquivalentTo(before);
    }

    [IntegrationTest]
    public async Task FindAsync_PayloadCannotBeDecrypted_NamesTheDocumentAndADeletedRowCanBeSavedAgain()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var policy = await new PostgresRateLimitPolicyStore(documents).CreatePolicyAsync(Policy(10));
        var key = Key(policy);
        var table = harness.Table("configuration_documents");
        await harness.ExecuteAsync($"UPDATE {table} SET payload = '\\x00'");

        var unreadable = await Assert.ThrowsAsync<CryptographicException>(() => documents.FindAsync(RateCollection(), key, default));

        unreadable.Message.Should().Contain($"{RateKind}/{key} at revision 2").And.Contain("delete the document's row");
        await harness.ExecuteAsync($"DELETE FROM {table} WHERE key = @key", new NpgsqlParameter("key", key));
        (await documents.WriteAsync(RateCollection(), new(key, 0, policy), default)).Should().BeTrue();
        (await documents.FindAsync(RateCollection(), key, default))!.Value.RequestsPerWindow.Should().Be(10);
    }
}
