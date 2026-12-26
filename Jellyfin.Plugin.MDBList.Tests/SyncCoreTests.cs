using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace MdbListSync.Tests;

/// <summary>
/// What sync_scenarios.json can't express: changes made while a sync runs, a
/// sync that fails partway, episodes in one file, and random edits on both
/// sides.
/// </summary>
public class SyncCoreTests
{
    private const string W1 = "2026-11-01T20:00:00";
    private const string W2 = "2026-11-20T20:00:00";
    private const string W3 = "2026-11-30T20:00:00";

    private static Task<List<string>> SyncAsync(SyncCoreWorld world)
    {
        world.Time = world.Time.AddMinutes(67);
        return world.SyncAsync();
    }

    private static void Change(SyncCoreWorld world, string title, SyncKind kind, string? value)
    {
        world.Time = world.Time.AddMinutes(67);
        world.MdbList.Change(title, kind, value);
    }

    [Theory]
    [InlineData(nameof(SyncKind.Watched), W3, W2, "watch matrix")]
    [InlineData(nameof(SyncKind.Ratings), "10", "3", "rate matrix")]
    [InlineData(nameof(SyncKind.Ratings), null, "3", "unrate matrix")]
    public async Task AChangeMadeDuringASyncIsKeptAndSentOnTheNext(string kindName, string? change, string remote, string sent)
    {
        var kind = Enum.Parse<SyncKind>(kindName);
        var world = new SyncCoreWorld();
        var item = world.Library.Add("a", watched: W1, rating: "8");
        await SyncAsync(world);
        Change(world, "matrix", kind, remote);
        world.MdbList.OnRead = reading =>
        {
            if (reading == kind)
            {
                item[kind] = change;
                world.SavedAsync("a", only: kind, send: false).GetAwaiter().GetResult();
            }
        };
        Assert.Empty(await SyncAsync(world));
        Assert.Equal(change, item[kind]);

        world.MdbList.OnRead = null;
        Assert.Equal([sent], await SyncAsync(world));
        Assert.Equal(change, world.MdbList.Values[("matrix", kind)]);
        Assert.Equal(change, item[kind]);
    }

    [Fact]
    public async Task AnItemDeletedDuringASyncDoesNotFailIt()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        world.Library.Add("b", "heat");
        await SyncAsync(world);
        Change(world, "matrix", SyncKind.Watched, W2);
        Change(world, "heat", SyncKind.Watched, W2);
        world.MdbList.OnRead = _ => world.Library.Items.Remove("a");
        await SyncAsync(world);
        Assert.Equal(W2, world.Library.Items["b"].Watched);
    }

    [Fact]
    public async Task WhatWasSentBeforeAFailureIsNotSentAgain()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        world.Library.Add("e", "s1e1", W1);
        world.MdbList.Fails = payload => payload.ContainsKey("shows");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(world));
        Assert.Equal(["watch matrix"], world.MdbList.Sent);
        world.MdbList.Fails = null;
        Assert.Equal(["watch s1e1"], await SyncAsync(world));
    }

    [Fact]
    public async Task ASendThatFailsDoesNotHoldBackWhatMdbListHas()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        world.Library.Add("b", "heat");
        await SyncAsync(world);
        world.Library.Items["a"].Watched = W2;
        Change(world, "heat", SyncKind.Watched, W3);
        world.MdbList.Fails = _ => true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(world));
        Assert.Equal(W3, world.Library.Items["b"].Watched);

        world.MdbList.Fails = null;
        Assert.Equal(["watch matrix"], await SyncAsync(world));
        Assert.Equal(W2, world.MdbList.Watched("matrix"));
    }

    [Fact]
    public async Task ChangesMadeTogetherAreSentTogether()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", "heat", W1);
        world.Library.Add("b", "s1e1");
        world.Library.Add("c", "s1e2");
        await SyncAsync(world);

        // One that failed before stays for the sync
        world.Library.SetWatched("a", null);
        await world.SavedAsync("a", only: SyncKind.Watched, send: false);
        world.Time = world.Time.AddMinutes(1);

        world.MdbList.Sent.Clear();
        var requests = 0;
        world.MdbList.Fails = _ => ++requests < 0;
        foreach (var name in new[] { "b", "c" })
        {
            world.Library.SetWatched(name, W2);
        }

        await world.SavedAsync(["b", "c"], SyncKind.Watched);
        Assert.Equal(["watch s1e1", "watch s1e2"], world.MdbList.Sent.Order());
        Assert.Equal(1, requests);
        Assert.Equal(["unwatch heat"], await SyncAsync(world));
    }

    [Theory]
    [InlineData("""{"imdb": "tt0133093", "tmdb": 77}""", "9", "9")]
    [InlineData("""{"imdb": "tt77", "tmdb": 603}""", "9", "9")]
    public async Task TitlesSharingOneIdButNotAnotherHaveTheirOwnEntries(string otherIds, string first, string second)
    {
        // MDBList goes by the IMDb id first, or the TMDb id if it doesn't know
        // that: both are one title there and get the rating it has
        var world = new SyncCoreWorld();
        world.Library.Add("a", rating: "5", ids: JsonNode.Parse("""{"imdb": "tt0133093", "tmdb": 603}"""));
        world.Library.Add("b", rating: "9", ids: JsonNode.Parse(otherIds));
        await SyncAsync(world);
        var writes = 0;
        world.MdbList.Fails = _ => ++writes < 0;
        await SyncAsync(world);
        await SyncAsync(world);
        Assert.Equal(0, writes);
        Assert.Equal((first, second), (world.Library.Items["a"].Rating, world.Library.Items["b"].Rating));
        Assert.Equal(2, world.Seen(SyncKind.Ratings).Count);

        world.Library.SetRating("b", null);
        await world.SavedAsync("b", only: SyncKind.Ratings);
        await SyncAsync(world);
        await SyncAsync(world);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task EpisodesGivenTheSameIdByMistakeKeepTheirOwnWatches()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", "s1e1", W1).EpisodeIds = new() { ["tvdb"] = "1" };
        world.Library.Add("b", "s1e2").EpisodeIds = new() { ["tvdb"] = "1" };
        Assert.Equal(["watch s1e1"], await SyncAsync(world));
        Assert.Empty(await SyncAsync(world));
        Assert.Null(world.Library.Items["b"].Watched);
    }

    [Fact]
    public async Task ATitleWithOnlyAnIdMdbListDoesNotUseIsLeftOut()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1, rating: "8", ids: JsonNode.Parse("""{"kitsu": 5}"""));
        world.Library.Add("b", "heat");
        world.MdbList.Fails = _ => true;
        await SyncAsync(world);
        await SyncAsync(world);
        await world.SavedAsync("a");
        Assert.DoesNotContain(world.Seen(SyncKind.Watched).Values, copy => copy.Value is not null);
    }

    [Fact]
    public async Task AFullListThatMissesTitlesClearsNothing()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1, rating: "8");
        await SyncAsync(world);
        world.Time = world.Time.AddDays(40);
        world.MdbList.Empty = true;
        Assert.Empty(await SyncAsync(world));
        Assert.Equal((W1, "8"), (world.Library.Items["a"].Watched, world.Library.Items["a"].Rating));
    }

    [Fact]
    public async Task ATitleIsAskedAboutOnce()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a");
        await SyncAsync(world);
        Assert.Empty(world.MdbList.Asked); // The first sync reads the full list
        world.Library.Add("b", "heat");
        await SyncAsync(world);
        await SyncAsync(world);
        Assert.Equal(["movie tmdb 949", "movie tmdb 949"], world.MdbList.Asked); // Watched and rating
    }

    [Fact]
    public async Task TheFullListGivesAnEpisodeItsOwnWatchNotThatOfItsNumbers()
    {
        // MDBList's S05E10 has nothing to tell it's another episode by
        var world = new SyncCoreWorld();
        world.Library.Add("b", "heat");
        await SyncAsync(world);
        Change(world, "s1e1", SyncKind.Watched, W1);
        Change(world, "s5e10", SyncKind.Watched, W3);
        await SyncAsync(world);
        world.Library.Add("a", "s5e10").EpisodeIds = new() { ["tvdb"] = "349232" };
        for (var i = 0; i < 1000; i++)
        {
            world.Library.Add("many" + i, "heat", ids: JsonNode.Parse($$"""{"tmdb": {{900000 + i}}}"""));
        }

        await SyncAsync(world);
        Assert.Equal(W1, world.Library.Items["a"].Watched);
    }

    [Fact]
    public async Task ARemovalRefusedForANewCopyIsMadeLater()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1, rating: "8");
        await SyncAsync(world);
        world.Library.Delete("a");
        var item = world.Library.Add("b", watched: W1, rating: "8");
        Change(world, "matrix", SyncKind.Watched, null);
        Change(world, "matrix", SyncKind.Ratings, null);
        world.Library.Refuse.Add("b");
        Assert.Empty(await SyncAsync(world));
        world.Library.Refuse.Clear();
        Assert.Empty(await SyncAsync(world));
        Assert.Equal((null, null), (item.Watched, item.Rating));
    }

    [Fact]
    public async Task ALibraryThatReadsBackEmptyMissesNothing()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a");
        await SyncAsync(world);
        Change(world, "matrix", SyncKind.Watched, W3);
        world.Library.Delete("a");
        await SyncAsync(world);
        world.Library.Restore("a");
        await SyncAsync(world);
        Assert.Equal(W3, world.Library.Items["a"].Watched);
    }

    [Fact]
    public async Task ALibraryThatFailsPartwayGetsTheRestOnTheNext()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        world.Library.Add("b", "heat", W1);
        world.Library.Add("c", "s1e1", W1);
        await SyncAsync(world);
        Change(world, "matrix", SyncKind.Watched, null);
        world.MdbList.Change("heat", SyncKind.Watched, null);
        world.MdbList.Change("s1e1", SyncKind.Watched, W3);
        world.Library.Broken.Add("b");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(world));
        Assert.Null(world.Library.Items["a"].Watched);

        // Watched again since: not a copy of what was cleared
        world.Library.Broken.Clear();
        Assert.Empty(await SyncAsync(world));
        Assert.Null(world.Library.Items["a"].Watched);
        Assert.Null(world.Library.Items["b"].Watched);
        Assert.Equal(W3, world.Library.Items["c"].Watched);
    }

    [Theory]
    [InlineData(null, "7", null)]
    [InlineData("5", null, "5")]
    public async Task AChangeThatReplacesAWaitingOneReachesOtherCopies(string? before, string? waiting, string? after)
    {
        // MDBList never got the waiting one, so nothing changes there
        var world = new SyncCoreWorld();
        world.Library.Add("a", rating: before);
        world.Library.Add("b", rating: before);
        await SyncAsync(world);
        world.Library.SetRating("a", waiting);
        await world.SavedAsync("a", only: SyncKind.Ratings, send: false);
        world.Time = world.Time.AddMinutes(1);
        world.Library.SetRating("b", after);
        await world.SavedAsync("b", only: SyncKind.Ratings);
        await SyncAsync(world);
        Assert.Equal((after, after, after), (world.Library.Items["a"].Rating, world.Library.Items["b"].Rating, world.MdbList.Rating("matrix")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeReplacesAWaitingOneOfACopyWithOtherIds(bool failed)
    {
        // Cleared on one and rated as before on the other: MDBList has nothing
        // new to say, and the older one is not to be sent after the later
        var world = new SyncCoreWorld();
        world.Library.Add("a", "s1e1", rating: "5");
        SetIds(world.Library.Add("b", "s1e1", rating: "5"), 1);
        await SyncAsync(world);
        await SyncAsync(world);
        world.Library.SetRating("a", null);
        await world.SavedAsync("a", only: SyncKind.Ratings, send: false);
        world.Time = world.Time.AddMinutes(1);
        await world.SavedAsync("b", only: SyncKind.Ratings, send: failed);
        Assert.Equal("5", failed ? world.MdbList.Rating("s1e1") : Assert.Single(world.Queue(SyncKind.Ratings)).Value.Value);
        await SyncAsync(world);
        Assert.Equal(("5", "5", "5"), (world.Library.Items["a"].Rating, world.Library.Items["b"].Rating, world.MdbList.Rating("s1e1")));
    }

    [Fact]
    public async Task AWaitingChangeOfADeletedCopyDoesNotHideWhatMdbListHasFromAnother()
    {
        var world = new SyncCoreWorld();
        var item = world.Library.Add("a", "s1e1", W1);
        SetIds(world.Library.Add("b", "s1e1", W1), 1);
        await SyncAsync(world);
        world.Library.PlayPartway("a");
        world.Library.SetWatched("b", null);
        await world.SavedAsync("b", only: SyncKind.Watched, send: false);
        world.Library.Delete("b");
        world.Time = world.Time.AddMinutes(67);
        world.MdbList.Change("s1e1", SyncKind.Watched, world.Now);
        Assert.Empty(await SyncAsync(world));
        Assert.Equal(world.MdbList.Watched("s1e1"), item.Watched);
    }

    [Fact]
    public async Task AFileThatCouldNotBeClearedIsClearedOnTheNext()
    {
        var world = new SyncCoreWorld();
        world.MdbList.Change("s1e1", SyncKind.Ratings, "8");
        world.Library.Add("s1e1", "s1e1", file: "both");
        world.Library.Add("s1e2", "s1e2", file: "both");
        await SyncAsync(world);
        await SyncAsync(world);
        Change(world, "s1e1", SyncKind.Ratings, null);
        world.Library.Refuse.Add("s1e1");
        await SyncAsync(world);
        Assert.Equal("8", world.Library.Items["s1e1"].Rating);
        world.Library.Refuse.Clear();
        await SyncAsync(world);
        Assert.Null(world.Library.Items["s1e1"].Rating);
    }

    [Fact]
    public async Task ThumbsAreIgnoredButOtherRatingsAndClearingThemAreSent()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", rating: "8");
        world.Library.Add("b", "heat");
        await SyncAsync(world);
        foreach (var (name, rating, sent) in new[] { ("a", null, "unrate matrix"), ("b", "10", null), ("b", null, null), ("b", "1", null), ("b", "7", "rate heat"), ("b", null, "unrate heat") })
        {
            world.Time = world.Time.AddMinutes(1);
            world.MdbList.Sent.Clear();
            world.Library.SetRating(name, rating);
            await world.SavedAsync(name, only: SyncKind.Ratings, ignoreThumbs: true);
            Assert.Equal(sent, world.MdbList.Sent.SingleOrDefault());
        }

        // Nor does the next sync send one
        Assert.Empty(await SyncAsync(world));
        Assert.Empty(await SyncAsync(world));
        world.Library.SetRating("a", "10");
        await world.SavedAsync("a", only: SyncKind.Ratings, ignoreThumbs: true);
        Assert.Empty(await SyncAsync(world));
        Assert.Equal("10", world.Library.Items["a"].Rating);
    }

    [Fact]
    public async Task AThumbDoesNotHideWhatMdbListHas()
    {
        // From a title added since the last sync, or one the library refused
        foreach (var refused in new[] { false, true })
        {
            var world = new SyncCoreWorld();
            world.Library.Add("b", "heat");
            world.MdbList.Change("heat", SyncKind.Watched, W1);
            if (refused)
            {
                world.Library.Add("a");
                await SyncAsync(world);
                world.Library.Refuse.Add("a");
            }

            Change(world, "matrix", SyncKind.Ratings, "8");
            await SyncAsync(world);
            await SyncAsync(world);
            world.Library.Refuse.Clear();
            if (!refused)
            {
                world.Library.Add("a");
            }

            world.Library.SetRating("a", "10");
            await world.SavedAsync("a", only: SyncKind.Ratings, ignoreThumbs: true);
            Assert.Empty(await SyncAsync(world));
            Assert.Equal("8", world.Library.Items["a"].Rating);
        }
    }

    [Fact]
    public async Task ARatingFromAnOlderVersionIsClearedWithThumbsIgnored()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a");
        world.MdbList.Change("matrix", SyncKind.Ratings, "7");
        await world.RememberAsync(SyncKind.Ratings, "movie:tmdb:603", "7");
        world.Time = world.Time.AddMinutes(67);
        await world.SavedAsync("a", only: SyncKind.Ratings, ignoreThumbs: true);
        Assert.Equal(["unrate matrix"], world.MdbList.Sent);
    }

    [Theory]
    [InlineData("10", "8", "8")] // a thumb, not sent for the other copy either
    [InlineData("9", "9", "5")] // nor is a rating sent again, over a later one
    public async Task ARatingTheServerGaveAllCopiesIsSentOnce(string rating, string sent, string after)
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", rating: "8");
        world.Library.Add("b", rating: "8");
        await SyncAsync(world);
        await SyncAsync(world);
        world.Library.SetRating("a", rating);
        world.Library.SetRating("b", rating);
        await world.SavedAsync("a", only: SyncKind.Ratings, ignoreThumbs: true);
        Assert.Equal(sent, world.MdbList.Rating("matrix"));
        Change(world, "matrix", SyncKind.Ratings, after);
        Assert.Empty(await SyncAsync(world));
        Assert.Equal(after, world.MdbList.Rating("matrix"));
    }

    // --- plays stopped partway

    [Fact]
    public async Task ATitleBeingPlayedAgainIsLeftAloneAlsoAfterAnUpdate()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        world.MdbList.Change("matrix", SyncKind.Watched, W1);
        await world.RememberAsync(SyncKind.Watched, "movie:tmdb:603", W1);
        world.Library.PlayPartway("a");
        Assert.Empty(await SyncAsync(world));
        Assert.Null(world.Library.Items["a"].Watched);
        Assert.Empty(await SyncAsync(world));
        Assert.Null(world.Library.Items["a"].Watched);
    }

    [Fact]
    public async Task ATitlePlayedPartwayButNeverWatchedHereGetsMdbListsWatch()
    {
        var world = new SyncCoreWorld();
        var item = world.Library.Add("a");
        world.Library.PlayPartway("a");
        await SyncAsync(world);
        Change(world, "matrix", SyncKind.Watched, W1);
        Assert.Empty(await SyncAsync(world));
        Assert.NotNull(item.Watched);
    }

    [Fact]
    public async Task APlayStoppedPartwayIsNotAnUnwatch()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        await SyncAsync(world);
        await SyncAsync(world);
        world.Library.PlayPartway("a");
        await world.SavedAsync("a", certain: false, SyncKind.Ratings);
        Assert.Empty(await SyncAsync(world));
        Assert.Equal(W1, world.MdbList.Watched("matrix"));

        // Then unwatched by the user
        world.Library.SetWatched("a", null);
        await world.SavedAsync("a", only: SyncKind.Watched);
        Assert.Equal(["unwatch matrix"], world.MdbList.Sent);
        Assert.Empty(await SyncAsync(world));
    }

    [Fact]
    public async Task ATitleBeingPlayedAgainIsLeftAloneUntilWatchedSince()
    {
        var world = new SyncCoreWorld();
        var item = world.Library.Add("a", watched: W1);
        await SyncAsync(world);
        world.Library.PlayPartway("a");
        await SyncAsync(world);
        await SyncAsync(world);
        Assert.Null(item.Watched);
        world.Time = world.Time.AddMinutes(67);
        var now = world.Now;
        world.MdbList.Change("matrix", SyncKind.Watched, now);
        await SyncAsync(world);
        Assert.Equal(now, item.Watched);
        Assert.Empty(await SyncAsync(world));
    }

    [Fact]
    public async Task ANewCopyPlayedPartwayClearsNothing()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1, rating: "8");
        await SyncAsync(world);
        world.Library.Delete("a");
        world.Library.Add("b");
        world.Library.PlayPartway("b");
        await world.SavedAsync("b", certain: false, SyncKind.Ratings);
        Assert.DoesNotContain(world.MdbList.Sent, sent => sent.StartsWith("un", StringComparison.Ordinal));
        Assert.Empty(await SyncAsync(world));
        Assert.Equal((W1, "8"), (world.MdbList.Watched("matrix"), world.MdbList.Rating("matrix")));
    }

    // --- episodes in one file

    [Theory]
    [InlineData("s1e1", "s1e2")]
    [InlineData("s1e2", "s1e1")]
    public async Task AnEpisodeWatchedAgainKeepsItsWatchWhenItsFilesOtherOneIsUnwatched(string first, string second)
    {
        var world = new SyncCoreWorld();
        world.Library.Add("s1e1", "s1e1", W1, file: "both");
        world.Library.Add("s1e2", "s1e2", W1, file: "both");
        await SyncAsync(world);
        Change(world, first, SyncKind.Watched, null);
        world.MdbList.Change(second, SyncKind.Watched, W3);
        for (var i = 0; i < 3; i++)
        {
            Assert.Empty(await SyncAsync(world));
        }

        Assert.Equal(W3, world.Library.Items["s1e1"].Watched);
        Assert.Equal((null, W3), (world.MdbList.Watched(first), world.MdbList.Watched(second)));
    }

    [Fact]
    public async Task ARewatchOfAFileIsSentForBothEpisodesAlsoAfterAFailure()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("s1e1", "s1e1", W1, file: "both");
        world.Library.Add("s1e2", "s1e2", W1, file: "both");
        await SyncAsync(world);
        world.Library.SetWatched("s1e1", W2);
        Change(world, "s1e1", SyncKind.Watched, W3);
        world.MdbList.Fails = _ => true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(world));
        world.MdbList.Fails = null;
        Assert.Equal(["watch s1e2"], await SyncAsync(world));
        Assert.Empty(await SyncAsync(world));
        Assert.Equal((W3, W2), (world.MdbList.Watched("s1e1"), world.MdbList.Watched("s1e2")));
    }

    [Theory]
    [InlineData(nameof(SyncKind.Ratings), "8", "9")]
    [InlineData(nameof(SyncKind.Ratings), "8", null)]
    [InlineData(nameof(SyncKind.Watched), W1, W3)]
    [InlineData(nameof(SyncKind.Watched), W1, null)]
    public async Task AChangeSentLiveIsNotUndoneByAnotherCopyTheOlderVersionKnewNothingOf(string kindName, string before, string? after)
    {
        var kind = Enum.Parse<SyncKind>(kindName);
        foreach (var other in new[] { before, null })
        {
            var world = new SyncCoreWorld();
            var (a, b) = (world.Library.Add("a"), world.Library.Add("b"));
            (a[kind], b[kind]) = (after, other);
            world.MdbList.Change("matrix", kind, before);
            await world.RememberAsync(kind, "movie:tmdb:603", before);
            world.Time = world.Time.AddMinutes(67);
            await world.SavedAsync("a", only: kind);
            Assert.Single(world.MdbList.Sent);
            Assert.Empty(await SyncAsync(world));
            Assert.Equal((after, after, after), (a[kind], b[kind], world.MdbList.Values[("matrix", kind)]));
        }
    }

    [Fact]
    public async Task ACorrectedEpisodeIsSentWithoutTheOldOnesIds()
    {
        var world = new SyncCoreWorld();
        var item = world.Library.Add("a", "s1e1");
        item.EpisodeIds = new() { ["tmdb"] = "62085", ["tvdb"] = "349232" };
        item.Rating = "8";
        await SyncAsync(world);
        item.EpisodeIds = new() { ["tvdb"] = "4639459" };
        item.Rating = "4";
        await world.SavedAsync("a", only: SyncKind.Ratings);
        Assert.Equal(("8", "4"), (world.MdbList.Rating("s1e1"), world.MdbList.Rating("s5e9")));
    }

    [Fact]
    public async Task ARewatchAnHourLaterIsSent()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", watched: W1);
        await SyncAsync(world);
        world.Library.SetWatched("a", "2026-11-01T21:00:20");
        Assert.Equal(["watch matrix"], await SyncAsync(world));
    }

    [Fact]
    public async Task ARatingGivenToANewCopyIsSentAlsoIfADeletedOneHadIt()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("a", rating: "8");
        await SyncAsync(world);
        world.Library.Delete("a");
        world.Library.Add("b", "heat");
        Change(world, "matrix", SyncKind.Ratings, "3");
        await SyncAsync(world);
        world.Library.Add("c", rating: "8");
        await world.SavedAsync("c", only: SyncKind.Ratings);
        Assert.Equal("8", world.MdbList.Rating("matrix"));
    }

    [Theory]
    [InlineData("s1e1", "s1e2", nameof(SyncKind.Watched), W3)]
    [InlineData("s1e2", "s1e1", nameof(SyncKind.Watched), W3)]
    [InlineData("s1e1", "s1e2", nameof(SyncKind.Ratings), "9")]
    [InlineData("s1e2", "s1e1", nameof(SyncKind.Ratings), "9")]
    public async Task AChangeOnMdbListToOneEpisodeOfAFileIsNotSentForTheOther(string changed, string other, string kindName, string value)
    {
        var kind = Enum.Parse<SyncKind>(kindName);
        var world = new SyncCoreWorld();
        world.Library.Add("s1e1", "s1e1", file: "both");
        world.Library.Add("s1e2", "s1e2", file: "both");
        await SyncAsync(world);
        Change(world, changed, kind, value);
        Assert.Empty(await SyncAsync(world));
        Assert.Empty(await SyncAsync(world));
        Assert.All(world.Library.Items.Values, item => Assert.Equal(value, item[kind]));
        Assert.Null(world.MdbList.Values.GetValueOrDefault((other, kind)));
    }

    [Theory]
    [InlineData(W2, "watch s1e1,watch s1e2")]
    [InlineData(null, "unwatch s1e1,unwatch s1e2")]
    public async Task AChangeToAFileIsSentForBothEpisodes(string? value, string sent)
    {
        var world = new SyncCoreWorld();
        world.Library.Add("s1e1", "s1e1", W1, file: "both");
        world.Library.Add("s1e2", "s1e2", W1, file: "both");
        await SyncAsync(world);
        world.MdbList.Sent.Clear();
        world.Library.SetWatched("s1e1", value);
        await world.SavedAsync("s1e1", only: SyncKind.Watched);
        Assert.Equal(sent, string.Join(',', world.MdbList.Sent));
        Assert.Empty(await SyncAsync(world));
    }

    [Fact]
    public async Task AFileWhoseEpisodesHaveNoIdsIsUnwatchedWithTheLastOne()
    {
        var world = new SyncCoreWorld();
        world.Library.Add("s1e1", "s1e1", W1, file: "both");
        world.Library.Add("s1e2", "s1e2", W1, file: "both");
        await SyncAsync(world);
        Change(world, "s1e1", SyncKind.Watched, null);
        await SyncAsync(world);
        Assert.Equal(W1, world.Library.Items["s1e1"].Watched);
        Change(world, "s1e2", SyncKind.Watched, null);
        Assert.Empty(await SyncAsync(world));
        Assert.Null(world.Library.Items["s1e1"].Watched);
    }

    [Fact]
    public void TitlesWithContradictingIdsStayApart()
    {
        SyncTitle Movie(string copy, Dictionary<string, string> ids) => new() { Type = "movie", Ids = ids, Copies = [new LibraryCopy { Id = copy }] };
        var titles = TitleRules.GroupTitles(
        [
            Movie("0", new() { ["imdb"] = "tt1", ["tmdb"] = "1" }),
            Movie("1", new() { ["imdb"] = "tt1", ["tmdb"] = "2" }),
            Movie("2", new() { ["tmdb"] = "2" }),
            Movie("3", new() { ["imdb"] = "tt3", ["tvdb"] = "3" }),
            Movie("4", new() { ["imdb"] = "tt3", ["tvdb"] = "4" }),
        ]);
        Assert.Equal(["0", "1,2", "3,4"], titles.Select(title => string.Join(',', title.Copies.Select(copy => copy.Id))));
    }

    // --- random edits

    // Every pair of a title's id sets shares one: copies that don't can't be
    // known to be the same title
    private static readonly Dictionary<string, string[]> _ids = new()
    {
        ["matrix"] = ["""{"tmdb": 603}""", """{"imdb": "tt0133093", "tmdb": 603}"""],
        ["heat"] = ["""{"tmdb": 949}""", """{"imdb": "tt0113277", "tmdb": 949}"""],
        ["s1e1"] = ["""{"tmdb": 1396}""", """{"tmdb": 1396, "tvdb": 81189}"""],
        ["s1e2"] = ["""{"tmdb": 1396}""", """{"tmdb": 1396, "tvdb": 81189}"""],
    };

    // With the second of the above
    private static readonly Dictionary<string, string> _episodeIds = new()
    {
        ["s1e1"] = """{"tmdb": 62085, "tvdb": 349232}""",
        ["s1e2"] = """{"tvdb": 349235}""",
    };

    [Fact]
    public Task RandomEditsOnBothSidesAgreeInTheEnd() => TellAsync(StoryAsync);

    /// <summary>As with the plugin on two servers, or one there and the add-on in Kodi.</summary>
    [Fact]
    public Task TwoLibrariesWithOneAccountAgreeInTheEnd() => TellAsync(TwoLibrariesStoryAsync);

    private static async Task TellAsync(Func<int, Task<string?>> tellAsync)
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("SYNC_STORIES"), out var stories) ? stories : 1000;
        var failures = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, count), async (seed, _) =>
        {
            if (await tellAsync(seed) is { } failure)
            {
                failures.Add(failure);
            }
        });
        Assert.True(failures.IsEmpty, $"{failures.Count} stories failed, the shortest: {failures.MinBy(failure => failure.Length)}");
    }

    private static string TitleOf(SyncCoreWorld.LibraryItem item) => item.Episode is { } episode ? "s1e" + episode : item.Ids["tmdb"] == "603" ? "matrix" : "heat";

    private static void SetIds(SyncCoreWorld.LibraryItem item, int which)
    {
        var title = TitleOf(item);
        item.Ids = SyncCoreWorld.FakeLibrary.Ids(JsonNode.Parse(_ids[title][which]));
        if (which == 1 && _episodeIds.TryGetValue(title, out var ids))
        {
            item.EpisodeIds = SyncCoreWorld.FakeLibrary.Ids(JsonNode.Parse(ids));
        }
    }

    // Now and then MDBList is down, or the library fails partway
    private static async Task<bool> RunAsync(SyncCoreWorld world, Random rng)
    {
        world.MdbList.Fails = rng.Next(4) == 0 ? _ => rng.Next(2) == 0 : null;
        world.Library.Broken.Clear();
        if (rng.Next(6) == 0)
        {
            world.Library.Broken.Add(world.Library.Items.Keys.ElementAt(rng.Next(world.Library.Items.Count)));
        }

        var done = false;
        try
        {
            await world.RunAsync();
            done = true;
        }
        catch (InvalidOperationException)
        {
        }

        world.MdbList.Fails = null;
        world.Library.Broken.Clear();
        return done;
    }

    private static async Task<string?> TwoLibrariesStoryAsync(int seed)
    {
        var rng = new Random(seed);
        var world = new SyncCoreWorld();
        SyncCoreWorld[] worlds = [world, new SyncCoreWorld(world)];
        var log = new List<string> { "seed " + seed };
        string State() => string.Join('\n', worlds.Select(library => library.State()));
        void Wait(int minutes) => Array.ForEach(worlds, library => library.Time = library.Time.AddMinutes(minutes));

        // The first sync reads the full list, which has no removals
        foreach (var library in worlds)
        {
            foreach (var title in _ids.Keys)
            {
                library.Library.Add(title, title);
            }

            Wait(67);
            await library.RunAsync();
        }

        for (var i = rng.Next(5, 31); i > 0; i--)
        {
            Wait(rng.Next(2, 120));
            var which = rng.Next(2);
            var library = worlds[which];
            var title = _ids.Keys.ElementAt(rng.Next(_ids.Count));
            var kind = rng.Next(2) == 0 ? SyncKind.Watched : SyncKind.Ratings;
            var value = rng.Next(2) == 0 ? null : kind == SyncKind.Watched ? world.Now : rng.Next(1, 11).ToString(CultureInfo.InvariantCulture);
            string[] actions = ["live", "live", "live", "unsent", "library", "mdblist", "sync", "sync", "sync", "sync"];
            var action = actions[rng.Next(actions.Length)];
            if (action == "sync")
            {
                await RunAsync(library, rng);
            }
            else if (action == "mdblist")
            {
                world.MdbList.Change(title, kind, value);
            }
            else if (action != "library" || value is not null)
            {
                library.Library.Items[title][kind] = value;
                if (action != "library")
                {
                    await library.SavedAsync(title, only: kind, send: action == "live");
                }
            }

            log.Add($"{world.Now} library {which} {action} {title} {kind} {value}\n{State()}");
        }

        async Task SyncAllAsync()
        {
            for (var i = 0; i < 6; i++)
            {
                Wait(67);
                await worlds[i % 2].RunAsync();
            }
        }

        await SyncAllAsync();
        var settled = State();
        world.MdbList.Sent.Clear();
        await SyncAllAsync();
        var reason = world.MdbList.Sent.Count > 0 ? string.Join(", ", world.MdbList.Sent) + " sent once settled"
            : State() != settled ? "changed once settled"
            : worlds.Any(library => library.Library.Items.Any(item => Enum.GetValues<SyncKind>()
                .Any(kind => item.Value[kind] != world.MdbList.Values.GetValueOrDefault((item.Key, kind))))) ? "not the same everywhere"
            : null;
        return reason is null ? null : $"{reason}\n{string.Join('\n', log)}\n{State()}";
    }

    private static async Task<string?> StoryAsync(int seed)
    {
        var rng = new Random(seed);
        var world = new SyncCoreWorld();
        var log = new List<string> { "seed " + seed };
        var story = new Story();
        world.Library.Shared = seed % 3 == 0;
        world.Library.Add("i0");
        world.Library.Add("i1", "heat");
        world.Library.Add("i2", "s1e1", file: seed % 2 == 0 ? "both" : null);
        world.Library.Add("i3", "s1e2", file: seed % 2 == 0 ? "both" : null);
        for (var i = rng.Next(5, 31); i > 0; i--)
        {
            world.Time = world.Time.AddMinutes(67);
            log.Add(await EditAsync(world, rng, story) + "\n" + world.State());
        }

        for (var i = 0; i < 3; i++)
        {
            story.Sync(world.Time.AddMinutes(67), true);
            await SyncAsync(world);
        }

        if ((await SyncAsync(world)).Count > 0)
        {
            return $"{string.Join(", ", world.MdbList.Sent)} sent once settled\n{string.Join('\n', log)}\n{world.State()}";
        }

        foreach (var (name, item) in world.Library.Items)
        {
            foreach (var kind in Enum.GetValues<SyncKind>())
            {
                // A file has nothing only if none of its episodes do. It keeps what
                // one had for as long as another has something.
                var titles = item[kind] is null ? [TitleOf(item)] : world.Library.Together(name).Select(other => TitleOf(world.Library.Items[other])).Distinct().ToList();
                if (item[kind] is null && titles[0] == "s1e2" && world.Library.ClearedAlong.Contains((name, kind)))
                {
                    continue; // cleared with a copy of the file's other episode
                }

                if (!titles.Exists(title => Agree(world, story, item, title, kind))
                    && !(titles.Count > 1 && titles.Exists(title => world.MdbList.Values.GetValueOrDefault((title, kind)) is not null)))
                {
                    return $"{name} {kind}: {item[kind]} but {world.MdbList.Values.GetValueOrDefault((TitleOf(item), kind))} on MDBList\n{string.Join('\n', log)}\n{world.State()}";
                }
            }
        }

        return null;
    }

    private static bool Agree(SyncCoreWorld world, Story story, SyncCoreWorld.LibraryItem item, string title, SyncKind kind)
    {
        var there = world.MdbList.Values.GetValueOrDefault((title, kind));
        return item[kind] == there

            // Cleared while the plugin wasn't running
            || (item[kind] is null && story.Cleared.Contains((title, kind)))

            // Removed on MDBList, but the next sync read the full list: another
            // copy's earlier watch can have been sent since
            || (story.Missed.Contains((title, kind)) && (there is null || (kind == SyncKind.Watched && string.CompareOrdinal(item.Watched, there) > 0)))

            // Given to a new copy while the plugin wasn't running, but the same as
            // a deleted one had: the server can have restored that
            || (there is null && story.Deleted.Contains((title, kind, item[kind])))

            // Keeps the date of a later play stopped partway
            || (there is not null && item[kind] is { } date && world.Library.PartwayDates.Contains(date))

            // Being played again
            || (kind == SyncKind.Watched && item.Watched is null && item.Resumed is not null && string.CompareOrdinal(item.Resumed, there) > 0);
    }

    private static async Task<string> EditAsync(SyncCoreWorld world, Random rng, Story story)
    {
        string[] actions = ["library", "live", "live", "unsent", "mdblist", "mdblist", "add", "delete", "ids", "play", "sync", "sync", "days"];
        var action = actions[rng.Next(actions.Length)];
        var names = world.Library.Items.Keys.ToList();
        var name = names[rng.Next(names.Count)];
        var title = _ids.Keys.ElementAt(rng.Next(_ids.Count));
        var kind = rng.Next(2) == 0 ? SyncKind.Watched : SyncKind.Ratings;
        var value = rng.Next(2) == 0 ? null : kind == SyncKind.Watched ? world.Now : rng.Next(1, 11).ToString(CultureInfo.InvariantCulture);
        switch (action)
        {
            case "library" or "live" or "unsent":
                if (kind == SyncKind.Watched)
                {
                    world.Library.SetWatched(name, value);
                }
                else
                {
                    world.Library.SetRating(name, value);
                }

                if (action != "library")
                {
                    await world.SavedAsync(name, only: kind, send: action == "live");
                    if (value is null)
                    {
                        story.Removed.UnionWith(world.Library.InFile(name).Select(other => (TitleOf(world.Library.Items[other]), kind)));
                    }
                }
                else if (value is null)
                {
                    story.Cleared.UnionWith(world.Library.InFile(name).Select(other => (TitleOf(world.Library.Items[other]), kind)));
                }

                break;
            case "mdblist" when value != world.MdbList.Values.GetValueOrDefault((title, kind)):
                world.MdbList.Change(title, kind, value);
                if (value is null)
                {
                    story.Removed.Add((title, kind));
                }

                break;
            case "add":
                SetIds(world.Library.Add("i" + world.Time.Ticks, title), rng.Next(2));
                break;
            case "delete" when names.Count > world.Library.InFile(name).Count:
                foreach (var episode in world.Library.InFile(name))
                {
                    var had = world.Library.Items[episode];
                    story.Deleted.Add((TitleOf(had), SyncKind.Ratings, had.Rating));
                    world.Library.Delete(episode);
                }

                break;
            case "ids":
                SetIds(world.Library.Items[name], 1);
                break;
            case "play":
                world.Library.PlayPartway(name);
                break;
            case "sync":
                story.Sync(world.Time, await RunAsync(world, rng));
                break;
            case "days" when rng.Next(5) == 0:
                world.Time = world.Time.AddDays(40);
                break;
        }

        return $"{world.Now[5..]} {action} {name} {title} {kind} {value}";
    }

    /// <summary>What the sync isn't meant to bring back together.</summary>
    private sealed class Story
    {
        private DateTime _syncedAt;

        public HashSet<(string Title, SyncKind Kind)> Cleared { get; } = [];

        public HashSet<(string Title, SyncKind Kind)> Removed { get; } = [];

        public HashSet<(string Title, SyncKind Kind)> Missed { get; } = [];

        public HashSet<(string Title, SyncKind Kind, string? Value)> Deleted { get; } = [];

        // The first sync, and one after more than 30 days, read the full list,
        // which has no removals
        public void Sync(DateTime time, bool done)
        {
            if (time - _syncedAt > TimeSpan.FromDays(30))
            {
                Missed.UnionWith(Removed);
            }

            if (done)
            {
                Removed.Clear();
                _syncedAt = time;
            }
        }
    }
}
