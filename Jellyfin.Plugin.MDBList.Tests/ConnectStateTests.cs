using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Api;
using Jellyfin.Plugin.MDBList.Sync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using MdbListSync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// The old account's sync state never carries over to the next one, even if
/// the state file couldn't be accessed when disconnecting.
/// </summary>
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

    private bool IsLinked()
    {
        return Plugin.Instance!.Configuration.Users.Any(u => u.JellyfinUserId == _userId);
    }

    private OAuthService Service()
    {
        var http = new HttpFactoryStub();
        return new OAuthService(http, new MDBListApiClient(http), SyncStateStore.ForFile(FilePath), NullLogger<OAuthService>.Instance);
    }

    private sealed class HttpFactoryStub : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HandlerStub());
    }

    private sealed class HandlerStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"a\",\"refresh_token\":\"r\",\"expires_in\":3600}"),
            });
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
