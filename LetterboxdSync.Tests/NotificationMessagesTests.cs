using System;
using System.Linq;
using Xunit;

namespace LetterboxdSync.Tests;

public class NotificationMessagesTests
{
    private static readonly DateTime Since = new(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);

    private static bool IsAscii(string? s) => s == null || s.All(c => c < 128);

    [Fact]
    public void LetterboxdPaused_NamesUserAccountAndDate()
    {
        var m = NotificationMessages.LetterboxdPaused("Zoë", "8bitproxy", Since);

        Assert.Equal("Jellyscribe: Letterboxd sync paused", m.Title);
        Assert.Equal("high", m.Priority);
        Assert.Equal("warning", m.Tags);
        Assert.Contains("Zoë", m.Body);
        Assert.Contains("8bitproxy", m.Body);
        Assert.Contains("2026-12-01 08:30 UTC", m.Body);
        Assert.Contains("Update the login in Jellyscribe settings", m.Body);
    }

    [Fact]
    public void SerializdRejected_NamesOnlyTheJellyfinUser()
    {
        var m = NotificationMessages.SerializdRejected("Zoë");

        Assert.Equal("Jellyscribe: Serializd login rejected", m.Title);
        Assert.Equal("high", m.Priority);
        Assert.Contains("Zoë", m.Body);
        Assert.DoesNotContain("@", m.Body);
        Assert.Contains("Update the Serializd login in Jellyscribe settings", m.Body);
    }

    [Fact]
    public void FilmsGivenUp_ListsEveryFilm_AtDefaultPriority()
    {
        var m = NotificationMessages.FilmsGivenUp("Zoë", "8bitproxy", new[] { "Amélie (2001)", "Heat (1995)", "Ran (1985)" });

        Assert.Equal("Jellyscribe: films no longer retried", m.Title);
        Assert.Equal("default", m.Priority);
        Assert.Null(m.Tags);
        Assert.Contains("3 films", m.Body);
        Assert.Contains("- Amélie (2001)", m.Body);
        Assert.Contains("- Heat (1995)", m.Body);
        Assert.Contains("- Ran (1985)", m.Body);
        Assert.DoesNotContain("more", m.Body);
    }

    [Fact]
    public void FilmsGivenUp_OneFilm_IsSingular()
        => Assert.Contains("1 film for", NotificationMessages.FilmsGivenUp("u", "a", new[] { "Heat (1995)" }).Body);

    [Fact]
    public void FilmsGivenUp_NamesTen_AndCountsTheRest()
    {
        var films = Enumerable.Range(1, 14).Select(i => $"Film {i:00} (2000)").ToList();

        var m = NotificationMessages.FilmsGivenUp("u", "a", films);

        Assert.Contains("14 films", m.Body);
        Assert.Contains("- Film 10 (2000)", m.Body);
        Assert.DoesNotContain("Film 11", m.Body);
        Assert.EndsWith("and 4 more", m.Body);
    }

    [Fact]
    public void FilmsGivenUp_LongOrMultiLineTitles_StayInsideTheMessageLimit()
    {
        var films = Enumerable.Range(1, 10).Select(i => new string('é', 600) + "\nsecond line").ToList();

        var m = NotificationMessages.FilmsGivenUp("u", "a", films);

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(m.Body) < 4096);
        Assert.Equal(11, m.Body.Split('\n').Length);
    }

    [Fact]
    public void Test_IsTheFixedMessage()
    {
        var m = NotificationMessages.Test();
        Assert.Equal("Jellyscribe: test notification", m.Title);
        Assert.Equal("default", m.Priority);
        Assert.Equal("Notifications are working.", m.Body);
    }

    [Fact]
    public void HeaderValues_AreAscii_WhateverTheNamesHold()
    {
        var messages = new[]
        {
            NotificationMessages.LetterboxdPaused("Zoë 映画", "名前", Since),
            NotificationMessages.SerializdRejected("Zoë 映画"),
            NotificationMessages.FilmsGivenUp("Zoë", "名前", new[] { "千と千尋の神隠し (2001)" }),
            NotificationMessages.Test()
        };

        foreach (var m in messages)
        {
            Assert.True(IsAscii(m.Title));
            Assert.True(IsAscii(m.Priority));
            Assert.True(IsAscii(m.Tags));
        }
        Assert.Contains("千と千尋の神隠し (2001)", messages[2].Body);
    }

    [Theory]
    [InlineData("Heat", 1995, "Heat (1995)")]
    [InlineData("Heat", null, "Heat")]
    [InlineData("Heat", 0, "Heat")]
    public void FilmLabel_AddsTheYearWhenKnown(string title, int? year, string expected)
        => Assert.Equal(expected, NotificationMessages.FilmLabel(title, year));

    [Fact]
    public void Describe_UsesFixedWords_AndOnlyTheStatusNumber()
    {
        Assert.Equal("Could not connect to that address.", NotificationMessages.Describe(new NotificationResult(NotificationOutcome.CouldNotConnect)));
        Assert.Equal("The server did not answer within 10 seconds.", NotificationMessages.Describe(new NotificationResult(NotificationOutcome.TimedOut)));
        Assert.Equal("The server refused the notification with status 403.", NotificationMessages.Describe(new NotificationResult(NotificationOutcome.Refused, 403)));
        Assert.Equal("The address must be an http or https URL.", NotificationMessages.Describe(new NotificationResult(NotificationOutcome.InvalidAddress)));
    }
}
