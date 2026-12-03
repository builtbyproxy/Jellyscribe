using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace LetterboxdSync.Tests;

[Collection("Plugin")]
public class NotificationSenderTests
{
    private const string UserId = "aabbccddeeff00112233445566778899";

    [Fact]
    public async Task NoAddress_SendsNothing()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h, url: null);

        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());
        var raised = await Notifications.Notify(_ => NotificationMessages.Test());

        Assert.Equal(NotificationOutcome.NotConfigured, result.Outcome);
        Assert.False(raised);
        Assert.Empty(rig.Requests);
    }

    [Theory]
    [InlineData("ftp://example.com/topic")]
    [InlineData("not a url")]
    [InlineData("/relative/topic")]
    [InlineData("file:///etc/passwd")]
    public async Task InvalidStoredAddress_SendsNothing(string url)
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h, url);

        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(NotificationOutcome.InvalidAddress, result.Outcome);
        Assert.False(await Notifications.Notify(_ => NotificationMessages.Test()));
        Assert.Empty(rig.Requests);
    }

    [Fact]
    public async Task Send_PostsTheBody_WithTitlePriorityAndTagsHeaders()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);

        var result = await Notifications.Current!.SendAsync(
            NotificationMessages.LetterboxdPaused("Zoë", "8bitproxy", new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc)));

        Assert.True(result.Success);
        var sent = Assert.Single(rig.Requests);
        Assert.Equal(NotificationTestRig.Url, sent.Address);
        Assert.Equal("Jellyscribe: Letterboxd sync paused", sent.Title);
        Assert.Equal("high", sent.Priority);
        Assert.Equal("warning", sent.Tags);
        Assert.Null(sent.Authorization);
        Assert.Contains("Zoë", sent.Body);
    }

    [Fact]
    public async Task MessageWithoutTags_SendsNoTagsHeader()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);

        await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Null(rig.Requests.Single().Tags);
    }

    [Fact]
    public async Task Token_IsSentAsBearer_OnlyWhenSaved()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);

        await Notifications.Current!.SendAsync(NotificationMessages.Test());
        h.Config.NotificationToken = "tk_secret123";
        await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Null(rig.Requests[0].Authorization);
        Assert.Equal("Bearer tk_secret123", rig.Requests[1].Authorization);
    }

    [Fact]
    public async Task Configuration_IsReadOnEveryCall()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);

        await Notifications.Current!.SendAsync(NotificationMessages.Test());
        h.Config.NotificationUrl = "https://other.example.com/topic2";
        await Notifications.Current!.SendAsync(NotificationMessages.Test());
        h.Config.NotificationUrl = null;
        await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(new[] { NotificationTestRig.Url, "https://other.example.com/topic2" }, rig.Requests.Select(r => r.Address));
    }

    [Fact]
    public async Task RefusedConnection_Logs_AndDoesNotThrow()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h, "https://ntfy.example.com/topic?auth=QUERYSECRET");
        h.Config.NotificationToken = "tk_secret123";
        rig.Respond = (_, _) => throw new HttpRequestException("Connection refused (ntfy.example.com:443) ?auth=QUERYSECRET");

        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(NotificationOutcome.CouldNotConnect, result.Outcome);
        var line = Assert.Single(rig.Log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        // The host only: on a public server the topic name is what keeps the topic private,
        // and log lines reach the Logs tab and log bundles.
        Assert.Contains("https://ntfy.example.com", line.Message);
        Assert.DoesNotContain("/topic", line.Message);
        Assert.DoesNotContain("QUERYSECRET", line.Message);
        Assert.DoesNotContain("tk_secret123", line.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 401)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.NotFound, 404)]
    [InlineData(HttpStatusCode.Found, 302)]
    [InlineData(HttpStatusCode.InternalServerError, 500)]
    public async Task NonSuccessReply_IsRefusedWithItsStatus_AndLogged(HttpStatusCode status, int number)
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);
        h.Config.NotificationToken = "tk_secret123";
        rig.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("REMOTE-BODY-TEXT") });

        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(new NotificationResult(NotificationOutcome.Refused, number), result);
        var line = Assert.Single(rig.Log.Entries);
        Assert.Contains(number.ToString(), line.Message);
        Assert.DoesNotContain("REMOTE-BODY-TEXT", line.Message);
        Assert.DoesNotContain("tk_secret123", line.Message);
    }

    [Fact]
    public async Task SlowServer_IsAbandonedAtTheTimeout()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);
        NotificationSender.Timeout = TimeSpan.FromMilliseconds(100);
        rig.Respond = async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var started = DateTime.UtcNow;
        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(NotificationOutcome.TimedOut, result.Outcome);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Single(rig.Log.Entries);
    }

    [Fact]
    public void DefaultTimeout_IsTenSeconds()
        => Assert.Equal(TimeSpan.FromSeconds(10), NotificationSender.Timeout);

    [Fact]
    public async Task Notify_WithNoSenderRegistered_DoesNothing()
    {
        Notifications.Current = null;

        Assert.False(await Notifications.Notify(_ => throw new InvalidOperationException("must not be built")));
        await Notifications.LetterboxdPausedAsync(Guid.NewGuid(), "someone", DateTime.UtcNow);
        await Notifications.SerializdRejectedAsync("me@example.com");
        await Notifications.FilmsGivenUpAsync(Guid.NewGuid(), "someone", new[] { "Heat (1995)" });
    }

    [Fact]
    public async Task Notify_ABuilderThatThrows_IsSwallowed()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);

        Assert.False(await Notifications.Notify(_ => throw new InvalidOperationException("boom")));
        Assert.Empty(rig.Requests);
    }

    [Fact]
    public void UserName_ResolvesEitherIdForm_AndFallsBack()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);
        var user = new Jellyfin.Database.Implementations.Entities.User("Zoë", "test-provider-id", "test-reset-id");
        h.UserManager.GetUsers().Returns(new[] { user });

        Assert.Equal("Zoë", Notifications.Current!.UserName(user.Id.ToString("N")));
        Assert.Equal("Zoë", Notifications.Current!.UserName(user.Id.ToString("D")));
        Assert.Equal("an unknown user", Notifications.Current!.UserName("00000000000000000000000000000000"));
        Assert.Equal("an unknown user", Notifications.Current!.UserName(null));
    }

    [Theory]
    [InlineData("https://ntfy.sh/topic", true)]
    [InlineData("http://10.0.0.5:8080/topic", true)]
    [InlineData("  https://ntfy.sh/topic  ", true)]
    [InlineData("ftp://example.com/topic", false)]
    [InlineData("not a url", false)]
    [InlineData("ntfy.sh/topic", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidAddress_TakesOnlyAbsoluteHttpUrls(string? url, bool expected)
        => Assert.Equal(expected, Notifications.IsValidAddress(url));

    [Fact]
    public void AddressForLog_KeepsOnlySchemeHostAndPort()
        => Assert.Equal("https://ntfy.example.com:8443",
            Notifications.AddressForLog(new Uri("https://user:pw@ntfy.example.com:8443/secret-topic?auth=abc")));

    [Fact]
    public void ProductionTransport_FollowsNoRedirect()
    {
        // Tests swap the transport out, so this is what keeps the token from following a
        // redirect to another host.
        using var handler = NotificationSender.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("tk_has space")]
    [InlineData("tk_line\nbreak")]
    [InlineData("tk_ünïcode")]
    public async Task TokenThatCannotBeSent_IsReported_AndNothingIsSent(string token)
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);
        h.Config.NotificationToken = token;

        var result = await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal(NotificationOutcome.InvalidToken, result.Outcome);
        Assert.Empty(rig.Requests);
        Assert.Contains("access token", NotificationMessages.Describe(result));
    }

    [Fact]
    public async Task TokenWithSurroundingWhitespace_IsTrimmed()
    {
        using var h = new ControllerTestHarness(UserId);
        using var rig = new NotificationTestRig(h);
        h.Config.NotificationToken = "  tk_secret123\n";

        await Notifications.Current!.SendAsync(NotificationMessages.Test());

        Assert.Equal("Bearer tk_secret123", rig.Requests.Single().Authorization);
    }

    [Theory]
    [InlineData("https:ntfy.example.com/topic")]
    [InlineData("https://")]
    [InlineData("https:///topic")]
    [InlineData("//ntfy.example.com/topic")]
    [InlineData("https://user:password@ntfy.example.com/topic")]
    public void IsValidAddress_RefusesHalfFormedUrls(string url)
        => Assert.False(Notifications.IsValidAddress(url));
}
