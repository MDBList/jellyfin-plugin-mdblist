using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Configuration;
using Jellyfin.Plugin.MDBList.Sync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using MdbListSync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// The old account's sync state never carries over to the next one, even if
/// the state file couldn't be accessed when disconnecting. A login is renewed
/// when it's about to expire, but never brings back a disconnected account.
/// </summary>
[Collection("Plugin")]
public sealed class ConnectStateTests : IDisposable
{
    private const string Cursor = "2026-11-17T00:00:00Z";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-connect-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();

    public ConnectStateTests()
    {
        Directory.CreateDirectory(_directory);
        var paths = DispatchProxy.Create<IApplicationPaths, PathsStub>();
        ((PathsStub)(object)paths).Directory = _directory;
        _ = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, SerializerStub>());
    }

    private bool _timeOut;
    private string _reply = Tokens("a", "r");
    private Func<Task>? _onRenewal;
    private int _renewals;

    private string FilePath => Path.Combine(_directory, "sync_state.json");

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Disconnect_WithAnInaccessibleFile_Succeeds_AndTheNextConnectClearsTheState()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await SeedAsync();
        Assert.Equal("authorized", await ConnectAsync());
        await SeedAsync();

        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try
        {
            using var service = Service();
            await service.DisconnectAsync(_userId, CancellationToken.None);
        }
        finally
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.False(IsLinked());
        Assert.Equal(Cursor, await CursorAsync(_userId));

        Assert.Equal("authorized", await ConnectAsync());
        Assert.True(IsLinked());
        Assert.Null(await CursorAsync(_userId));
        Assert.Equal(Cursor, await CursorAsync(_otherUserId));
    }

    [Fact]
    public async Task Connect_WithAnInaccessibleFile_LeavesTheUserDisconnected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await SeedAsync();
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try
        {
            Assert.Equal("error", await ConnectAsync());
        }
        finally
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.False(IsLinked());
    }

    [Fact]
    public async Task StateSavedByTheOldAccountsSyncAfterConnecting_IsCleared()
    {
        Assert.Equal("authorized", await ConnectAsync());
        await SeedAsync();
        var linkId = Plugin.Instance!.Configuration.Users.Single(u => u.JellyfinUserId == _userId).LinkId;
        Assert.NotEmpty(linkId);

        using (var store = SyncStateStore.ForFile(FilePath))
        {
            await store.ResetIfOtherLinkAsync(_userId, linkId, CancellationToken.None);

            // Connected before links had an id
            await store.ResetIfOtherLinkAsync(_otherUserId, string.Empty, CancellationToken.None);
        }

        Assert.Null(await CursorAsync(_userId));
        Assert.Equal(Cursor, await CursorAsync(_otherUserId));

        // Its own is kept
        await SeedAsync();
        using (var store = SyncStateStore.ForFile(FilePath))
        {
            await store.ResetIfOtherLinkAsync(_userId, linkId, CancellationToken.None);
        }

        Assert.Equal(Cursor, await CursorAsync(_userId));
    }

    [Fact]
    public async Task RequestsThatTimeOut_FailAsOthersDo()
    {
        Assert.Equal("authorized", await ConnectAsync());
        Plugin.Instance!.Configuration.Users.Single(u => u.JellyfinUserId == _userId).ExpiresAt = 1;
        _timeOut = true;

        // Another user's sync goes on
        using var service = Service();
        await service.EnsureValidTokenAsync(_userId, CancellationToken.None);
        Assert.Equal("pending", await ConnectAsync());

        await service.DisconnectAsync(_userId, CancellationToken.None);
        Assert.False(IsLinked());
    }

    [Fact]
    public async Task ALoginAboutToExpire_IsRenewed()
    {
        await ConnectAsync();
        using var service = Service();
        Assert.Equal("a", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal(0, _renewals);

        var link = Link;
        (link.ExpiresAt, _reply) = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 200, Tokens("a2", "r2"));
        var linkId = link.LinkId;
        Assert.Equal("a2", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal("a2", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));

        // Still the same account, so its sync state is kept
        Assert.Equal(("r2", linkId, 1), (Link.RefreshToken, Link.LinkId, _renewals));
        Assert.True(Link.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3000);
    }

    [Theory]
    [InlineData("""{"error":"invalid_grant"}""")]
    [InlineData("<html>")]
    public async Task ALoginThatCannotBeRenewed_IsKeptAndTriedAgain(string reply)
    {
        await ConnectAsync();
        (Link.ExpiresAt, _reply) = (1, reply);
        using var service = Service();
        Assert.Equal("a", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal("r", Link.RefreshToken);

        _reply = Tokens("a2", "r2");
        Assert.Equal("a2", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
    }

    [Fact]
    public async Task DisconnectedWhileItsLoginIsRenewed_StaysDisconnected()
    {
        await ConnectAsync();
        Link.ExpiresAt = 1;
        using var service = Service();
        _onRenewal = () => service.DisconnectAsync(_userId, CancellationToken.None);

        Assert.Empty(await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.False(IsLinked());
        Assert.Equal(1, _renewals);
    }

    [Fact]
    public async Task AnotherAccountLinkedWhileALoginIsRenewed_IsKept()
    {
        await ConnectAsync();
        Link.ExpiresAt = 1;
        using var service = Service();
        _onRenewal = async () =>
        {
            await service.DisconnectAsync(_userId, CancellationToken.None);
            _reply = Tokens("other", "other-r");
            await service.PollTokenAsync(_userId, "device", CancellationToken.None);
            _reply = Tokens("a2", "r2");
        };

        Assert.Equal("other", await service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal("other-r", Link.RefreshToken);
    }

    // Fresh stores throughout, as after a restart: they read the file first
    private async Task SeedAsync()
    {
        using var store = SyncStateStore.ForFile(FilePath);
        await store.SaveSyncStateAsync(_userId, SyncCategory.Watched, new StateChanges { SyncedAt = Cursor }, CancellationToken.None);
        await store.SaveSyncStateAsync(_otherUserId, SyncCategory.Watched, new StateChanges { SyncedAt = Cursor }, CancellationToken.None);
    }

    private async Task<string?> CursorAsync(Guid userId)
    {
        using var store = SyncStateStore.ForFile(FilePath);
        return (await store.GetSyncStateAsync(userId, SyncCategory.Watched, CancellationToken.None)).SyncedAt;
    }

    private async Task<string> ConnectAsync()
    {
        using var service = Service();
        return (await service.PollTokenAsync(_userId, "device", CancellationToken.None)).Status;
    }

    private UserSyncConfig Link => Plugin.Instance!.Configuration.Users.Single(u => u.JellyfinUserId == _userId);

    private static string Tokens(string access, string refresh) => $$"""{"access_token":"{{access}}","refresh_token":"{{refresh}}","expires_in":3600}""";

    private bool IsLinked()
    {
        return Plugin.Instance!.Configuration.Users.Any(u => u.JellyfinUserId == _userId);
    }

    private OAuthService Service()
    {
        var http = new HttpFactoryStub(this);
        return new OAuthService(http, new MDBListApiClient(http), SyncStateStore.ForFile(FilePath), NullLogger<OAuthService>.Instance);
    }

    private sealed class HttpFactoryStub(ConnectStateTests test) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HandlerStub(test));
    }

    private sealed class HandlerStub(ConnectStateTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (test._timeOut)
            {
                throw new TaskCanceledException("timed out", new TimeoutException());
            }

            if ((await request.Content!.ReadAsStringAsync(cancellationToken)).Contains("grant_type=refresh_token", StringComparison.Ordinal))
            {
                test._renewals++;
                await (test._onRenewal?.Invoke() ?? Task.CompletedTask);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(test._reply) };
        }
    }

    public class PathsStub : DispatchProxy
    {
        public string Directory { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod!.ReturnType == typeof(string) ? Directory : null;
        }
    }

    public class SerializerStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // No saved configuration yet: the plugin starts from defaults
            return targetMethod!.Name.StartsWith("Deserialize", StringComparison.Ordinal) ? throw new FileNotFoundException() : null;
        }
    }
}
