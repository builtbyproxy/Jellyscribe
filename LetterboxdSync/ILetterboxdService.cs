using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LetterboxdSync;

/// <remarks>
/// The optional <see cref="CancellationToken"/> on the methods the sync runners call cancels the
/// waits (pacing, rate-limit and backoff) and the reads. It never cuts off a write already sent,
/// since that write may have landed.
/// </remarks>
public interface ILetterboxdService : IDisposable
{
    Task AuthenticateAsync(string username, string password, string? rawCookies = null);

    Task<FilmResult> LookupFilmByTmdbIdAsync(int tmdbId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True for the website (scraping) session. Its film lookup makes page requests of its own,
    /// so callers pace the next request after the lookup rather than alongside it.
    /// </summary>
    bool IsWebsiteSession => false;

    Task<DiaryInfo> GetDiaryInfoAsync(string filmIdOrSlug, string username, CancellationToken cancellationToken = default);

    Task MarkAsWatchedAsync(string filmSlug, string filmId, DateTime? date, bool liked,
        string? productionId = null, bool rewatch = false, double? rating = null,
        CancellationToken cancellationToken = default);

    Task PostReviewAsync(string filmSlug, string? reviewText, bool containsSpoilers = false,
        bool isRewatch = false, string? date = null, double? rating = null, int? tmdbId = null);

    /// <summary>
    /// Puts a review, and the rating when one is given, on the member's existing diary entry for
    /// this film dated <paramref name="diaryDate"/>, instead of logging another watch. Never logs
    /// a new entry itself: on <see cref="ReviewAttachResult.NoEntry"/> or
    /// <see cref="ReviewAttachResult.Unsupported"/> the caller decides what to post. The default is
    /// Unsupported, which is the website session's answer: the site flow it uses can only add
    /// entries.
    /// </summary>
    Task<ReviewAttachResult> AddReviewToDiaryEntryAsync(int tmdbId, DateTime diaryDate, string reviewText,
        bool containsSpoilers, double? rating)
        => Task.FromResult(ReviewAttachResult.Unsupported);

    /// <summary>
    /// Holds whatever keeps <see cref="AddReviewToDiaryEntryAsync"/> to one review at a time for
    /// this member and film, until the returned handle is disposed, so the entry a caller posts
    /// after <see cref="ReviewAttachResult.NoEntry"/> is covered as well. The default holds
    /// nothing and returns null: the website session never looks for an entry.
    /// </summary>
    Task<IDisposable?> HoldReviewLockAsync(int tmdbId) => Task.FromResult<IDisposable?>(null);

    Task<List<int>> GetWatchlistTmdbIdsAsync(string username, CancellationToken cancellationToken = default);

    Task<List<int>> GetDiaryTmdbIdsAsync(string username);

    Task<List<DiaryFilmEntry>> GetDiaryFilmEntriesAsync(string username, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the member's film rating (the one on the film page and profile, not a diary entry).
    /// <paramref name="rating"/> is Letterboxd half-stars, 0.5 to 5.0, already mapped by the caller
    /// with <see cref="Helpers.MapRating"/>; each implementation converts to its own wire scale.
    /// <paramref name="filmId"/> must come from this instance's <see cref="LookupFilmByTmdbIdAsync"/>,
    /// since the two implementations use different id forms. Letterboxd also marks a rated film
    /// watched, which removes it from the member's watchlist.
    /// </summary>
    Task SetFilmRatingAsync(string filmSlug, string filmId, double rating, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts <paramref name="rating"/> on the member's diary entries for this film dated
    /// <paramref name="diaryDate"/> that have no rating or still carry
    /// <paramref name="previousRating"/>, and returns how many it updated. A watch logged at
    /// playback stop is on the diary before the user rates the film, so without this the rating
    /// lands on the film alone and the entry shows no stars. <paramref name="filmId"/> must come
    /// from this instance's <see cref="LookupFilmByTmdbIdAsync"/>. The default updates nothing
    /// and returns 0: the website session cannot edit an existing entry.
    /// </summary>
    Task<int> RateDiaryEntriesAsync(string filmId, DateTime diaryDate, double rating, double? previousRating,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0);
}

/// <summary>Outcome of <see cref="ILetterboxdService.AddReviewToDiaryEntryAsync"/>.</summary>
public enum ReviewAttachResult
{
    /// <summary>This session cannot edit a diary entry. Nothing was changed.</summary>
    Unsupported = 0,

    /// <summary>The review is now on the existing entry.</summary>
    Attached,

    /// <summary>The member has no entry for the film on that date. Nothing was changed.</summary>
    NoEntry,

    /// <summary>Every entry for the film on that date already has a review, left as it is.</summary>
    AlreadyReviewed,
}
