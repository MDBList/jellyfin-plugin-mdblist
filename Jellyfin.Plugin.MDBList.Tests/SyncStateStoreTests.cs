using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MDBList.Sync;
using MdbListSync;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// A state file that can't be read is never replaced by an empty state: that
/// would lose what was synced, and a pull would then bring back an unwatch or
/// un-rate not sent yet.
/// </summary>
public sealed class SyncStateStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-state-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "sync_state.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task UnreadableFile_FailsTheChange_AndIsNotWrittenOver()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var userId = Guid.NewGuid();
        var store = SyncStateStore.ForFile(FilePath);
        await store.SaveSyncStateAsync(userId, SyncCategory.Watched, new StateChanges { SyncedAt = "2026-11-17T00:00:00Z" }, CancellationToken.None);

        // Read as empty, the next change would be saved over what was synced
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try
        {
            // A fresh store, as after a restart: it loads the file first
            await Assert.ThrowsAnyAsync<Exception>(() => SyncStateStore.ForFile(FilePath).SaveSyncStateAsync(Guid.NewGuid(), SyncCategory.Ratings, new StateChanges { SyncedAt = "2026-11-18T00:00:00Z" }, CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal("2026-11-17T00:00:00Z", (await SyncStateStore.ForFile(FilePath).GetSyncStateAsync(userId, SyncCategory.Watched, CancellationToken.None)).SyncedAt);
    }

    [Fact]
    public async Task CorruptFile_IsKeptAside_AndSyncStartsOver()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "{\"Users\": {");

        var store = SyncStateStore.ForFile(FilePath);
        Assert.Null((await store.GetSyncStateAsync(Guid.NewGuid(), SyncCategory.Watched, CancellationToken.None)).SyncedAt);

        var aside = Assert.Single(Directory.GetFiles(_directory, "sync_state.json.corrupt-*"));
        Assert.Equal("{\"Users\": {", await File.ReadAllTextAsync(aside));
    }

    [Fact]
    public async Task MissingFile_StartsEmpty()
    {
        var known = await SyncStateStore.ForFile(FilePath).GetKnownItemsAsync(Guid.NewGuid(), SyncCategory.Watched, CancellationToken.None);

        Assert.Empty(known);
    }
}
