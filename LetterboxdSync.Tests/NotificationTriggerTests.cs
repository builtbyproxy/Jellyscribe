using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using LetterboxdSync.Api;
using LetterboxdSync.Configuration;
using LetterboxdSync.Serializd;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace LetterboxdSync.Tests;

/// <summary>
/// The paused-login notification is raised inside <see cref="AuthBreaker.NotifyOpenedAsync"/>,
/// so every entry point that reports an opened breaker sends it without knowing about it.
/// </summary>
[Collection("Plugin")]
public class AuthBreakerNotificationTests : IDisposable
{
    private const string LbUser = "kostadamus";
    private readonly ControllerTestHarness _h = new();
    private readonly NotificationTestRig _rig;
    private readonly User _user = new("Zoë", "test-provider-id", "test-reset-id");
    private readonly string _userId;

    public AuthBreakerNotificationTests()
    {
        _rig = new NotificationTestRig(_h);
        _userId = _user.Id.ToString("N");
        _h.UserManager.GetUsers().Returns(new[] { _user });
        AuthBreaker.DataPathOverride = System.IO.Path.Combine(_h.TempDir, "auth-breaker.json");
        AuthBreaker.ResetForTesting();
    }

    public void Dispose()
    {
        AuthBreaker.UtcNow = () => DateTime.UtcNow;
        AuthBreaker.DataPathOverride = null;
        AuthBreaker.ResetForTesting();
        _rig.Dispose();
        _h.Dispose();
    }

    /// <summary>What every entry point does after a failed login.</summary>
    private async Task FailLogin(IActivityManager? activity = null)
    {
        if (AuthBreaker.RecordFailure(_userId, LbUser, "Letterboxd login error: REMOTE-BODY-FRAGMENT"))
            await AuthBreaker.NotifyOpenedAsync(activity, _user.Id, LbUser, NullLogger.Instance);
    }

    [Fact]
    public async Task BreakerOpening_SendsOneNotification_WithTheFailingSinceDate()
    {
        AuthBreaker.UtcNow = () => new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);

        await FailLogin();
        await FailLogin();
        Assert.Empty(_rig.Requests);
        await FailLogin();

        var sent = Assert.Single(_rig.Requests);
        Assert.Equal("Jellyscribe: Letterboxd sync paused", sent.Title);
        Assert.Equal("high", sent.Priority);
        Assert.Contains("Zoë", sent.Body);
        Assert.Contains(LbUser, sent.Body);
        Assert.Contains("2026-12-01 08:30 UTC", sent.Body);
        Assert.DoesNotContain("REMOTE-BODY-FRAGMENT", sent.Body);
    }

    [Fact]
    public async Task WhileOpen_NoFurtherNotification()
    {
        for (var i = 0; i < 13; i++) await FailLogin();

        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task PausedAgainAfterAReset_NotifiesAgain()
    {
        for (var i = 0; i < 3; i++) await FailLogin();
        AuthBreaker.Reset(_userId, LbUser);
        for (var i = 0; i < 3; i++) await FailLogin();

        Assert.Equal(2, _rig.Requests.Count);
    }

    [Fact]
    public async Task ActivityLogEntry_IsStillWritten_AlongsideTheNotification()
    {
        var activity = Substitute.For<IActivityManager>();

        for (var i = 0; i < 3; i++) await FailLogin(activity);

        await activity.Received(1).CreateAsync(Arg.Is<ActivityLog>(a =>
            a.Type == "JellyscribeAuthBreakerOpened" && a.Name.Contains(LbUser)));
        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task NoAddress_WritesTheActivityLog_AndSendsNothing()
    {
        _h.Config.NotificationUrl = null;
        var activity = Substitute.For<IActivityManager>();

        for (var i = 0; i < 3; i++) await FailLogin(activity);

        await activity.Received(1).CreateAsync(Arg.Any<ActivityLog>());
        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task NoSenderRegistered_NothingSentAndNothingThrown()
    {
        Notifications.Current = null;
        var activity = Substitute.For<IActivityManager>();

        for (var i = 0; i < 3; i++) await FailLogin(activity);

        Assert.True(AuthBreaker.IsOpen(_userId, LbUser));
        await activity.Received(1).CreateAsync(Arg.Any<ActivityLog>());
        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task NotificationServerDown_LeavesTheBreakerAndActivityLogAsTheyWouldBe()
    {
        _rig.Respond = (_, _) => throw new HttpRequestException("connection refused");
        var activity = Substitute.For<IActivityManager>();

        for (var i = 0; i < 3; i++) await FailLogin(activity);

        var state = AuthBreaker.GetState(_userId, LbUser);
        Assert.NotNull(state!.OpenedAtUtc);
        Assert.Equal(3, state.ConsecutiveFailures);
        await activity.Received(1).CreateAsync(Arg.Any<ActivityLog>());
    }
}

/// <summary>
/// A Serializd login that Serializd itself refuses notifies from inside the factory every sync
/// entry point signs in through, at most once a day per account.
/// </summary>
[Collection("Plugin")]
public class SerializdServiceFactoryTests : IDisposable
{
    private const string Email = "person@example.com";
    private readonly ControllerTestHarness _h = new();
    private readonly NotificationTestRig _rig;
    private readonly User _user = new("Zoë", "test-provider-id", "test-reset-id");
    private DateTime _now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    public SerializdServiceFactoryTests()
    {
        _rig = new NotificationTestRig(_h);
        NotificationLog.UtcNow = () => _now;
        _h.UserManager.GetUsers().Returns(new[] { _user });
        _h.Config.SerializdAccounts.Add(new SerializdAccount
        {
            UserJellyfinId = _user.Id.ToString("N"),
            Email = Email,
            Password = "old-password",
            Enabled = true
        });
    }

    public void Dispose()
    {
        SerializdServiceFactory.OverrideForTesting = null;
        SerializdController.VerifyOverrideForTesting = null;
        _rig.Dispose();
        _h.Dispose();
    }

    private static void LoginAnswers(HttpStatusCode status)
        => SerializdServiceFactory.OverrideForTesting = (_, _, _) =>
            throw new SerializdRequestException(status, $"Serializd login failed ({(int)status}): REMOTE-BODY-FRAGMENT");

    private static Task<SerializdRequestException> SignIn()
        => Assert.ThrowsAsync<SerializdRequestException>(
            () => SerializdServiceFactory.CreateAuthenticatedAsync(Email, "pw", NullLogger.Instance));

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectedLogin_NotifiesOnce_AndTheCallerStillGetsTheException(HttpStatusCode status)
    {
        LoginAnswers(status);

        var thrown = await SignIn();

        Assert.Equal(status, thrown.StatusCode);
        var sent = Assert.Single(_rig.Requests);
        Assert.Equal("Jellyscribe: Serializd login rejected", sent.Title);
        Assert.Equal("high", sent.Priority);
        Assert.Contains("Zoë", sent.Body);
        Assert.DoesNotContain(Email, sent.Body);
        Assert.DoesNotContain("REMOTE-BODY-FRAGMENT", sent.Body);
        Assert.DoesNotContain(Email, _rig.LogFileText);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ServiceUnavailable_DoesNotNotify(HttpStatusCode status)
    {
        LoginAnswers(status);

        await SignIn();

        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task Timeout_DoesNotNotify()
    {
        SerializdServiceFactory.OverrideForTesting = (_, _, _) => throw new TaskCanceledException("timed out");

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => SerializdServiceFactory.CreateAuthenticatedAsync(Email, "pw", NullLogger.Instance));

        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task SuccessfulLogin_ReturnsTheService_AndSendsNothing()
    {
        var service = Substitute.For<ISerializdService>();
        SerializdServiceFactory.OverrideForTesting = (_, _, _) => Task.FromResult(service);

        Assert.Same(service, await SerializdServiceFactory.CreateAuthenticatedAsync(Email, "pw", NullLogger.Instance));
        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task RejectedAgainTheSameDay_SendsNothingMore_ThenOneTheNextDay()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);

        await SignIn();
        for (var i = 0; i < 5; i++)
        {
            _now = _now.AddHours(4);
            await SignIn();
        }
        Assert.Single(_rig.Requests);

        _now = _now.AddHours(5);
        await SignIn();
        Assert.Equal(2, _rig.Requests.Count);
    }

    [Fact]
    public async Task TwoSignInsAtTheSameMoment_SendOneNotification()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Respond = async (_, _) =>
        {
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var first = SignIn();
        var second = SignIn();
        await second;
        release.SetResult();
        await first;

        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task FailedSend_IsNotCounted_SoTheNextRejectionTriesAgain()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        _rig.Respond = (_, _) => throw new HttpRequestException("connection refused");

        await SignIn();
        _rig.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        await SignIn();
        await SignIn();

        Assert.Equal(2, _rig.Requests.Count);
    }

    [Fact]
    public async Task SavingThePassword_LiftsTheLimit_ThroughJellyfinsConfigSave()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        await SignIn();
        _now = _now.AddHours(1);

        var incoming = new PluginConfiguration { NotificationUrl = NotificationTestRig.Url };
        incoming.SerializdAccounts.Add(new SerializdAccount
        {
            UserJellyfinId = _user.Id.ToString("N"),
            Email = Email,
            Password = "still-wrong",
            Enabled = true
        });
        Plugin.Instance!.UpdateConfiguration(incoming);
        await SignIn();

        Assert.Equal(2, _rig.Requests.Count);
    }

    private void SavePassword(string password)
    {
        var incoming = new PluginConfiguration { NotificationUrl = NotificationTestRig.Url };
        incoming.SerializdAccounts.Add(new SerializdAccount
        {
            UserJellyfinId = _user.Id.ToString("N"),
            Email = Email,
            Password = password,
            Enabled = true
        });
        Plugin.Instance!.UpdateConfiguration(incoming);
    }

    [Fact]
    public async Task SavingPasswordsInALoop_CannotSendMoreThanOneAnHour()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        await SignIn();

        for (var i = 0; i < 5; i++)
        {
            _now = _now.AddMinutes(10);
            SavePassword("wrong-" + i);
            await SignIn();
        }
        Assert.Single(_rig.Requests);

        _now = _now.AddMinutes(15);
        SavePassword("wrong-again");
        await SignIn();
        Assert.Equal(2, _rig.Requests.Count);
    }

    [Fact]
    public async Task RetypingTheSamePassword_KeepsTheLimit()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        await SignIn();
        _now = _now.AddHours(2);

        SavePassword("old-password");
        await SignIn();

        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task SavingWithoutRetypingThePassword_KeepsTheLimit()
    {
        LoginAnswers(HttpStatusCode.Unauthorized);
        await SignIn();

        var incoming = new PluginConfiguration { NotificationUrl = NotificationTestRig.Url };
        incoming.SerializdAccounts.Add(new SerializdAccount
        {
            UserJellyfinId = _user.Id.ToString("N"),
            Email = Email,
            Password = string.Empty,
            Enabled = true
        });
        Plugin.Instance!.UpdateConfiguration(incoming);
        await SignIn();

        Assert.Single(_rig.Requests);
        Assert.Equal("old-password", Plugin.Instance.Configuration.SerializdAccounts.Single().Password);
    }

    [Fact]
    public async Task NoAddress_SendsNothing_AndUsesUpNoLimit()
    {
        _h.Config.NotificationUrl = null;
        LoginAnswers(HttpStatusCode.Unauthorized);

        await SignIn();
        Assert.Empty(_rig.Requests);

        _h.Config.NotificationUrl = NotificationTestRig.Url;
        await SignIn();
        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task LoginCheckWithAWrongPassword_DoesNotNotify()
    {
        // "Verify" builds its own client and never goes through the factory.
        SerializdController.VerifyOverrideForTesting = (_, _, _) =>
            throw new SerializdRequestException(HttpStatusCode.Unauthorized, "Serializd login failed (401)");
        var controller = new SerializdController(NullLogger<SerializdController>.Instance,
            new SerializdSyncRunner(NullLoggerFactory.Instance, Substitute.For<ILibraryManager>(),
                Substitute.For<IUserManager>(), Substitute.For<IUserDataManager>()),
            new SerializdWatchlistSyncRunner(NullLoggerFactory.Instance, Substitute.For<ILibraryManager>(),
                Substitute.For<IUserManager>(), Substitute.For<MediaBrowser.Controller.Collections.ICollectionManager>(),
                Substitute.For<MediaBrowser.Controller.Playlists.IPlaylistManager>()),
            Substitute.For<IUserManager>(), Substitute.For<ILibraryManager>());
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    new[] { new System.Security.Claims.Claim("Jellyfin-UserId", _user.Id.ToString("N")) }, "Test"))
            },
            RouteData = new Microsoft.AspNetCore.Routing.RouteData()
        };

        await controller.Verify(new SerializdController.VerifyRequest { Email = Email, Password = "wrong" });

        Assert.Empty(_rig.Requests);
    }
}

/// <summary>
/// Films a run has just given up on are named once, in the run whose failure took them across
/// the threshold, in one message per account.
/// </summary>
[Collection("Plugin")]
public class GiveUpNoticeTests : IDisposable
{
    private const string LbUser = "lb-user";
    private readonly ControllerTestHarness _h = new();
    private readonly NotificationTestRig _rig;
    private readonly User _user = new("Zoë", "test-provider-id", "test-reset-id");
    private readonly string _userId;
    private readonly ILibraryManager _library = Substitute.For<ILibraryManager>();
    private readonly IUserDataManager _userData = Substitute.For<IUserDataManager>();
    private DateTime _clock = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    public GiveUpNoticeTests()
    {
        _rig = new NotificationTestRig(_h);
        _userId = _user.Id.ToString("N");
        _h.UserManager.GetUsers().Returns(new[] { _user });
        AuthBreaker.DataPathOverride = System.IO.Path.Combine(_h.TempDir, "auth-breaker.json");
        AuthBreaker.ResetForTesting();
        LetterboxdSyncRunner.FilmPause = _ => Task.CompletedTask;
    }

    public void Dispose()
    {
        LetterboxdSyncRunner.FilmPause = LetterboxdSyncRunner.DefaultFilmPause;
        LetterboxdServiceFactory.OverrideForTesting = null;
        AuthBreaker.DataPathOverride = null;
        AuthBreaker.ResetForTesting();
        _rig.Dispose();
        _h.Dispose();
    }

    private SyncEvent Fail(int tmdbId, string title, bool permanent, string account = LbUser, bool outage = false)
    {
        _clock = _clock.AddMinutes(1);
        var e = new SyncEvent
        {
            FilmTitle = title,
            TmdbId = tmdbId,
            Username = "Zoë",
            Account = account,
            Timestamp = _clock,
            Status = SyncStatus.Failed,
            Error = "REMOTE-ERROR-TEXT",
            Source = "test",
            PermanentFailure = permanent,
            Outage = outage
        };
        SyncHistory.Record(e);
        return e;
    }

    private Task Notice(params SyncEvent[] failures)
        => GiveUpNotice.AfterRun(_user, failures[0].Account!, failures, new Dictionary<int, int?> { [1] = 1995, [2] = 2001, [3] = 1985 });

    [Fact]
    public async Task OnlyTheCrossingFailure_IsReported()
    {
        await Notice(Fail(1, "Heat", permanent: true));
        await Notice(Fail(1, "Heat", permanent: true));
        Assert.Empty(_rig.Requests);

        await Notice(Fail(1, "Heat", permanent: true));

        var sent = Assert.Single(_rig.Requests);
        Assert.Equal("Jellyscribe: films no longer retried", sent.Title);
        Assert.Equal("default", sent.Priority);
        Assert.Contains("Zoë", sent.Body);
        Assert.Contains(LbUser, sent.Body);
        Assert.Contains("- Heat (1995)", sent.Body);
        Assert.DoesNotContain("REMOTE-ERROR-TEXT", sent.Body);

        // A failure recorded after the film was already given up on is not a new crossing.
        await Notice(Fail(1, "Heat", permanent: true));
        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task SeveralFilmsInOneRun_ShareOneMessage()
    {
        foreach (var id in new[] { 1, 2, 3 })
        {
            Fail(id, "Film " + id, permanent: true);
            Fail(id, "Film " + id, permanent: true);
        }

        await Notice(Fail(1, "Heat", true), Fail(2, "Amélie", true), Fail(3, "Ran", true));

        var sent = Assert.Single(_rig.Requests);
        Assert.Contains("3 films", sent.Body);
        Assert.Contains("- Heat (1995)", sent.Body);
        Assert.Contains("- Amélie (2001)", sent.Body);
        Assert.Contains("- Ran (1985)", sent.Body);
    }

    [Fact]
    public async Task AFilmHeldAsTwoLibraryItems_IsStillReportedOnce()
    {
        // Two copies of one film fail twice a run: 2 rows, then 4. The crossing (the third row)
        // is the first failure of the second run, not the last.
        Fail(1, "Heat", true);
        Fail(1, "Heat", true);
        await Notice(Fail(1, "Heat", true), Fail(1, "Heat", true));

        var sent = Assert.Single(_rig.Requests);
        Assert.Contains("1 film for", sent.Body);
        Assert.Equal(1, sent.Body.Split('\n').Count(l => l.StartsWith("- ")));
    }

    [Fact]
    public async Task MoreThanTen_NamesTenAndCountsTheRest()
    {
        var crossing = new List<SyncEvent>();
        for (var id = 101; id <= 114; id++)
        {
            Fail(id, "Film " + id, true);
            Fail(id, "Film " + id, true);
        }
        for (var id = 101; id <= 114; id++) crossing.Add(Fail(id, "Film " + id, true));

        await GiveUpNotice.AfterRun(_user, LbUser, crossing);

        var sent = Assert.Single(_rig.Requests);
        Assert.Equal(10, sent.Body.Split('\n').Count(l => l.StartsWith("- ")));
        Assert.EndsWith("and 4 more", sent.Body);
    }

    [Fact]
    public async Task TwoAccounts_EachGetTheirOwnMessage()
    {
        foreach (var account in new[] { "first", "second" })
        {
            Fail(1, "Heat", true, account);
            Fail(1, "Heat", true, account);
        }

        await Notice(Fail(1, "Heat", true, "first"));
        await Notice(Fail(1, "Heat", true, "second"));

        Assert.Equal(2, _rig.Requests.Count);
        Assert.Contains("first", _rig.Requests[0].Body);
        Assert.Contains("second", _rig.Requests[1].Body);
    }

    [Fact]
    public async Task ARunMarkedAsAnOutage_ReportsNothing()
    {
        Fail(1, "Heat", true);
        Fail(1, "Heat", true);
        var third = Fail(1, "Heat", true);
        var other = Fail(2, "Amélie", false);

        SyncHistory.MarkOutage(new[] { third, other });
        await Notice(third, other);

        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task TenTransientFailuresOverSevenDays_CrossOnce()
    {
        SyncEvent last = null!;
        for (var i = 0; i < 10; i++)
        {
            _clock = _clock.AddDays(1);
            last = Fail(1, "Heat", permanent: false);
            await Notice(last);
        }

        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task ASuccessInBetween_ResetsTheCount()
    {
        Fail(1, "Heat", true);
        Fail(1, "Heat", true);
        _clock = _clock.AddMinutes(1);
        SyncHistory.Record(new SyncEvent { FilmTitle = "Heat", TmdbId = 1, Username = "Zoë", Account = LbUser, Timestamp = _clock, Status = SyncStatus.Skipped });

        await Notice(Fail(1, "Heat", true));

        Assert.Empty(_rig.Requests);
    }

    [Fact]
    public async Task NoSender_OrNoFailures_DoesNothing()
    {
        await GiveUpNotice.AfterRun(_user, LbUser, Array.Empty<SyncEvent>());
        Notifications.Current = null;
        Fail(1, "Heat", true);
        Fail(1, "Heat", true);
        await Notice(Fail(1, "Heat", true));

        Assert.Empty(_rig.Requests);
    }

    // ----- Through the two entry points -----

    private Movie PlayedMovie(int tmdbId, string name, int year)
    {
        var movie = new Movie { Name = name, Id = Guid.NewGuid(), ProductionYear = year };
        movie.SetProviderId(MetadataProvider.Tmdb, tmdbId.ToString());
        _userData.GetUserData(_user, movie).Returns(new UserItemData { Key = "k" + tmdbId, Played = true, LastPlayedDate = DateTime.UtcNow.AddHours(-1) });
        return movie;
    }

    private void AddAccount()
        => _h.Config.Accounts.Add(new Account { UserJellyfinId = _userId, LetterboxdUsername = LbUser, LetterboxdPassword = "pw", Enabled = true });

    private static void LetterboxdHasNoSuchFilm()
    {
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<FilmResult>>(c => throw new FilmNotFoundException(c.Arg<int>(), "REMOTE-ERROR-TEXT no film"));
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);
    }

    private List<(SyncStatus, bool, bool)> HistoryShape()
        => SyncHistory.GetPage(0, 100, "Zoë").Events.OrderBy(e => e.Timestamp)
            .Select(e => (e.Status, e.PermanentFailure, e.Outage)).ToList();

    [Fact]
    public async Task ScheduledRun_NotifiesOnceInTheRunThatGivesUp_AndNeverAgain()
    {
        AddAccount();
        var movie = PlayedMovie(949, "Heat", 1995);
        _library.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        LetterboxdHasNoSuchFilm();
        var runner = new LetterboxdSyncRunner(NullLoggerFactory.Instance, _library, _h.UserManager, _userData);

        for (var run = 1; run <= 2; run++)
            await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None);
        Assert.Empty(_rig.Requests);

        await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None);
        var sent = Assert.Single(_rig.Requests);
        Assert.Contains("- Heat (1995)", sent.Body);
        Assert.DoesNotContain("REMOTE-ERROR-TEXT", sent.Body);

        await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None);
        Assert.Single(_rig.Requests);
    }

    [Fact]
    public async Task CancelledRun_StillNamesTheFilmItGaveUpOn()
    {
        AddAccount();
        var movies = new List<BaseItem> { PlayedMovie(949, "Heat", 1995), PlayedMovie(950, "Ronin", 1998) };
        _library.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(movies);
        LetterboxdHasNoSuchFilm();
        var runner = new LetterboxdSyncRunner(NullLoggerFactory.Instance, _library, _h.UserManager, _userData);
        for (var run = 1; run <= 2; run++)
            await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None);

        // The third run is cancelled as its first film fails for the third time.
        using var cts = new CancellationTokenSource();
        var service = Substitute.For<ILetterboxdService>();
        service.LookupFilmByTmdbIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<FilmResult>>(c =>
            {
                cts.Cancel();
                throw new FilmNotFoundException(c.Arg<int>(), "no film");
            });
        LetterboxdServiceFactory.OverrideForTesting = (_, _, _, _, _) => Task.FromResult(service);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), cts.Token));

        var sent = Assert.Single(_rig.Requests);
        Assert.Contains("1 film for", sent.Body);
    }

    [Fact]
    public async Task RealTimePlayback_NotifiesWhenItsFailureGivesUpOnTheFilm()
    {
        AddAccount();
        LetterboxdHasNoSuchFilm();
        var handler = new PlaybackHandler(Substitute.For<ISessionManager>(), _userData, _library,
            NullLogger<PlaybackHandler>.Instance);
        Task Play() => handler.HandlePlaybackStoppedAsync(new PlaybackStopEventArgs
        {
            Item = PlayedMovie(949, "Heat", 1995),
            PlayedToCompletion = true,
            Users = new List<User> { _user }
        });

        await Play();
        await Play();
        Assert.Empty(_rig.Requests);
        await Play();

        var sent = Assert.Single(_rig.Requests);
        Assert.Contains("- Heat (1995)", sent.Body);
    }

    [Fact]
    public async Task NotificationServerDown_LeavesHistoryExactlyAsWithNotificationsOff()
    {
        AddAccount();
        var movie = PlayedMovie(949, "Heat", 1995);
        _library.GetItemList(Arg.Any<InternalItemsQuery>()).Returns(new List<BaseItem> { movie });
        LetterboxdHasNoSuchFilm();
        var runner = new LetterboxdSyncRunner(NullLoggerFactory.Instance, _library, _h.UserManager, _userData);

        _h.Config.NotificationUrl = null;
        for (var run = 1; run <= 4; run++)
            Assert.True(await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None));
        var off = HistoryShape();

        SyncHistory.ResetForTesting();
        System.IO.File.Delete(SyncHistory.DataPathOverride!);
        _h.Config.NotificationUrl = NotificationTestRig.Url;
        _rig.Respond = (_, _) => throw new HttpRequestException("connection refused");
        for (var run = 1; run <= 4; run++)
            Assert.True(await runner.TryRunForUserAsync(_userId, "test", new Progress<double>(), CancellationToken.None));

        Assert.Equal(off, HistoryShape());
        Assert.Single(_rig.Requests);
        Assert.False(AuthBreaker.IsOpen(_userId, LbUser));
    }
}
