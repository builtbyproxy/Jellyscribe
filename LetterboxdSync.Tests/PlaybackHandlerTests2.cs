using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using LetterboxdSync;
using LetterboxdSync.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace LetterboxdSync.Tests;

/// <summary>
/// Drives PlaybackHandler.HandlePlaybackStoppedAsync directly (it's internal so tests
/// can skip the event-raise machinery on ISessionManager). The real-time playback
/// path is the most user-visible sync code; the early-exit branches especially are
/// where we've historically had bugs (TMDb-less items, non-movie items, partial plays).
/// </summary>
[Collection("Plugin")]
public class PlaybackHandlerEarlyExitTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ISessionManager _sessionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILibraryManager _libraryManager = Substitute.For<ILibraryManager>();
    private readonly PlaybackHandler _handler;

    public PlaybackHandlerEarlyExitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "lbs-pb-" + Guid.NewGuid().ToString("N"));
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

        _sessionManager = Substitute.For<ISessionManager>();
        _userDataManager = Substitute.For<IUserDataManager>();
        _handler = new PlaybackHandler(_sessionManager, _userDataManager, _libraryManager,
            new LoggerFactory().CreateLogger<PlaybackHandler>());
    }

    public void Dispose()
    {
        LetterboxdServiceFactory.OverrideForTesting = null;
        SyncHistory.DataPathOverride = null;
        RatingPushStore.DataPathOverride = null;
        RatingPushStore.ResetForTesting();
        SyncHistory.ResetForTesting();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private static (User User, string IdHex) MakeUser(string name)
    {
        var u = new User(name, "test-provider-id", "test-reset-id");
        return (u, u.Id.ToString("N"));
    }

    private static Movie MakeMovie(int? tmdbId = 1233413, string name = "Sinners")
    {
        var movie = new Movie { Name = name };
        if (tmdbId.HasValue)
            movie.SetProviderId(MetadataProvider.Tmdb, tmdbId.Value.ToString());
        return movie;
    }

    private void AddAccount(string userId, bool enabled = true)
    {
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-user",
            LetterboxdPassword = "secret",
            Enabled = enabled
        });
    }

    [Fact]
    public async Task NullItem_NoSyncAttempted()
    {
        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs { Item = null });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task NonMovieItem_NoSyncAttempted()
    {
        var (user, _) = MakeUser("lachlan");
        // Episodes shouldn't trigger sync; only movies are in scope.
        var episode = new Episode { Name = "S01E01" };

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = episode,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task NotPlayedToCompletion_NoSyncAttempted()
    {
        var (user, _) = MakeUser("lachlan");
        var movie = MakeMovie();

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = false,  // 50% played, didn't finish
            Users = new List<User> { user }
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task NoUsers_NoSyncAttempted()
    {
        var movie = MakeMovie();

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User>()
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task UserWithoutAccount_NoSyncForThatUser()
    {
        var (user, _) = MakeUser("lachlan");  // no account configured for this user
        var movie = MakeMovie();

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task DisabledAccount_NoSync()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId, enabled: false);
        var movie = MakeMovie();

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task MovieWithoutTmdbId_SkippedWithWarning_NoFactoryCall()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie(tmdbId: null);  // no TMDb id

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        { factoryHit = true; return Task.FromResult(Substitute.For<ILetterboxdService>()); };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.False(factoryHit);
    }

    [Fact]
    public async Task AuthFails_RecordsFailedSyncEvent()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();

        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
            throw new Exception("auth failed");

        // Handler swallows the exception (no throw escapes the event handler) and
        // records the failure so the dashboard and the catch-up queue can see it.
        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        var recorded = SyncHistory.GetRecent(count: 10, username: "lachlan");
        var failed = Assert.Single(recorded);
        Assert.Equal(SyncStatus.Failed, failed.Status);
        Assert.Equal(1233413, failed.TmdbId);
        Assert.Equal("playback", failed.Source);
        Assert.Contains("auth failed", failed.Error);
    }

    [Fact]
    public async Task DuplicateOnSameDay_RecordsSkipNotSync()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        // Diary already has an entry for today -> IsDuplicate returns true.
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(DateTime.Now.Date, true));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        // Duplicate path returns before MarkAsWatchedAsync, so it's never called...
        await service.DidNotReceive().MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>());

        // ...but the skip itself is recorded, so BuildSyncQueue can still see this film was
        // attempted (a silently-dropped duplicate would look identical to "never tried").
        var recorded = SyncHistory.GetRecent(count: 10, username: "lachlan");
        var skipEvent = Assert.Single(recorded);
        Assert.Equal(SyncStatus.Skipped, skipEvent.Status);
        Assert.Equal(1233413, skipEvent.TmdbId);
    }

    [Fact]
    public async Task FreshWatch_CallsMarkAsWatched()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        // No existing diary entry.
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        await service.Received(1).MarkAsWatchedAsync(
            "sinners-2025", "KQMM", Arg.Any<DateTime?>(), Arg.Any<bool>(),
            "PROD-1", false /*not a rewatch*/, Arg.Any<double?>());
    }

    [Fact]
    public async Task FreshWatch_PassesRatingFromUserData()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();

        // userData has rating=8 (Jellyfin scale) → should map to LB 4.0
        _userDataManager.GetUserData(user, movie).Returns(new UserItemData
        {
            Key = "k",
            Played = true,
            Rating = 8.0
        });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        double? capturedRating = null;
        service.MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Do<double?>(r => capturedRating = r))
            .Returns(Task.CompletedTask);

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.Equal(4.0, capturedRating);
    }

    [Fact]
    public async Task FreshWatch_WithRating_RecordsThatRatingAsPushed()
    {
        // The entry carries the rating, which is also the member's film rating: a later change of
        // the Jellyfin rating must know which value the entry holds to follow it.
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();
        _userDataManager.GetUserData(user, movie).Returns(new UserItemData { Key = "k", Played = true, Rating = 8.0 });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.Equal(4.0, RatingPushStore.GetLastPushed(userId, "lb-user", 1233413));
    }

    [Fact]
    public async Task FreshWatch_WhoseWriteFails_RecordsNothingAsPushed()
    {
        var (user, userId) = MakeUser("lachlan");
        AddAccount(userId);
        var movie = MakeMovie();
        _userDataManager.GetUserData(user, movie).Returns(new UserItemData { Key = "k", Played = true, Rating = 8.0 });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        service.MarkAsWatchedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>())
            .Returns(Task.FromException(new Exception("Letterboxd 503")));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.Null(RatingPushStore.GetLastPushed(userId, "lb-user", 1233413));
    }

    // ----- Library exclusion (issue #124) -----

    [Fact]
    public async Task FilmInExcludedLibrary_SkipsOnlyTheExcludingAccount()
    {
        var animeLibraryId = Guid.Parse("0c5b2a1e9f3d4c7a8b6e5d4c3b2a1f0e");
        var (user, userId) = MakeUser("lachlan");
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-excludes",
            LetterboxdPassword = "secret",
            Enabled = true,
            ExcludedLibraryIds = { animeLibraryId.ToString("N") }
        });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-keeps",
            LetterboxdPassword = "secret",
            Enabled = true
        });
        var movie = MakeMovie(name: "Perfect Blue");
        _libraryManager.GetCollectionFolders(movie)
            .Returns(new List<Folder> { new CollectionFolder { Id = animeLibraryId } });

        var authedAs = new List<string>();
        LetterboxdServiceFactory.OverrideForTesting = (username, _, _, _, _) =>
        {
            authedAs.Add(username);
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        await _handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = movie,
            PlayedToCompletion = true,
            Users = new List<User> { user }
        });

        Assert.Equal(new[] { "lb-keeps" }, authedAs);
    }
}
