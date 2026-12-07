using System;
using System.Collections.Generic;
using System.Linq;

namespace LetterboxdSync;

/// <summary>
/// One push notification. <see cref="Title"/>, <see cref="Priority"/> and <see cref="Tags"/> are
/// sent as HTTP headers, so they are fixed ASCII text; anything that can hold other characters
/// (a user name, a film title) goes in <see cref="Body"/>.
/// </summary>
public sealed record NotificationMessage(string Title, string Priority, string? Tags, string Body);

/// <summary>
/// The text of every notification the plugin sends. Pure functions: no message carries a
/// password, cookie, token, Serializd email address or error text returned by a service.
/// </summary>
internal static class NotificationMessages
{
    public const string PriorityHigh = "high";
    public const string PriorityDefault = "default";

    /// <summary>Most films one message names; the rest are counted.</summary>
    public const int MaxFilms = 10;

    /// <summary>Longest film title printed, so ten of them stay well inside ntfy's 4,096-byte message limit.</summary>
    public const int MaxTitleLength = 120;

    public static NotificationMessage LetterboxdPaused(string jellyfinUser, string letterboxdUsername, DateTime failingSinceUtc)
        => new(
            "Jellyscribe: Letterboxd sync paused",
            PriorityHigh,
            "warning",
            $"The Letterboxd login for {letterboxdUsername} (Jellyfin user {jellyfinUser}) has been failing since {failingSinceUtc:yyyy-MM-dd HH:mm} UTC. " +
            "Syncing for this account is paused. Update the login in Jellyscribe settings.");

    public static NotificationMessage SerializdRejected(string jellyfinUser)
        => new(
            "Jellyscribe: Serializd login rejected",
            PriorityHigh,
            "warning",
            $"Serializd refused the login for Jellyfin user {jellyfinUser}. Update the Serializd login in Jellyscribe settings.");

    /// <summary><paramref name="films"/> are display titles, already carrying the year when one is known.</summary>
    public static NotificationMessage FilmsGivenUp(string jellyfinUser, string letterboxdUsername, IReadOnlyList<string> films)
    {
        var lines = films.Take(MaxFilms).Select(f => "- " + Shorten(f)).ToList();
        if (films.Count > MaxFilms)
            lines.Add($"and {films.Count - MaxFilms} more");
        var count = films.Count == 1 ? "1 film" : $"{films.Count} films";
        return new(
            "Jellyscribe: films no longer retried",
            PriorityDefault,
            null,
            $"Jellyscribe stopped retrying {count} for {letterboxdUsername} (Jellyfin user {jellyfinUser}) after repeated failures:\n" +
            string.Join("\n", lines));
    }

    public static NotificationMessage Test()
        => new("Jellyscribe: test notification", PriorityDefault, null, "Notifications are working.");

    /// <summary>A film's display title: the name, and the year in brackets when Jellyfin has one.</summary>
    public static string FilmLabel(string title, int? year)
        => year is > 0 ? $"{title} ({year})" : title;

    /// <summary>
    /// A fixed description of a failed send for the test action's reply. It never repeats what
    /// the remote server said, only the status number.
    /// </summary>
    public static string Describe(NotificationResult result) => result.Outcome switch
    {
        NotificationOutcome.Sent => "Sent.",
        NotificationOutcome.NotConfigured => "No notification address is saved.",
        NotificationOutcome.InvalidAddress => "The address must be an http or https URL.",
        NotificationOutcome.InvalidToken => "The access token has a space or a character that cannot be sent. Check it was copied whole.",
        NotificationOutcome.TimedOut => "The server did not answer within 10 seconds.",
        NotificationOutcome.Refused => $"The server refused the notification with status {result.Status}.",
        _ => "Could not connect to that address."
    };

    private static string Shorten(string title)
    {
        var oneLine = string.Join(" ", title.Split('\r', '\n').Select(p => p.Trim()).Where(p => p.Length > 0));
        return oneLine.Length <= MaxTitleLength ? oneLine : oneLine[..MaxTitleLength] + "...";
    }
}
