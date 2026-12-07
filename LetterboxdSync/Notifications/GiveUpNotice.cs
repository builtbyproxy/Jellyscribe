using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;

namespace LetterboxdSync;

/// <summary>
/// Tells the admin about films a run has just given up on. Called once per account at the end of
/// a run, after the run's failures are recorded and after an outage run has been marked, so a
/// failure that counts toward nothing is never reported. A film is named in the run whose failure
/// took it across the give-up threshold and in no later one: once across, it leaves the queue.
/// </summary>
internal static class GiveUpNotice
{
    /// <summary>
    /// <paramref name="failures"/> are this run's Failed rows for this user and account;
    /// <paramref name="years"/> gives a film's year by TMDb id when the caller knows it.
    /// </summary>
    public static async Task AfterRun(
        User user,
        string letterboxdUsername,
        IReadOnlyCollection<SyncEvent> failures,
        IReadOnlyDictionary<int, int?>? years = null)
    {
        try
        {
            if (failures.Count == 0 || Notifications.Current == null)
                return;
            var films = JustGivenUp(user.Username ?? string.Empty, letterboxdUsername, failures)
                .Select(f => NotificationMessages.FilmLabel(
                    f.FilmTitle,
                    years != null && years.TryGetValue(f.TmdbId, out var year) ? year : null))
                .ToList();
            await Notifications.FilmsGivenUpAsync(user.Id, letterboxdUsername, films).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A notification is never a reason for a sync to fail.
        }
    }

    /// <summary>
    /// The failures that took their film across the threshold: the film is given up on now and
    /// was not before this failure was recorded.
    /// </summary>
    internal static List<SyncEvent> JustGivenUp(string username, string letterboxdUsername, IReadOnlyCollection<SyncEvent> failures)
    {
        // A film held as two library items fails twice in one run, so "before" is the streak
        // ahead of the film's first failure of the run, not its last.
        var crossed = new List<SyncEvent>();
        foreach (var film in failures.Where(f => f.TmdbId > 0 && f.Status == SyncStatus.Failed).GroupBy(f => f.TmdbId))
        {
            var now = SyncHistory.GetFailureStreak(username, film.Key, letterboxdUsername);
            if (!LetterboxdSyncRunner.ShouldAbandon(now))
                continue;
            var before = SyncHistory.GetFailureStreak(username, film.Key, letterboxdUsername, film.Min(f => f.Timestamp));
            if (!LetterboxdSyncRunner.ShouldAbandon(before))
                crossed.Add(film.OrderBy(f => f.Timestamp).First());
        }
        return crossed;
    }
}
