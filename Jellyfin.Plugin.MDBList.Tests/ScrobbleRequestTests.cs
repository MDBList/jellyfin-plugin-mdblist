using System.Collections.Generic;
using System.Text.Json;
using Jellyfin.Plugin.MDBList.Events;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.MDBList.Tests;

/// <summary>
/// The /v2/scrobble/* request body: it names the player on every call, and a
/// play to completion reports 100% -- the only way a v2 stop records a play
/// when Jellyfin has already reset the position to 0.
/// </summary>
public class ScrobbleRequestTests
{
    private static Movie TheMatrix() => new()
    {
        Name = "The Matrix",
        RunTimeTicks = 60L * 60 * 10_000_000,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "603", ["Imdb"] = "tt0133093" },
    };

    [Fact]
    public void Movie_IsNotScrobbledByTvdbId()
    {
        var movie = TheMatrix();
        movie.ProviderIds["Tvdb"] = "169";
        Assert.Null(PlaybackScrobbleService.BuildScrobbleRequest(movie, 0, playedToCompletion: false)!.Movie!.Ids!.Tvdb);

        movie.ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "169" };
        Assert.Null(PlaybackScrobbleService.BuildScrobbleRequest(movie, 0, playedToCompletion: false));
    }

    [Fact]
    public void Request_NamesThePlayer()
    {
        var request = PlaybackScrobbleService.BuildScrobbleRequest(TheMatrix(), 30L * 60 * 10_000_000, playedToCompletion: false);

        Assert.NotNull(request);
        Assert.Equal("Jellyfin (MDBList plugin)", request!.AppName);
        Assert.Equal(50.0, request.Progress);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
        Assert.Equal("Jellyfin (MDBList plugin)", json.RootElement.GetProperty("app_name").GetString());
    }

    [Fact]
    public void PlayedToCompletion_ReportsFullProgress_EvenAtPositionZero()
    {
        var request = PlaybackScrobbleService.BuildScrobbleRequest(TheMatrix(), 0, playedToCompletion: true);

        Assert.NotNull(request);
        Assert.Equal(100.0, request!.Progress);
    }
}
