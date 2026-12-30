// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Server.Features.Console.Services;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Console;

// Each store instance is one task; instances over the same tables are a two-task deployment, and a new
// instance after the others are gone is a restart.
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresConsoleStateStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task ContentCreatedOnTaskA_IsServedByTaskBAndAfterRestart()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Content(harness);
        var taskB = Content(harness);
        (await taskB.ListAsync(new ConsoleContentQuery())).Items.Should().BeEmpty();

        var created = await taskA.CreateAsync(Item("roads", ConsoleVisibility.Organization));

        (await taskB.GetAsync(created.Id))!.Name.Should().Be("roads");
        (await taskB.ListAsync(new ConsoleContentQuery())).Items.Should().ContainSingle();
        (await Content(harness).GetAsync(created.Id))!.Generation.Should().Be(1);
    }

    [IntegrationTest]
    public async Task ContentVisibilityPatchedAndDeletedOnTaskA_IsSeenOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Content(harness);
        var taskB = Content(harness);
        var created = await taskA.CreateAsync(Item("parcels", ConsoleVisibility.Personal));
        (await taskB.GetAsync(created.Id))!.Visibility.Should().Be(ConsoleVisibility.Personal);

        await taskA.PatchAsync(created.Id, new ConsoleContentItemPatch { Visibility = ConsoleVisibility.Public });
        (await taskB.GetAsync(created.Id))!.Visibility.Should().Be(ConsoleVisibility.Public);

        (await taskA.DeleteAsync(created.Id)).Should().BeTrue();
        (await taskB.GetAsync(created.Id)).Should().BeNull();
        (await taskB.DeleteAsync(created.Id)).Should().BeFalse();
    }

    [IntegrationTest]
    public async Task ContentUpdatedOnTaskA_RefusesStaleGenerationOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Content(harness);
        var taskB = Content(harness);
        var created = await taskA.CreateAsync(Item("rivers", ConsoleVisibility.Organization));
        var seenByB = await taskB.GetAsync(created.Id);

        await taskA.UpdateAsync(created with { Title = "Rivers (A)" });

        var stale = () => taskB.UpdateAsync(seenByB! with { Title = "Rivers (B)" });
        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("Stale generation*");
        (await taskB.GetAsync(created.Id))!.Title.Should().Be("Rivers (A)");
        var duplicate = () => taskB.CreateAsync(Item("rivers", ConsoleVisibility.Organization) with { Id = created.Id });
        await duplicate.Should().ThrowAsync<InvalidOperationException>();
    }

    [IntegrationTest]
    public async Task PublicLinkMintedOnTaskA_ResolvesOnTaskB_AndExpiryOnTaskB_RefusesItOnTaskA()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Shares(harness);
        var taskB = Shares(harness);
        var link = await taskA.MintPublicLinkAsync("item-1", ConsoleShareAccessTier.PublicLink, null, "owner");

        var resolved = await taskB.ResolvePublicLinkAsync(link.Token!);
        resolved!.ItemId.Should().Be("item-1");
        resolved.AccessTier.Should().Be(ConsoleShareAccessTier.PublicLink);

        (await taskB.ExpirePublicLinkAsync("item-1", link.TokenId, "owner")).Should().BeTrue();
        (await taskA.ResolvePublicLinkAsync(link.Token!)).Should().BeNull();
        (await Shares(harness).ListPublicLinksAsync("item-1")).Should().ContainSingle().Which.IsExpired.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task PublicLinkStored_KeepsOnlyTheDigestOfTheToken()
    {
        await using var harness = await CreateHarnessAsync();
        var link = await Shares(harness).MintPublicLinkAsync("item-2", ConsoleShareAccessTier.PublicLink, null, "owner");

        var stored = await harness.CreateConfigurationDocuments().ReadAsync(
            new ConfigurationCollection<StoredConsoleShare>("console-share", ConsoleStateJsonContext.Default.StoredConsoleShare),
            CancellationToken.None);

        var document = stored.Documents.Should().ContainSingle().Subject;
        JsonSerializer.Serialize(document.Value, ConsoleStateJsonContext.Default.StoredConsoleShare).Should().NotContain(link.Token!);
        (await Shares(harness).ListPublicLinksAsync("item-2")).Should().ContainSingle().Which.Token.Should().BeNull();
        (await Shares(harness).ResolvePublicLinkAsync(link.Token!))!.TokenId.Should().Be(link.TokenId);
    }

    [IntegrationTest]
    public async Task EmbedSwitchedOffOnTaskB_RefusesTokenMintedOnTaskA()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Shares(harness);
        var taskB = Shares(harness);
        await taskA.SetEmbedAsync("map-1", ConsoleShareAccessTier.PublicLink, true, ConsoleEmbedAudience.Map, "owner");
        var token = await taskA.MintEmbedTokenAsync(
            "map-1", ConsoleShareAccessTier.PublicLink, ConsoleEmbedAudience.Map, TimeSpan.FromMinutes(10), "owner");

        (await taskB.RedeemEmbedTokenAsync(token.Token!))!.ItemId.Should().Be("map-1");
        (await taskB.GetAsync("map-1"))!.EmbedAudience.Should().Be(ConsoleEmbedAudience.Map);

        await taskB.SetEmbedAsync("map-1", ConsoleShareAccessTier.PublicLink, false, null, "owner");
        (await taskA.RedeemEmbedTokenAsync(token.Token!)).Should().BeNull();
        (await taskA.RedeemEmbedTokenAsync("not-a-token")).Should().BeNull();
    }

    [IntegrationTest]
    public async Task AccessTierDowngradedToPrivateOnTaskB_DisablesEmbedAndRefusesTokenOnTaskA()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Shares(harness);
        var taskB = Shares(harness);
        await taskA.SetEmbedAsync("map-priv", ConsoleShareAccessTier.PublicLink, true, ConsoleEmbedAudience.Map, "owner");
        var token = await taskA.MintEmbedTokenAsync(
            "map-priv", ConsoleShareAccessTier.PublicLink, ConsoleEmbedAudience.Map, TimeSpan.FromMinutes(10), "owner");

        (await taskB.RedeemEmbedTokenAsync(token.Token!))!.ItemId.Should().Be("map-priv");

        await taskB.UpdateAccessTierAsync("map-priv", ConsoleShareAccessTier.Private, "owner");
        var state = await taskA.GetAsync("map-priv");
        state!.AccessTier.Should().Be(ConsoleShareAccessTier.Private);
        state.EmbedEnabled.Should().BeFalse();
        state.EmbedAudience.Should().BeNull();
        (await taskA.RedeemEmbedTokenAsync(token.Token!)).Should().BeNull();
    }

    [IntegrationTest]
    public async Task OpenDataPageSavedOnTaskA_IsServedByTaskBAndAfterRestart()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = OpenData(harness);
        var taskB = OpenData(harness);
        (await taskB.GetPageAsync("item-3")).Should().BeNull();

        await taskA.SavePageAsync(new ConsoleOpenDataPage { ItemId = "item-3", Title = "Bus stops", License = "CC-BY-4.0" }, "editor");

        var page = await taskB.GetPageAsync("item-3");
        page!.Title.Should().Be("Bus stops");
        page.UpdatedById.Should().Be("editor");
        (await OpenData(harness).GetPageAsync("item-3"))!.License.Should().Be("CC-BY-4.0");
    }

    [IntegrationTest]
    public async Task StacPublishedOnTaskA_IsListedOnTaskB_AndWithdrawalOnTaskB_KeepsTheCollectionId()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = OpenData(harness);
        var taskB = OpenData(harness);
        var first = await taskA.PublishStacAsync("item-4", "editor");
        (await taskB.ListPublishedStacItemIdsAsync()).Should().Equal("item-4");

        (await taskB.UnpublishStacAsync("item-4", "editor"))!.Status.Should().Be(ConsoleStacPublicationStatus.Unpublished);
        (await taskA.ListPublishedStacItemIdsAsync()).Should().BeEmpty();
        (await taskA.UnpublishStacAsync("item-4", "editor")).Should().BeNull();

        var again = await taskA.PublishStacAsync("item-4", "editor");
        again.CollectionId.Should().Be(first.CollectionId);
        again.FirstPublishedAt.Should().Be(first.FirstPublishedAt);
        (await taskB.GetStacPublicationAsync("item-4")).Revision.Should().Be(3);
    }

    [IntegrationTest]
    public async Task ContentUpdatedOnTaskA_RefusesConditionalDeleteOfTheOlderGenerationOnTaskB()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = Content(harness);
        var taskB = Content(harness);
        var created = await taskA.CreateAsync(Item("lakes", ConsoleVisibility.Organization));
        var seenByB = (await taskB.GetAsync(created.Id))!;

        var updated = (await taskA.UpdateAsync(created with { Title = "Lakes (A)" }))!;

        var stale = () => taskB.DeleteAsync(created.Id, seenByB.Generation ?? 0);
        await stale.Should().ThrowAsync<ConsoleContentStaleGenerationException>();
        (await taskB.GetAsync(created.Id))!.Title.Should().Be("Lakes (A)");
        (await taskB.DeleteAsync(created.Id, updated.Generation ?? 0)).Should().BeTrue();
        (await taskA.GetAsync(created.Id)).Should().BeNull();
    }

    [IntegrationTest]
    public async Task ContentDeletedOnTaskA_TakesItsShareAndOpenDataStateWithIt()
    {
        await using var harness = await CreateHarnessAsync();
        var created = await Content(harness).CreateAsync(Item("trails", ConsoleVisibility.Public));
        var link = await Shares(harness).MintPublicLinkAsync(created.Id, ConsoleShareAccessTier.PublicLink, null, "owner");
        await OpenData(harness).SavePageAsync(new ConsoleOpenDataPage { ItemId = created.Id, Title = "Trails" }, "editor");
        await OpenData(harness).PublishStacAsync(created.Id, "editor");

        (await Content(harness).DeleteAsync(created.Id)).Should().BeTrue();

        var taskB = Shares(harness);
        (await taskB.ResolvePublicLinkAsync(link.Token!)).Should().BeNull();
        (await OpenData(harness).GetPageAsync(created.Id)).Should().BeNull();
        (await OpenData(harness).ListPublishedStacItemIdsAsync()).Should().BeEmpty();
        await Content(harness).CreateAsync(Item("trails again", ConsoleVisibility.Public) with { Id = created.Id });
        (await taskB.GetAsync(created.Id)).Should().BeNull("a new item with the same id starts with no share state");
    }

    [IntegrationTest]
    public async Task ConditionalDelete_FailingAfterTheItemIsDeleted_LeavesTheItemAndItsDependents()
    {
        await using var harness = await CreateHarnessAsync();
        var created = await Content(harness).CreateAsync(Item("wetlands", ConsoleVisibility.Public));
        var link = await Shares(harness).MintPublicLinkAsync(created.Id, ConsoleShareAccessTier.PublicLink, null, "owner");
        var refuseShareDelete = $"\"{harness.Schema}\".refuse_share_delete";
        await harness.ExecuteAsync(
            $"CREATE FUNCTION {refuseShareDelete}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'share delete refused'; END $$; " +
            $"CREATE TRIGGER refuse_share_delete BEFORE DELETE ON {harness.Table("configuration_documents")} " +
            $"FOR EACH ROW WHEN (OLD.kind = '{PostgresConsoleShareStore.Kind}') EXECUTE FUNCTION {refuseShareDelete}()");
        try
        {
            var delete = () => Content(harness).DeleteAsync(created.Id, created.Generation!.Value);

            (await delete.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("share delete refused");
        }
        finally
        {
            await harness.ExecuteAsync(
                $"DROP TRIGGER refuse_share_delete ON {harness.Table("configuration_documents")}; DROP FUNCTION {refuseShareDelete}()");
        }

        (await Content(harness).GetAsync(created.Id)).Should().NotBeNull("the item delete rolls back with its dependents");
        (await Shares(harness).ResolvePublicLinkAsync(link.Token!)).Should().NotBeNull();
    }

    [IntegrationTest]
    public async Task WriteInsideARequest_IsReadBackInTheSameRequest()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var request = Request(await documents.GetGenerationAsync(CancellationToken.None));
        var store = new PostgresConsoleOpenDataStore(new(documents, TimeProvider.System, request));
        (await store.GetPageAsync("item-5")).Should().BeNull();

        await store.SavePageAsync(new ConsoleOpenDataPage { ItemId = "item-5", Title = "Wells" }, "editor");

        (await store.GetPageAsync("item-5"))!.Title.Should().Be("Wells", "the writing task reads its own change at once");
    }

    [IntegrationTest]
    public async Task WriteOnTaskA_ReachesTaskBOnItsNextRequest()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var request = Request(await documents.GetGenerationAsync(CancellationToken.None));
        var taskB = new PostgresConsoleOpenDataStore(new(documents, TimeProvider.System, request));
        (await taskB.GetPageAsync("item-6")).Should().BeNull();

        await OpenData(harness).SavePageAsync(new ConsoleOpenDataPage { ItemId = "item-6", Title = "Springs" }, "editor");

        (await taskB.GetPageAsync("item-6")).Should().BeNull("a request keeps the generation it started with");
        request.HttpContext!.Items[RequestConfigurationGeneration.ContextKey] = await documents.GetGenerationAsync(CancellationToken.None);
        (await taskB.GetPageAsync("item-6"))!.Title.Should().Be("Springs");
    }

    [IntegrationTest]
    public async Task ContentDeletedInsideARequest_StopsItsShareLinkOnTheSameTaskAtOnce()
    {
        await using var harness = await CreateHarnessAsync();
        var documents = harness.CreateConfigurationDocuments();
        var request = Request(await documents.GetGenerationAsync(CancellationToken.None));
        var sameTask = new ConsoleStateStorage(documents, TimeProvider.System, request);
        var content = new PostgresConsoleContentStore(sameTask);
        var shares = new PostgresConsoleShareStore(sameTask, harness.CreateSecurityTokenStore());
        var created = await content.CreateAsync(Item("bridges", ConsoleVisibility.Public));
        var link = await shares.MintPublicLinkAsync(created.Id, ConsoleShareAccessTier.PublicLink, null, "owner");
        (await shares.ResolvePublicLinkAsync(link.Token!)).Should().NotBeNull();

        (await content.DeleteAsync(created.Id)).Should().BeTrue();

        (await shares.ResolvePublicLinkAsync(link.Token!)).Should().BeNull(
            "a write through any store on the task refreshes every collection cache on it");
    }

    [IntegrationTest]
    public async Task ConditionalDelete_DeleteAndRecreateBetweenReadAndWrite_DoesNotRemoveRecreatedItemOrDependents()
    {
        await using var harness = await CreateHarnessAsync();
        var created = await Content(harness).CreateAsync(Item("marsh", ConsoleVisibility.Public) with { OwnerId = "owner-a" });
        var collectionStore = new ConfigurationCollectionStore<ConsoleContentItem>(
            harness.CreateConfigurationDocuments(), ConsoleContentCollection());

        using var verifiedOriginal = new ManualResetEventSlim(false);
        using var recreatedWithShare = new ManualResetEventSlim(false);
        var verifyCalls = 0;

        var staleDelete = Task.Run(() => collectionStore.DeleteVerifiedAsync(created.Id, existing =>
        {
            if (Interlocked.Increment(ref verifyCalls) == 1)
            {
                verifiedOriginal.Set();
                recreatedWithShare.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                return;
            }

            if (!string.Equals(existing.OwnerId, "owner-a", StringComparison.Ordinal))
            {
                throw new ConsoleContentStaleGenerationException();
            }
        }, CancellationToken.None));

        verifiedOriginal.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        ConsolePublicLinkToken newLink;
        try { newLink = await RecreateItemWithShareAsync(harness, created.Id); }
        finally { recreatedWithShare.Set(); }

        await FluentActions.Awaiting(() => staleDelete).Should().ThrowAsync<ConsoleContentStaleGenerationException>(
            "the stale delete must miss the recreated revision, re-read the new item, and re-run verification");
        verifyCalls.Should().Be(2);
        (await Content(harness).GetAsync(created.Id))!.OwnerId.Should().Be("owner-b");
        (await Shares(harness).ResolvePublicLinkAsync(newLink.Token!))
            .Should().NotBeNull("dependents of the recreated item must not be deleted by a stale delete");
    }

    private static ConfigurationCollection<ConsoleContentItem> ConsoleContentCollection() => new(
        "console-content",
        Honua.Server.Features.Console.Models.ConsoleJsonContext.Default.ConsoleContentItem)
    {
        DependentKinds =
        [
            PostgresConsoleShareStore.Kind,
            PostgresConsoleOpenDataStore.PageKind,
            PostgresConsoleOpenDataStore.PublicationKind,
        ],
    };

    private static async Task<ConsolePublicLinkToken> RecreateItemWithShareAsync(
        ControlPlaneStateHarness harness, string itemId)
    {
        var content = Content(harness);
        (await content.DeleteAsync(itemId)).Should().BeTrue();
        await content.CreateAsync(Item("marsh (new)", ConsoleVisibility.Public) with { Id = itemId, OwnerId = "owner-b" });
        return await Shares(harness).MintPublicLinkAsync(itemId, ConsoleShareAccessTier.PublicLink, null, "owner-b");
    }

    // A request that captured the generation at its start. Synchronous on purpose: the accessor's context is
    // async-local, and a value set inside an async method would not reach the caller.
    private static HttpContextAccessor Request(long generation)
    {
        var context = new DefaultHttpContext();
        context.Items[RequestConfigurationGeneration.ContextKey] = generation;
        return new HttpContextAccessor { HttpContext = context };
    }

    private static ConsoleContentItem Item(string name, ConsoleVisibility visibility) => new()
    {
        Id = string.Empty,
        Name = name,
        ItemType = ConsoleContentItemType.Layer,
        Visibility = visibility,
        OwnerId = "owner",
    };

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresConsoleStateStoreTests));

    private static PostgresConsoleContentStore Content(ControlPlaneStateHarness harness) => new(SeparateTask(harness));

    private static PostgresConsoleShareStore Shares(ControlPlaneStateHarness harness)
        => new(SeparateTask(harness), harness.CreateSecurityTokenStore());

    private static PostgresConsoleOpenDataStore OpenData(ControlPlaneStateHarness harness) => new(SeparateTask(harness));

    // A new documents instance is a separate task: it shares the tables, not the in-process caches.
    private static ConsoleStateStorage SeparateTask(ControlPlaneStateHarness harness) => new(harness.CreateConfigurationDocuments(), TimeProvider.System);
}
