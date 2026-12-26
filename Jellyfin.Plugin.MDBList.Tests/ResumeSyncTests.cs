using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Api.Models;
using Jellyfin.Plugin.MDBList.Configuration;
using Jellyfin.Plugin.MDBList.Library;
using Jellyfin.Plugin.MDBList.Sync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// Resume points pulled from MDBList: which positions are set, and when it's
/// asked for them.
/// </summary>
[Collection("Plugin")]
public sealed class ResumeSyncTests : IDisposable
{
    private const string Movie = """{"type":"movie","progress":"40.00","paused_at":"2026-12-10T12:00:00Z","movie":{"ids":{"tmdb":603}},"episode":null,"show":null}""";
    private const string Episode = """{"type":"episode","progress":40,"paused_at":"2026-12-10T12:00:00.123456Z","movie":null,"episode":{"season":1,"number":2,"ids":{"tmdb":null,"tvdb":7}},"show":{"ids":{"tmdb":1399}}}""";
    private static readonly DateTime PausedAt = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long RunTime = TimeSpan.FromMinutes(100).Ticks;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-resume-" + Guid.NewGuid().ToString("N"));
    private readonly User _user = new("test-user", "a", "b");
    private readonly TestMovie _item = new() { Id = Guid.NewGuid(), Name = "A", ProviderIds = new() { ["Tmdb"] = "603" }, RunTimeTicks = RunTime };
    private readonly UserItemData _data = new() { Key = "a" };
    private readonly FakeJellyfinEnv _env;
    private readonly UserSyncConfig _config;
    private readonly HttpStub _http = new();
    private readonly SyncStateStore _store;
    private readonly OAuthService _oauth;
    private readonly ResumeSync _resume;
    private readonly SyncOrchestrator _orchestrator;

    public ResumeSyncTests()
    {
        MDBListApiClient.ForgetLimits();
        Directory.CreateDirectory(_directory);
        var paths = DispatchProxy.Create<IApplicationPaths, ConnectStateTests.PathsStub>();
        ((ConnectStateTests.PathsStub)(object)paths).Directory = _directory;
        _ = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, ConnectStateTests.SerializerStub>());
        _config = new UserSyncConfig { JellyfinUserId = _user.Id, AccessToken = "a", WatchedEnabled = false, RatingsEnabled = false, CollectionEnabled = false };
        Plugin.Instance!.Configuration.Users.Add(_config);

        _env = new FakeJellyfinEnv(_user, _item.Id, null, _item);
        _env.SetInstanceUserData(_item, _data);
        var library = CallbackProxy<ILibraryManager>.Create((method, args) => method.Name == "GetItemList"
            ? new List<BaseItem>(((InternalItemsQuery)args![0]!).IncludeItemTypes[0] == BaseItemKind.Movie ? [_item] : [])
            : _env.LibraryManager.RetrieveItem((Guid)args![0]!));
        var tasks = CallbackProxy<ITaskManager>.Create((_, _) => Array.Empty<IScheduledTaskWorker>());

        var client = new MDBListApiClient(_http);
        _store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        _oauth = new OAuthService(_http, client, _store, NullLogger<OAuthService>.Instance);
        _resume = new ResumeSync(client, library, _env.UserDataManager, NullLogger<ResumeSync>.Instance);
        _orchestrator = new SyncOrchestrator(
            _env.UserManager, library, _env.UserDataManager, tasks, _oauth, client, _store,
            new TwoWaySync(_store, client, library, _env.UserDataManager, NullLogger<TwoWaySync>.Instance), null!, _resume, NullLogger<SyncOrchestrator>.Instance);
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        _oauth.Dispose();
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task APause_SetsOnlyThePositionAndDate()
    {
        (_data.LastPlayedDate, _data.PlayCount, _data.Rating) = (PausedAt.AddHours(-1), 2, 8);

        Assert.Equal(1, await PullAsync(Movie, MovieRecord()));

        Assert.Same(_data, _env.LastSavedUserData);
        Assert.Equal(RunTime * 4 / 10, _data.PlaybackPositionTicks);
        Assert.Equal((false, 2, 8d, PausedAt), (_data.Played, _data.PlayCount, _data.Rating, _data.LastPlayedDate));
    }

    [Fact]
    public async Task AnItemWithoutUserData_GetsThePosition()
    {
        _env.SetInstanceUserData(_item, null!);
        Assert.Equal(1, await PullAsync(Movie, MovieRecord()));
        Assert.Equal(RunTime * 4 / 10, _env.LastSavedUserData!.PlaybackPositionTicks);
    }

    [Theory]
    [InlineData("watched here")]
    [InlineData("played here since")]
    [InlineData("this server's own pause")]
    [InlineData("a short video")]
    [InlineData("unknown length")]
    [InlineData("only sampled")]
    [InlineData("no pause time")]
    [InlineData("another title")]
    public async Task APause_IsLeftAlone_When(string reason)
    {
        var (json, position) = (Movie, 0L);
        switch (reason)
        {
            case "watched here": _data.Played = true; break;
            case "played here since": _data.LastPlayedDate = PausedAt.AddMinutes(1); break;
            case "this server's own pause": position = _data.PlaybackPositionTicks = RunTime * 405 / 1000; break;
            case "a short video": _item.RunTimeTicks = TimeSpan.FromMinutes(4).Ticks; break;
            case "unknown length": _item.RunTimeTicks = null; break;
            case "only sampled": json = Movie.Replace("40.00", "4.90"); break;
            case "no pause time": json = Movie.Replace("\"2026-12-10T12:00:00Z\"", "null"); break;
            case "another title": json = Movie.Replace("603", "604"); break;
        }

        Assert.Equal(0, await PullAsync(json, MovieRecord()));
        Assert.Null(_env.LastSavedUserData);
        Assert.Equal(position, _data.PlaybackPositionTicks);
    }

    [Fact]
    public async Task AnEpisode_IsFoundByItsShowAndNumbers()
    {
        Assert.Equal(1, await PullAsync(Episode, EpisodeRecord(2)));
        Assert.Equal(0, await PullAsync(Episode, EpisodeRecord(3)));
    }

    [Fact]
    public async Task AFileWithSeveralEpisodes_IsLeftAlone()
    {
        Assert.Equal(0, await PullAsync(Episode, EpisodeRecord(1), EpisodeRecord(2)));
    }

    [Fact]
    public async Task AnItemThatCannotBeSaved_KeepsItsPosition()
    {
        _env.ThrowOnSave = new InvalidOperationException("duplicate key");
        Assert.Equal(0, await PullAsync(Movie, MovieRecord()));
        Assert.Equal(0, _data.PlaybackPositionTicks);
        Assert.Null(_data.LastPlayedDate);
    }

    [Fact]
    public async Task TheCheck_AsksOnlyWhenOnAndSomethingChanged()
    {
        await _store.SetFullSyncAtAsync(_user.Id, DateTime.UtcNow, CancellationToken.None);
        _http.Playback = $"[{Movie}]";
        Assert.False(await CheckAsync());
        Assert.Equal(0, _http.Asked);

        // Just turned on: also what was paused before
        _config.ResumePointsEnabled = true;
        Assert.True(await CheckAsync());
        Assert.Equal((1, RunTime * 4 / 10), (_http.Asked, _data.PlaybackPositionTicks));

        Assert.False(await CheckAsync());
        _http.PausedAt = "2026-12-11T00:00:00Z";
        Assert.True(await CheckAsync());
        Assert.False(await CheckAsync());
        Assert.Equal(2, _http.Asked);
    }

    [Theory]
    [InlineData("oops")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task WhenMdblistFails_TheSyncCompletes_AndTheNextCheckTriesAgain(string answer)
    {
        (_config.ResumePointsEnabled, _http.Playback) = (true, answer);
        Assert.Equal(SyncRunOutcome.Completed, await _orchestrator.RunAsync(_user.Id, allowRemovals: true, TimeSpan.Zero, CancellationToken.None));
        await CheckAsync();
        _http.Playback = $"[{Movie}]";
        await CheckAsync();
        Assert.Equal((3, RunTime * 4 / 10), (_http.Asked, _data.PlaybackPositionTicks));
    }

    private async Task<int?> PullAsync(string json, params SnapshotItem[] records)
    {
        _http.Playback = $"[{json}]";
        var snapshot = new LibrarySnapshot();
        records.ToList().ForEach(snapshot.Add);
        return await _resume.PullAsync(_user, "a", snapshot, CancellationToken.None);
    }

    private Task<bool> CheckAsync() => _orchestrator.CheckAllActivityAsync(CancellationToken.None);

    private SnapshotItem MovieRecord() => new() { Type = "movie", ItemId = _item.Id, Ids = new MediaIds { Tmdb = 603 } };

    private SnapshotItem EpisodeRecord(int number) => new() { Type = "episode", ItemId = _item.Id, Ids = new MediaIds { Tmdb = 1399 }, Season = 1, EpisodeNumber = number };

    private sealed class HttpStub : HttpMessageHandler, IHttpClientFactory
    {
        public string Playback { get; set; } = "[]";

        public string PausedAt { get; set; } = "2026-12-10T12:00:00Z";

        public int Asked { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var playback = request.RequestUri!.AbsolutePath == "/sync/playback";
            Asked += playback ? 1 : 0;
            var body = playback ? Playback : $$"""{"server_time":"2026-12-12T00:00:00Z","paused_at":"{{PausedAt}}"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
