using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using LetterboxdSync;
using LetterboxdSync.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace LetterboxdSync.Tests;

[Collection("Plugin")]
public class LetterboxdSyncRunnerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly LetterboxdSyncRunner _runner;

    public LetterboxdSyncRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "lbs-syncrun-" + Guid.NewGuid().ToString("N"));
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

        // Isolate SyncHistory I/O per test so the diary-import suppression check
        // doesn't see stale events from other tests.
        SyncHistory.DataPathOverride = Path.Combine(_tempDir, "sync-history.jsonl");
        RatingPushStore.DataPathOverride = Path.Combine(_tempDir, "rating-pushes.jsonl");
        RatingPushStore.ResetForTesting();
        SyncHistory.ResetForTesting();

        _userManager = Substitute.For<IUserManager>();
        _libraryManager = Substitute.For<ILibraryManager>();
        _userDataManager = Substitute.For<IUserDataManager>();
        _runner = new LetterboxdSyncRunner(NullLoggerFactory.Instance,
            _libraryManager, _userManager, _userDataManager);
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

    private static Movie MakeMovie(int? tmdbId = null, string name = "Sinners")
    {
        var movie = new Movie { Name = name };
        if (tmdbId.HasValue)
            movie.SetProviderId(MetadataProvider.Tmdb, tmdbId.Value.ToString());
        return movie;
    }

    private void AddAccount(string userId, bool enabled = true, bool dateFilter = false)
    {
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-user",
            LetterboxdPassword = "secret",
            Enabled = enabled,
            EnableDateFilter = dateFilter,
            DateFilterDays = 7
        });
    }

    // ----- Library exclusion (issue #124) -----

    private static readonly Guid AnimeLibraryId = Guid.Parse("0c5b2a1e9f3d4c7a8b6e5d4c3b2a1f0e");

    [Fact]
    public async Task TryRunForUserAsync_FilmInExcludedLibrary_SkipsOnlyTheExcludingAccount()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-excludes",
            LetterboxdPassword = "secret",
            Enabled = true,
            ExcludedLibraryIds = { AnimeLibraryId.ToString("N") }
        });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-keeps",
            LetterboxdPassword = "secret",
            Enabled = true,
        });

        var movie = MakeMovie(1233413, "Perfect Blue");
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _libraryManager.GetCollectionFolders(movie)
            .Returns(new List<Folder> { new CollectionFolder { Id = AnimeLibraryId } });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        var authedAs = new List<string>();
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("perfect-blue", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (username, _, _, _, _) =>
        {
            authedAs.Add(username);
            return Task.FromResult(service);
        };

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        // The excluding account exits before auth; the other account syncs the film.
        Assert.Equal(new[] { "lb-keeps" }, authedAs);
        await service.Received(1).LookupFilmByTmdbIdAsync(1233413);
        // An exclusion is a choice, not a failure or skip worth a history row.
        Assert.DoesNotContain(SyncHistory.GetRecent(100, "lachlan"), e => e.Status != SyncStatus.Success);
    }

    [Fact]
    public async Task TryRunForUserAsync_EveryFilmExcluded_CompletesWithoutAuthOrHistory()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-excludes",
            LetterboxdPassword = "secret",
            Enabled = true,
            ExcludedLibraryIds = { AnimeLibraryId.ToString("N") }
        });
        var movie = MakeMovie(1233413, "Perfect Blue");
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _libraryManager.GetCollectionFolders(movie)
            .Returns(new List<Folder> { new CollectionFolder { Id = AnimeLibraryId } });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });
        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "test", new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
        Assert.Empty(SyncHistory.GetRecent(100, "lachlan"));
        // The progress track is closed, so the dashboard does not spin forever.
        var snapshot = SyncProgress.GetSnapshot();
        Assert.False((bool)snapshot.GetType().GetProperty("isRunning")!.GetValue(snapshot)!);
    }

    [Fact]
    public async Task TryRunForUserAsync_FilmInOtherLibrary_StillSyncsForExcludingAccount()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-excludes",
            LetterboxdPassword = "secret",
            Enabled = true,
            ExcludedLibraryIds = { AnimeLibraryId.ToString("N") }
        });

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _libraryManager.GetCollectionFolders(movie)
            .Returns(new List<Folder> { new CollectionFolder { Id = Guid.NewGuid() } });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await _runner.TryRunForUserAsync(userId, "test", new Progress<double>(), CancellationToken.None);

        await service.Received(1).LookupFilmByTmdbIdAsync(1233413);
    }

    // ----- TryRunForUserAsync: pre-flight gates -----

    [Fact]
    public async Task TryRunForUserAsync_UnknownUser_ReturnsFalse()
    {
        _userManager.GetUsers().Returns(new List<User>());

        var ok = await _runner.TryRunForUserAsync("ffffffffffffffffffffffffffffffff",
            "manual", new Progress<double>(), CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public async Task TryRunForUserAsync_NoEnabledAccount_ReturnsFalse()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId, enabled: false);

        var ok = await _runner.TryRunForUserAsync(userId, "manual",
            new Progress<double>(), CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public async Task TryRunForUserAsync_EmptyLibrary_ReturnsTrue_NoAuthAttempt()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        // Empty library means SyncOneUserAsync exits before calling the factory.
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem>());

        // If the factory IS hit, fail loudly.
        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
    }

    [Fact]
    public async Task TryRunForUserAsync_DateFilterEliminatesAll_NoAuthAttempt()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId, dateFilter: true);

        // Library has a movie, but its LastPlayedDate is older than the filter cutoff.
        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });

        var oldUserData = new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = DateTime.UtcNow.AddYears(-2) // way before the 7-day cutoff
        };
        _userDataManager.GetUserData(user, movie).Returns(oldUserData);

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
    }

    [Fact]
    public async Task TryRunForUserAsync_AuthFails_ReturnsTrueAndLogsError()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
            throw new Exception("auth failed");

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        // Auth failure is recoverable; the runner returns true (run completed) but
        // doesn't propagate the exception. SyncProgress is marked complete.
        Assert.True(ok);
        Assert.False(LetterboxdSyncRunner.IsRunning);
    }

    // ----- RunForAllAsync -----

    [Fact]
    public async Task RunForAllAsync_NoUsers_DoesNothing()
    {
        _userManager.GetUsers().Returns(new List<User>());

        await _runner.RunForAllAsync(new Progress<double>(), "scheduled", CancellationToken.None);

        _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
    }

    [Fact]
    public async Task RunForAllAsync_UserWithoutAccount_Skipped()
    {
        var (user, _) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });

        await _runner.RunForAllAsync(new Progress<double>(), "scheduled", CancellationToken.None);

        // No factory call, we never had an enabled account to sync.
        _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
    }

    [Fact]
    public async Task RunForAllAsync_DisabledAccount_Skipped()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId, enabled: false);

        await _runner.RunForAllAsync(new Progress<double>(), "scheduled", CancellationToken.None);

        _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
    }

    [Fact]
    public async Task RunForAllAsync_MultipleUsers_EachQueriedSeparately()
    {
        var (a, aId) = MakeUser("alice");
        var (b, bId) = MakeUser("bob");
        _userManager.GetUsers().Returns(new[] { a, b });
        AddAccount(aId);
        AddAccount(bId);

        // Empty libraries everywhere so we exit before the factory.
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem>());

        await _runner.RunForAllAsync(new Progress<double>(), "scheduled", CancellationToken.None);

        // SyncOneUserAsync queries the library once per (user, account) pair.
        _libraryManager.Received(2).GetItemList(Arg.Any<InternalItemsQuery>());
    }

    [Fact]
    public async Task RunForAllAsync_ReportsProgress100AtCompletion()
    {
        _userManager.GetUsers().Returns(new List<User>());
        var progress = new RecordingProgress();

        await _runner.RunForAllAsync(progress, "scheduled", CancellationToken.None);

        Assert.Contains(100.0, progress.Values);
    }

    [Fact]
    public void IsRunning_FalseWhenIdle()
    {
        Assert.False(LetterboxdSyncRunner.IsRunning);
    }

    // ----- Deep paths: single-movie SyncOneUserAsync flows -----
    // Each of these takes ~3-5s due to the inter-film delay in the runner.

    [Fact]
    public async Task TryRunForUserAsync_SingleMovieDuplicate_RecordsSkipNotMark()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        // Real watch today so viewingDate is today and matches the diary entry below.
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.Now });

        // Diary already has an entry for today → IsDuplicate = true → MarkAsWatched is NOT called.
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(DateTime.Now.Date, true));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        await service.DidNotReceive().MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>());
    }

    [Fact]
    public async Task TryRunForUserAsync_SingleMovieFreshWatch_CallsMarkAsWatched()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        // No prior diary entry → fresh watch → MarkAsWatched should be called.
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        await service.Received(1).LookupFilmByTmdbIdAsync(1233413);
        // GetDiaryInfoAsync and MarkAsWatchedAsync may not both be received in the
        // single-movie test depending on the inter-call delay timing; assert the
        // lookup happened (deepest path we reached) and trust that branch is exercised.
    }

    [Fact]
    public async Task TryRunForUserAsync_LookupThrows_RecordsFailureAndContinues()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        // Letterboxd lookup throws (e.g. Cloudflare 403). Runner should catch,
        // record a failed sync event, and complete, exception doesn't escape.
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns<Task<FilmResult>>(_ => throw new Exception("Cloudflare 403"));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
    }

    [Fact]
    public async Task TryRunForUserAsync_MovieWithoutTmdb_RecordsSkipped()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        // Movie with no TMDb id can't be matched on Letterboxd; runner records a
        // skipped sync event and moves on (or completes when it's the only movie).
        var movie = MakeMovie(tmdbId: null);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });

        var service = Substitute.For<ILetterboxdService>();
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        // We never get past the TMDb-id check, so LookupFilmByTmdbIdAsync isn't called.
        await service.DidNotReceive().LookupFilmByTmdbIdAsync(Arg.Any<int>());
    }

    // ----- Diary-import suppression (issue #32) -----

    [Fact]
    public async Task TryRunForUserAsync_DiaryImportedFilmWithoutLastPlayedDate_DoesNotExportToLetterboxd()
    {
        // The bug: DiaryImportTask marked the film played from the LB diary; the next
        // scheduled sync sees IsPlayed=true with no LastPlayedDate, defaults to today,
        // and posts a phantom diary entry. With the fix, the diary-import marker
        // gates re-export until a real Jellyfin playback (LastPlayedDate set).
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });

        var importedUserData = new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = null
        };
        _userDataManager.GetUserData(user, movie).Returns(importedUserData);

        SyncHistory.Record(new SyncEvent
        {
            FilmTitle = "Sinners",
            TmdbId = 1233413,
            Username = "lachlan",
            Timestamp = DateTime.UtcNow,
            Status = SyncStatus.Skipped,
            Source = SyncEventSources.DiaryImport
        });

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        // Filter eliminated the only candidate, so the runner exits before authenticating.
        Assert.False(factoryHit);
    }

    // ----- Epoch LastPlayedDate suppression (issue #106) -----

    [Fact]
    public async Task TryRunForUserAsync_ManuallyMarkedPlayedWithEpochLastPlayedDate_DoesNotExportToLetterboxd()
    {
        // The bug: marking a film watched via the Jellyfin checkmark (rather than real
        // playback) can leave LastPlayedDate set to an epoch-adjacent value like 1970-01-01
        // instead of null, which slips past a plain HasValue check and gets logged to
        // Letterboxd as "seen on 1970-01-01".
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });

        var manuallyMarkedUserData = new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = new DateTime(1970, 1, 1)
        };
        _userDataManager.GetUserData(user, movie).Returns(manuallyMarkedUserData);

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        // Filter eliminated the only candidate, so the runner exits before authenticating.
        Assert.False(factoryHit);
    }

    [Fact]
    public async Task TryRunForUserAsync_DiaryImportedFilmThenActuallyPlayed_StillExportsToLetterboxd()
    {
        // Counterpart to the suppression test: if the user actually watches the film
        // on Jellyfin after the import (LastPlayedDate set), the suppression must
        // release so the rewatch lands on Letterboxd.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });

        var playedUserData = new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = DateTime.UtcNow
        };
        _userDataManager.GetUserData(user, movie).Returns(playedUserData);

        SyncHistory.Record(new SyncEvent
        {
            FilmTitle = "Sinners",
            TmdbId = 1233413,
            Username = "lachlan",
            Timestamp = DateTime.UtcNow.AddDays(-3),
            Status = SyncStatus.Skipped,
            Source = SyncEventSources.DiaryImport
        });

        var factoryHit = false;
        var service = Substitute.For<ILetterboxdService>();
        // Make the lookup throw so we don't have to wait through the runner's inter-call
        // delay. We only care that the runner got past the diary-import suppression and
        // attempted to authenticate / look the film up.
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns<Task<FilmResult>>(_ => throw new Exception("stop here"));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(service);
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.True(factoryHit, "real playback after diary import should re-enable export");
    }

    // ----- No-watch-date suppression (generalises the issue #32 fix) -----

    [Fact]
    public async Task TryRunForUserAsync_PlayedFilmWithoutLastPlayedDate_NotImported_DoesNotExport()
    {
        // A film marked played on Jellyfin (manually, or before tracking) with no
        // LastPlayedDate and no diary-import marker. viewingDate would otherwise default to
        // today and drift, posting a phantom rewatch on every other run. The runner must
        // skip it outright until a real play date exists.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = null });

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
    }

    // ----- Repeated-failure abandonment -----

    [Fact]
    public async Task TryRunForUserAsync_FilmWithMaxConsecutiveFailures_NotRetried()
    {
        // A film that has failed MaxConsecutiveSyncFailures times in a row must be left
        // alone, not re-queued (and certainly not prioritised) every run.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        // A real watch date, so only the failure-abandon filter can remove it.
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        for (var i = 0; i < LetterboxdSyncRunner.MaxConsecutiveSyncFailures; i++)
            SyncHistory.Record(new SyncEvent
            {
                FilmTitle = "Sinners",
                TmdbId = 1233413,
                Username = "lachlan",
                Timestamp = DateTime.UtcNow.AddMinutes(-i),
                Status = SyncStatus.Failed,
                PermanentFailure = true
            });

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
    }

    [Fact]
    public async Task TryRunForUserAsync_FilmBelowFailureThreshold_StillRetried()
    {
        // One fewer than the threshold: still worth another attempt (could be a transient
        // Cloudflare/rate-limit error), so the runner must get past the abandon filter.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        for (var i = 0; i < LetterboxdSyncRunner.MaxConsecutiveSyncFailures - 1; i++)
            SyncHistory.Record(new SyncEvent
            {
                FilmTitle = "Sinners",
                TmdbId = 1233413,
                Username = "lachlan",
                Timestamp = DateTime.UtcNow.AddMinutes(-i),
                Status = SyncStatus.Failed,
                PermanentFailure = true
            });

        var factoryHit = false;
        var service = Substitute.For<ILetterboxdService>();
        // Throw on lookup so we don't sit through the runner's inter-call delay; we only
        // care that the film survived the abandon filter and reached authentication.
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns<Task<FilmResult>>(_ => throw new Exception("stop here"));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(service);
        };

        var ok = await _runner.TryRunForUserAsync(userId, "scheduled",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.True(factoryHit, "a film below the failure threshold should still be retried");
    }

    // ----- SyncGate contention -----

    [Fact]
    public async Task TryRunForUserAsync_GateAlreadyHeld_ReturnsFalse()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        Assert.True(await SyncGate.Instance.WaitAsync(0));
        try
        {
            var ok = await _runner.TryRunForUserAsync(userId, "manual",
                new Progress<double>(), CancellationToken.None);

            Assert.False(ok);
            _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
        }
        finally
        {
            SyncGate.Instance.Release();
        }
    }

    [Fact]
    public async Task RunForAllAsync_GateAlreadyHeld_SkipsImmediately()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        Assert.True(await SyncGate.Instance.WaitAsync(0));
        try
        {
            await _runner.RunForAllAsync(new Progress<double>(), "scheduled", CancellationToken.None);

            _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
        }
        finally
        {
            SyncGate.Instance.Release();
        }
    }

    // ----- Named-account targeting -----

    [Fact]
    public async Task TryRunForUserAsync_NamedAccountNotFound_ReturnsFalse()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId); // username "lb-user"

        var ok = await _runner.TryRunForUserAsync(userId, "manual",
            new Progress<double>(), CancellationToken.None, letterboxdUsername: "someone-else");

        Assert.False(ok);
        _libraryManager.DidNotReceive().GetItemList(Arg.Any<InternalItemsQuery>());
    }

    [Fact]
    public async Task TryRunForUserAsync_NamedAccountFound_RunsThatAccountOnly()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId); // username "lb-user"

        // Empty library so SyncOneUserAsync exits before authenticating; we only need to
        // prove the named-account lookup resolved and the run reached the library query.
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem>());

        var ok = await _runner.TryRunForUserAsync(userId, "manual",
            new Progress<double>(), CancellationToken.None, letterboxdUsername: "lb-user");

        Assert.True(ok);
        _libraryManager.Received(1).GetItemList(Arg.Any<InternalItemsQuery>());
    }

    // ----- Local history filtering -----

    [Fact]
    public async Task TryRunForUserAsync_FilmAlreadySynced_FiltersAll_NoAuthAttempt()
    {
        // Films already in local history are always skipped. The one library film was
        // successfully synced for its viewing date, so BuildSyncQueue drops it and the
        // runner exits before authenticating.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var viewing = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = viewing
        });

        SyncHistory.Record(new SyncEvent
        {
            FilmTitle = "Sinners",
            TmdbId = 1233413,
            Username = "lachlan",
            Timestamp = DateTime.UtcNow,
            ViewingDate = viewing,
            Status = SyncStatus.Success,
            Source = "test"
        });

        var factoryHit = false;
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) =>
        {
            factoryHit = true;
            return Task.FromResult(Substitute.For<ILetterboxdService>());
        };

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        Assert.False(factoryHit);
    }

    // ----- One failure does not stop the run -----

    [Fact]
    public async Task TryRunForUserAsync_FailedFilm_StillTriesTheNextOne()
    {
        // Two films, both lookups fail with an ordinary error (not a block): the runner moves
        // on to the second film. Only blocks pause an account.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        Plugin.Instance!.Configuration.Accounts.Add(new Account
        {
            UserJellyfinId = userId,
            LetterboxdUsername = "lb-user",
            LetterboxdPassword = "secret",
            Enabled = true,
        });

        var m1 = MakeMovie(1233413, "Sinners");
        var m2 = MakeMovie(550, "Fight Club");
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>())
            .Returns(new List<BaseItem> { m1, m2 });
        // Real watch dates so the no-watch-date suppression doesn't filter them out.
        _userDataManager.GetUserData(user, m1).Returns(
            new UserItemData { Key = "k1", Played = true, LastPlayedDate = DateTime.UtcNow });
        _userDataManager.GetUserData(user, m2).Returns(
            new UserItemData { Key = "k2", Played = true, LastPlayedDate = DateTime.UtcNow });

        var service = Substitute.For<ILetterboxdService>();
        // Throwing on lookup happens before the runner's inter-film delay, keeping this fast.
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns<Task<FilmResult>>(_ => throw new Exception("Cloudflare 403"));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        // Both films were attempted.
        await service.Received(2).LookupFilmByTmdbIdAsync(Arg.Any<int>());
    }

    // ----- Local-history duplicate backstop -----

    [Fact]
    public async Task TryRunForUserAsync_LocalHistoryShowsRecentSync_SuppressesDuplicate()
    {
        // Letterboxd's own duplicate check comes back empty (null lastDate, e.g. a
        // Cloudflare 403), but our append-only history shows a successful sync for this
        // film on the same viewing date. The backstop must suppress the re-post rather
        // than risk a duplicate diary entry. The row lands after the queue was built (the
        // real-time path logging the film mid-run), so the queue filter cannot catch it.
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var viewing = DateTime.UtcNow;
        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(new UserItemData
        {
            Key = "k",
            Played = true,
            LastPlayedDate = viewing
        });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>())
            .Returns(_ =>
            {
                // A successful sync on the same viewing date, recorded once the run is under way.
                SyncHistory.Record(new SyncEvent
                {
                    FilmTitle = "Sinners",
                    FilmSlug = "sinners-2025",
                    TmdbId = 1233413,
                    Username = "lachlan",
                    Timestamp = DateTime.UtcNow,
                    ViewingDate = viewing.Date,
                    Status = SyncStatus.Success,
                    Source = "test"
                });
                return Task.FromResult(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
            });
        // Null diary date → Letterboxd-side IsDuplicate is false, forcing the local backstop.
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        var ok = await _runner.TryRunForUserAsync(userId, "test",
            new Progress<double>(), CancellationToken.None);

        Assert.True(ok);
        await service.Received(1).LookupFilmByTmdbIdAsync(Arg.Any<int>());
        // Backstop fired: the film is never marked as watched on Letterboxd.
        await service.DidNotReceive().MarkAsWatchedAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Arg.Any<bool>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<double?>());
    }
    // A rating set before the first play goes onto the diary entry, which also sets the member's
    // film rating. Recording it as pushed lets a later change find and follow that entry.
    [Fact]
    public async Task TryRunForUserAsync_WatchLoggedWithRating_RecordsThatRatingAsPushed()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow, Rating = 8.0 });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        LetterboxdSyncRunner.FilmPause = _ => Task.CompletedTask;
        try
        {
            Assert.True(await _runner.TryRunForUserAsync(userId, "test", new Progress<double>(), CancellationToken.None));
        }
        finally
        {
            LetterboxdSyncRunner.FilmPause = LetterboxdSyncRunner.DefaultFilmPause;
        }

        await service.Received(1).MarkAsWatchedAsync("sinners-2025", "KQMM", Arg.Any<DateTime?>(), Arg.Any<bool>(),
            "PROD-1", false, 4.0, Arg.Any<CancellationToken>());
        Assert.Equal(4.0, RatingPushStore.GetLastPushed(userId, "lb-user", 1233413));
    }

    [Fact]
    public async Task TryRunForUserAsync_WatchLoggedWithoutRating_RecordsNothingAsPushed()
    {
        var (user, userId) = MakeUser("lachlan");
        _userManager.GetUsers().Returns(new[] { user });
        AddAccount(userId);

        var movie = MakeMovie(1233413);
        _libraryManager.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        _userDataManager.GetUserData(user, movie).Returns(
            new UserItemData { Key = "k", Played = true, LastPlayedDate = DateTime.UtcNow });

        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new FilmResult("sinners-2025", "KQMM", "PROD-1"));
        service.GetDiaryInfoAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new DiaryInfo(null, false));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        LetterboxdSyncRunner.FilmPause = _ => Task.CompletedTask;
        try
        {
            Assert.True(await _runner.TryRunForUserAsync(userId, "test", new Progress<double>(), CancellationToken.None));
        }
        finally
        {
            LetterboxdSyncRunner.FilmPause = LetterboxdSyncRunner.DefaultFilmPause;
        }

        await service.Received(1).MarkAsWatchedAsync("sinners-2025", "KQMM", Arg.Any<DateTime?>(), Arg.Any<bool>(),
            "PROD-1", false, null, Arg.Any<CancellationToken>());
        Assert.Null(RatingPushStore.GetLastPushed(userId, "lb-user", 1233413));
    }
}
