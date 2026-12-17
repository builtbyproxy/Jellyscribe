using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using LetterboxdSync.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace LetterboxdSync.Tests;

/// <summary>
/// How the scheduled Letterboxd sync behaves when Letterboxd blocks it, and with films it can
/// never sync. Pacing is switched off so each run takes milliseconds.
/// </summary>
[Collection("Plugin")]
public class SyncReliabilityTests : IDisposable
{

    private readonly string _tempDir;
    private readonly IUserManager _userManager = Substitute.For<IUserManager>();
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly IUserDataManager _userDataManager = Substitute.For<IUserDataManager>();
    private readonly LetterboxdSyncRunner _runner;

    public SyncReliabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "lbs-reliab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var paths = Substitute.For<IApplicationPaths>();
        paths.PluginConfigurationsPath.Returns(_tempDir);
        paths.LogDirectoryPath.Returns(_tempDir);
        paths.DataPath.Returns(_tempDir);
        paths.CachePath.Returns(_tempDir);
        var xml = Substitute.For<IXmlSerializer>();
        xml.DeserializeFromFile(typeof(PluginConfiguration), Arg.Any<string>())
            .Returns(_ => new PluginConfiguration());
        new Plugin(paths, xml);

        SyncHistory.DataPathOverride = Path.Combine(_tempDir, "sync-history.jsonl");
        RatingPushStore.DataPathOverride = Path.Combine(_tempDir, "rating-pushes.jsonl");
        RatingPushStore.ResetForTesting();
        SyncHistory.ResetForTesting();
        AuthBreaker.DataPathOverride = Path.Combine(_tempDir, "auth-breaker.json");
        AuthBreaker.ResetForTesting();
        LetterboxdSyncRunner.FilmPause = _ => Task.CompletedTask;

        _runner = new LetterboxdSyncRunner(NullLoggerFactory.Instance, _libraryManager, _userManager, _userDataManager);
    }

    public void Dispose()
    {
        LetterboxdSyncRunner.FilmPause = LetterboxdSyncRunner.DefaultFilmPause;
        LetterboxdServiceFactory.OverrideForTesting = null;
        SyncHistory.DataPathOverride = null;
        RatingPushStore.DataPathOverride = null;
        RatingPushStore.ResetForTesting();
        SyncHistory.ResetForTesting();
        AuthBreaker.DataPathOverride = null;
        AuthBreaker.ResetForTesting();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private static User MakeUser() => new("demo-user", "test-provider-id", "test-reset-id");

    private static Movie MakeMovie(int? tmdbId, string name)
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = name };
        if (tmdbId is int id)
            movie.SetProviderId(MetadataProvider.Tmdb, id.ToString());
        return movie;
    }

    private void Setup(User user, params Movie[] movies)
    {
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = user.Id.ToString("N"),
            LetterboxdUsername = "demo-cinephile",
            LetterboxdPassword = "secret",
            Enabled = true,
        });
        _userManager.GetUsers().Returns(new[] { user });
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(movies.Cast<BaseItem>().ToList());
        foreach (var movie in movies)
            _userDataManager.GetUserData(user, movie).Returns(
                new UserItemData { Key = movie.Id.ToString("N"), Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1) });
    }

    private static ILetterboxdService Service()
    {
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(ci => new FilmResult("film-" + ci.Arg<int>(), "LID" + ci.Arg<int>(), null));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);
        return service;
    }

    private Task<bool> RunAsync(User user)
        => _runner.TryRunForUserAsync(user.Id.ToString("N"), "scheduled", new Progress<double>(), CancellationToken.None);

    // ----- In-run block breaker -----

    [Fact]
    public async Task CloudflareBlocksEveryFilm_StopsAfterAFewAndRecordsOnePause()
    {
        var user = MakeUser();
        var movies = Enumerable.Range(1, 8).Select(i => MakeMovie(1000 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .ThrowsAsync(new LetterboxdBlockedException("TMDb lookup returned 403 after retries. Cloudflare is blocking."));

        await RunAsync(user);

        await service.Received(LetterboxdSyncRunner.MaxConsecutiveBlocks).LookupFilmByTmdbIdAsync(Arg.Any<int>());
        var events = SyncHistory.GetRecent(50, "demo-user");
        Assert.Equal(LetterboxdSyncRunner.MaxConsecutiveBlocks, events.Count(e => e.Status == SyncStatus.Failed));
        var pause = Assert.Single(events, e => e.Status == SyncStatus.Skipped);
        Assert.Contains("paused", pause.FilmTitle, StringComparison.Ordinal);
        Assert.Contains("5 films", pause.Error, StringComparison.Ordinal);
        // Every film tried failed, so the run is an outage and none of it counts against the films.
        Assert.All(events.Where(e => e.Status == SyncStatus.Failed), e => Assert.True(e.Outage));
    }

    [Fact]
    public async Task SessionExpiresMidRun_PausesAfterAFewInsteadOfFailingEveryFilm()
    {
        // The first films sync, then the API session expires and cannot be renewed: every later
        // request would be refused, so the runner stops after a few instead of failing the rest.
        var user = MakeUser();
        var movies = Enumerable.Range(1, 8).Select(i => MakeMovie(2000 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        var checks = 0;
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
            ++checks <= 2
                ? Task.FromResult(new DiaryInfo(null, false))
                : Task.FromException<DiaryInfo>(new LetterboxdSessionExpiredException()));

        await RunAsync(user);

        var events = SyncHistory.GetRecent(50, "demo-user");
        Assert.Equal(2, events.Count(e => e.Status == SyncStatus.Success));
        Assert.Equal(LetterboxdSyncRunner.MaxConsecutiveBlocks, events.Count(e => e.Status == SyncStatus.Failed));
        var pause = Assert.Single(events, e => e.Status == SyncStatus.Skipped);
        Assert.Contains($"{8 - 2 - LetterboxdSyncRunner.MaxConsecutiveBlocks} films", pause.Error, StringComparison.Ordinal);
        Assert.Contains("sign-in that expired", pause.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebsiteSessionExpiresMidRun_PausesLikeTheApiPath()
    {
        // The website sign-in path: the first films log, then a fresh sign-in no longer stops the
        // 401s on the diary write (issue #188). Same outcome as the API path above: three failures,
        // then a pause, and the films after those wait for the next run.
        var user = MakeUser();
        var movies = Enumerable.Range(1, 8).Select(i => MakeMovie(2100 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        var writes = 0;
        service.MarkAsWatchedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .Returns(call => ++writes <= 2
                ? Task.CompletedTask
                : Task.FromException(new LetterboxdSessionExpiredException(
                    $"Letterboxd returned 401 for {call.ArgAt<string>(0)} after re-authentication. Session may be permanently invalid.")));

        await RunAsync(user);

        Assert.Equal(2 + LetterboxdSyncRunner.MaxConsecutiveBlocks, writes);
        var events = SyncHistory.GetRecent(50, "demo-user");
        Assert.Equal(2, events.Count(e => e.Status == SyncStatus.Success));
        Assert.Equal(LetterboxdSyncRunner.MaxConsecutiveBlocks, events.Count(e => e.Status == SyncStatus.Failed));
        var pause = Assert.Single(events, e => e.Status == SyncStatus.Skipped);
        Assert.Contains($"{8 - 2 - LetterboxdSyncRunner.MaxConsecutiveBlocks} films", pause.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WritesBlockedAfterDiaryChecksAnswer_StillPause()
    {
        // The diary check answers but every write is refused (a 403 on the website's diary POST):
        // the check answering must not reset the count, or the breaker never trips.
        var user = MakeUser();
        var movies = Enumerable.Range(1, 6).Select(i => MakeMovie(2200 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        service.MarkAsWatchedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new LetterboxdBlockedException("Letterboxd returned 403 for film. Likely anti-bot."));

        await RunAsync(user);

        await service.Received(LetterboxdSyncRunner.MaxConsecutiveBlocks).MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>(), Arg.Any<CancellationToken>());
        Assert.Single(SyncHistory.GetRecent(50, "demo-user"), e => e.Status == SyncStatus.Skipped);
    }

    [Fact]
    public async Task DuplicatesBetweenRefusedWrites_DoNotResetTheCount()
    {
        // Films already on the diary need no write, so skipping one says nothing about whether the
        // session still works: refused writes on either side of it still count as in a row.
        var user = MakeUser();
        var movies = Enumerable.Range(1, 8).Select(i => MakeMovie(2300 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        var checks = 0;
        var watched = LetterboxdSyncRunner.ViewingDateFor(DateTime.UtcNow.AddHours(-1));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
            ++checks % 2 == 0
                ? new DiaryInfo(watched, false)
                : new DiaryInfo(null, false));
        service.MarkAsWatchedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new LetterboxdSessionExpiredException(
                "Letterboxd returned 401 for film after re-authentication. Session may be permanently invalid."));

        await RunAsync(user);

        await service.Received(LetterboxdSyncRunner.MaxConsecutiveBlocks).MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>(), Arg.Any<CancellationToken>());
        Assert.Single(SyncHistory.GetRecent(50, "demo-user"), e => e.Status == SyncStatus.Skipped && e.FilmTitle.Contains("paused"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, true)]
    // A 429 reaches the runner only when its Retry-After is longer than the client waits.
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task OnlyBlocksTripTheBreaker(HttpStatusCode status, bool stops)
    {
        var user = MakeUser();
        var movies = Enumerable.Range(1, 6).Select(i => MakeMovie(2000 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .ThrowsAsync(new HttpRequestException("Response status code does not indicate success", null, status));

        await RunAsync(user);

        await service.Received(stops ? LetterboxdSyncRunner.MaxConsecutiveBlocks : movies.Length)
            .GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ABlockBetweenSuccesses_DoesNotStopTheRun()
    {
        var user = MakeUser();
        var movies = Enumerable.Range(1, 7).Select(i => MakeMovie(3000 + i, "Film " + i)).ToArray();
        Setup(user, movies);
        var service = Service();
        var calls = 0;
        // Block, block, answer, block, block, answer, block: never three in a row.
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(_ =>
            ++calls % 3 == 0
                ? Task.FromResult(new DiaryInfo(null, false))
                : Task.FromException<DiaryInfo>(new DiaryCheckFailedException("Cloudflare challenge", blocked: true)));

        await RunAsync(user);

        Assert.Equal(movies.Length, calls);
    }

    // ----- Films with no TMDb id -----

    [Fact]
    public async Task FilmsWithoutATmdbId_AreRecordedOnce_NotOnEveryRun()
    {
        var user = MakeUser();
        // More of them than the per-film compaction cap, across a restart (which compacts).
        var homeMovies = Enumerable.Range(1, SyncHistory.MaxPrunableEventsPerFilm + 3)
            .Select(i => MakeMovie(null, "Home Movie " + i)).ToArray();
        Setup(user, homeMovies.Append(MakeMovie(4001, "Arrival")).ToArray());
        Service();

        await RunAsync(user);
        await RunAsync(user);
        SyncHistory.ResetForTesting();
        await RunAsync(user);

        var skips = SyncHistory.GetRecent(100, "demo-user").Where(e => e.Error == SyncHistory.NoTmdbIdError).ToList();
        Assert.Equal(homeMovies.Length, skips.Count);
        Assert.Equal(homeMovies.Select(m => m.Name).OrderBy(t => t), skips.Select(e => e.FilmTitle).OrderBy(t => t));
    }
}
