using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LetterboxdSync;

public class LetterboxdApiClient : ILetterboxdService
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private string _cacheKey = string.Empty;
    private string _memberId = string.Empty;
    private string _accessToken = string.Empty;
    private string _refreshToken = string.Empty;
    private DateTime _expiresAtUtc = DateTime.MinValue;

    // Set when the session expired and could not be renewed; every later call then fails fast
    // with the same block, instead of a generic "not authenticated" the runner can't recognise.
    private bool _sessionExpired;

    // Set when a renewal ahead of expiry failed. The token still works until it expires, so the
    // client stops renewing ahead (each film would otherwise send another refused refresh) and
    // leaves the last attempt to the 401 path: at most two refresh requests per session.
    private bool _renewAheadFailed;

    /// <summary>
    /// A token this close to expiry is renewed before it is used. A run that paces its films
    /// (3-5 s each, plus the requests) outlasts the hour a token lives once it has a few hundred
    /// films to send, and every request after expiry would otherwise be refused with a 401.
    /// </summary>
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    // One renewal at a time per account: a refresh token may be single-use, so two clients
    // refreshing it at once could leave one of them with a refused refresh.
    // One entry per account and password, never pruned: bounded like TokenCache, which holds the same keys.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RenewLocks = new();

    /// <summary>
    /// How long a sign-in waits for a renewal of the same account already in progress. A run's
    /// renewal can sit out up to a minute of Retry-After under the lock, and a playback event or
    /// a review submit must not hang behind it. After this wait the sign-in takes the cached token
    /// if it has at least <see cref="MinAdoptLife"/> left (no request at all, while Letterboxd is
    /// rate limiting the account), and only otherwise uses a password grant.
    /// </summary>
    internal static readonly TimeSpan SignInLockWait = TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan MinAdoptLife = TimeSpan.FromSeconds(30);


    // Keyed by Helpers.TokenCacheKey (username + password hash): a caller that only knows the
    // username must never get, or refresh, another account's token.
    private static readonly ConcurrentDictionary<string, TokenInfo> TokenCache = new();

    // tmdbId -> film, shared across instances so later runs and other accounts skip the
    // request. Never shared with the scraper: FilmId here is the LID.
    // Kept for the process lifetime: it grows with the library at most, and a film Letterboxd
    // renames keeps its old slug until a restart.
    private static readonly ConcurrentDictionary<int, FilmResult> FilmCache = new();

    /// <summary>
    /// Test hook: forget cached lookups. With no ids it clears the whole cache; test classes that
    /// run in parallel with others pass the ids they use, so they never clear a cache another
    /// class is relying on.
    /// </summary>
    internal static void ResetFilmCacheForTesting(params int[] tmdbIds)
    {
        if (tmdbIds.Length == 0)
        {
            FilmCache.Clear();
            return;
        }

        foreach (var id in tmdbIds)
            FilmCache.TryRemove(id, out _);
    }

    // One process-wide client: a client per instance (one per sync, per account and per
    // dashboard request) opened a fresh connection pool and TLS handshake every time. The
    // default headers are the same for every account; the bearer token goes on each request.
    // The bounded connection lifetime keeps DNS changes visible.
    private static readonly HttpClient SharedHttp = WithDefaultHeaders(new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        // Shared by every account: a cookie one response set must never ride on another's request.
        UseCookies = false,
    }));

    private readonly bool _ownsHttp;

    public LetterboxdApiClient(ILogger logger, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _ownsHttp = handler != null;
        _http = handler != null ? WithDefaultHeaders(new HttpClient(handler)) : SharedHttp;
    }

    internal HttpClient HttpForTesting => _http;

    /// <summary>The signed-in member's id (an id, never a secret), for tests and the live suite's output.</summary>
    internal string MemberIdForTesting => _memberId;

    /// <summary>Test hook: put an entry in the shared token cache, as an older sign-in might have left it.</summary>
    internal static void SeedTokenCacheForTesting(string username, string password, TokenInfo info)
        => TokenCache[Helpers.TokenCacheKey(username, password)] = info;

    private static HttpClient WithDefaultHeaders(HttpClient http)
    {
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LetterboxdSync/1.6");
        return http;
    }

    public async Task AuthenticateAsync(string username, string password, string? rawCookies = null)
    {
        _cacheKey = Helpers.TokenCacheKey(username, password);
        // Start clean: nothing from an earlier sign-in of this client (possibly another account)
        // may survive into this one, least of all a member id.
        _accessToken = _refreshToken = _memberId = string.Empty;
        _expiresAtUtc = DateTime.MinValue;
        _sessionExpired = _renewAheadFailed = false;

        if (TokenCache.TryGetValue(_cacheKey, out var cached) && IsUsable(cached))
        {
            Adopt(cached);
            _logger.LogDebug("Reusing cached API token for {Username}", username);
            return;
        }

        // Try the refresh token, under the same per-account lock as a mid-run renewal: a refresh
        // token may be single-use, and a sync run of this account may be renewing right now.
        if (cached != null && !string.IsNullOrEmpty(cached.RefreshToken)
            && await TryRenewSessionAsync(cached.AccessToken, CancellationToken.None, SignInLockWait).ConfigureAwait(false))
        {
            _logger.LogDebug("Refreshed API token for {Username}", username);
            return;
        }

        // The renewal could not be done now (another one is sitting out a rate limit, or the
        // refresh token was refused) but the cached token still works for a while: use it rather
        // than send a password grant, which would likely meet the same rate limit. It is not
        // renewed ahead of expiry again; a 401 still renews once.
        if (TokenCache.TryGetValue(_cacheKey, out var current) && !string.IsNullOrEmpty(current.MemberId)
            && current.ExpiresAtUtc > DateTime.UtcNow + MinAdoptLife)
        {
            Adopt(current);
            _renewAheadFailed = true;
            _logger.LogDebug("Using the cached API token for {Username} until it runs out", username);
            return;
        }

        // Full password auth
        var body = $"grant_type=password&username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}";
        var response = await SendSignedAsync(HttpMethod.Post, "/auth/token", body, "application/x-www-form-urlencoded")
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new LetterboxdApiAuthException(response.StatusCode, $"Letterboxd API auth failed ({response.StatusCode}): {errorBody}");
        }

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        await CompleteSignInAsync(json).ConfigureAwait(false);

        _logger.LogInformation("Authenticated with Letterboxd API as {Username}", username);
    }

    public async Task<FilmResult> LookupFilmByTmdbIdAsync(int tmdbId, CancellationToken cancellationToken = default)
    {
        if (FilmCache.TryGetValue(tmdbId, out var cached))
            return cached;

        var response = await SendSignedAsync(HttpMethod.Get, "/films", queryParams: $"filmId=tmdb%3A{tmdbId}&perPage=1",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");

        if (items.GetArrayLength() == 0)
            throw new FilmNotFoundException(tmdbId, $"Film with TMDb ID {tmdbId} not found on Letterboxd");

        var film = items[0];
        var lid = film.GetProperty("id").GetString()!;
        var slug = ExtractSlugFromLink(film);

        var result = new FilmResult(slug, lid, null);
        FilmCache[tmdbId] = result;
        return result;
    }

    public async Task<DiaryInfo> GetDiaryInfoAsync(string filmIdOrSlug, string username, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        // filmIdOrSlug is the LID when coming from the API path
        var response = await SendSignedAsync(HttpMethod.Get, "/log-entries",
            queryParams: $"member={Uri.EscapeDataString(_memberId)}&film={Uri.EscapeDataString(filmIdOrSlug)}&perPage=1&sort=WhenAdded",
            authenticated: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        // A failed check is not "no entries": reading it that way logs the film again, a
        // duplicate whenever it was already on the diary. The caller records a retryable failure.
        if (!response.IsSuccessStatusCode)
            throw new DiaryCheckFailedException(
                $"Could not check the Letterboxd diary: returned {(int)response.StatusCode}",
                blocked: response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests);

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");

        if (items.GetArrayLength() == 0)
            return new DiaryInfo(null, false);

        var entry = items[0];
        DateTime? lastDate = null;
        if (entry.TryGetProperty("diaryDetails", out var details) &&
            details.TryGetProperty("diaryDate", out var dateStr))
        {
            if (DateTime.TryParse(dateStr.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                lastDate = parsed;
        }

        return new DiaryInfo(lastDate, true);
    }

    public async Task MarkAsWatchedAsync(string filmSlug, string filmId, DateTime? date, bool liked,
        string? productionId = null, bool rewatch = false, double? rating = null,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        var viewingDate = date ?? DateTime.Now;
        var bodyObj = new Dictionary<string, object>
        {
            ["filmId"] = filmId,
            ["diaryDetails"] = new Dictionary<string, object>
            {
                ["diaryDate"] = viewingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["rewatch"] = rewatch
            },
            ["like"] = liked,
            ["tags"] = Array.Empty<string>()
        };

        if (rating.HasValue)
            bodyObj["rating"] = rating.Value;

        var body = JsonSerializer.Serialize(bodyObj);

        var response = await SendSignedAsync(HttpMethod.Post, "/log-entries", body, "application/json", authenticated: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NoContent)
        {
            var errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new Exception($"Failed to log film: {response.StatusCode} {errorBody}");
        }
    }

    public async Task PostReviewAsync(string filmSlug, string? reviewText, bool containsSpoilers = false,
        bool isRewatch = false, string? date = null, double? rating = null, int? tmdbId = null)
    {
        EnsureAuthenticated();

        // The Letterboxd API /log-entries endpoint requires an LID, not a slug.
        // Resolve the LID via TMDb ID (the only identifier SyncHistory stores that the API accepts).
        if (!tmdbId.HasValue || tmdbId.Value <= 0)
            throw new Exception($"Cannot post review for {filmSlug} via the official API without a TMDb ID.");

        var film = await LookupFilmByTmdbIdAsync(tmdbId.Value).ConfigureAwait(false);
        var filmId = film.FilmId;
        var diaryDate = date ?? DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var bodyObj = new Dictionary<string, object>
        {
            ["filmId"] = filmId,
            ["diaryDetails"] = new Dictionary<string, object>
            {
                ["diaryDate"] = diaryDate,
                ["rewatch"] = isRewatch
            },
            ["like"] = false,
            ["tags"] = Array.Empty<string>()
        };

        if (!string.IsNullOrWhiteSpace(reviewText))
        {
            bodyObj["review"] = new Dictionary<string, object>
            {
                ["text"] = reviewText,
                ["containsSpoilers"] = containsSpoilers
            };
        }

        if (rating.HasValue)
            bodyObj["rating"] = rating.Value;

        var body = JsonSerializer.Serialize(bodyObj);

        var response = await SendSignedAsync(HttpMethod.Post, "/log-entries", body, "application/json", authenticated: true)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NoContent)
        {
            var errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new Exception($"Failed to post review: {response.StatusCode} {errorBody}");
        }

        if (!string.IsNullOrWhiteSpace(reviewText))
        {
            var posted = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            RememberPostedReview(filmId, diaryDate, PostedEntryId(posted));
        }
    }

    /// <summary>
    /// Takes the lock <see cref="AddReviewToDiaryEntryAsync"/> runs under and keeps it until the
    /// handle is disposed, so the caller's new entry after <see cref="ReviewAttachResult.NoEntry"/>
    /// is posted under it too. Without it two Jellyfin users of this account who both find no
    /// entry each post one.
    /// </summary>
    public async Task<IDisposable?> HoldReviewLockAsync(int tmdbId)
    {
        EnsureAuthenticated();

        var film = await LookupFilmByTmdbIdAsync(tmdbId).ConfigureAwait(false);
        var key = ReviewLockKey(_memberId, film.FilmId);
        if (_heldReviewLocks.Contains(key))
            return null;

        var held = await FilmSyncLock.AcquireAsync(key).ConfigureAwait(false);
        _heldReviewLocks.Add(key);
        return new HeldReviewLock(this, key, held);
    }

    // The review locks this client holds for its caller. A client serves one request at a time.
    private readonly HashSet<string> _heldReviewLocks = new(StringComparer.Ordinal);

    private sealed class HeldReviewLock : IDisposable
    {
        private readonly LetterboxdApiClient _client;
        private readonly string _key;
        private readonly IDisposable _held;
        private int _disposed;

        public HeldReviewLock(LetterboxdApiClient client, string key, IDisposable held)
        {
            _client = client;
            _key = key;
            _held = held;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _client._heldReviewLocks.Remove(_key);
            _held.Dispose();
        }
    }

    /// <summary>
    /// Finds the member's log entry for the film on <paramref name="diaryDate"/> and updates it
    /// with <c>PATCH /log-entry/{id}</c> (a LogEntryUpdateRequest carrying only <c>review</c> and,
    /// when given, <c>rating</c>), so the entry keeps its date, like and tags. An entry that
    /// already has a review is never overwritten.
    /// </summary>
    public async Task<ReviewAttachResult> AddReviewToDiaryEntryAsync(int tmdbId, DateTime diaryDate, string reviewText,
        bool containsSpoilers, double? rating)
    {
        EnsureAuthenticated();

        var film = await LookupFilmByTmdbIdAsync(tmdbId).ConfigureAwait(false);

        // One review at a time per member and film, from the read of the entries to the
        // remembering below. The caller's own lock is per Jellyfin user, and two users may share
        // this Letterboxd account: without this, both read "no review" and both send theirs.
        // A caller that holds it already (HoldReviewLockAsync) keeps it past this method.
        var lockKey = ReviewLockKey(_memberId, film.FilmId);
        using var reviewLock = _heldReviewLocks.Contains(lockKey)
            ? null
            : await FilmSyncLock.AcquireAsync(lockKey).ConfigureAwait(false);

        var onDate = await EntriesOnAsync(film.FilmId, diaryDate).ConfigureAwait(false);
        if (onDate.Count == 0)
        {
            // An entry this server posted with a review moments ago may not be listed yet. "No
            // entry" would make the caller post it a second time.
            if (WasJustPosted(film.FilmId, diaryDate))
                return ReviewAttachResult.AlreadyReviewed;

            // Diary reads lag writes: an entry the sync logged moments ago may not be listed yet,
            // and "no entry" makes the caller log a second one. Look once more before saying so.
            await Task.Delay(EntryReadRetryDelay).ConfigureAwait(false);
            onDate = await EntriesOnAsync(film.FilmId, diaryDate).ConfigureAwait(false);
            if (onDate.Count == 0)
                return ReviewAttachResult.NoEntry;
        }

        // The list lags writes the other way too: an entry reviewed moments ago can be listed
        // without its review, so an entry this server just reviewed counts as reviewed as well.
        var target = onDate.FirstOrDefault(e => !e.HasReview && !WasJustReviewed(e.Id));
        if (target == null)
            return ReviewAttachResult.AlreadyReviewed;

        var bodyObj = new Dictionary<string, object>
        {
            ["review"] = new Dictionary<string, object>
            {
                ["text"] = reviewText,
                ["containsSpoilers"] = containsSpoilers
            }
        };
        if (rating.HasValue)
            bodyObj["rating"] = rating.Value;

        var response = await SendSignedAsync(HttpMethod.Patch, $"/log-entry/{Uri.EscapeDataString(target.Id)}",
            JsonSerializer.Serialize(bodyObj), "application/json", authenticated: true).ConfigureAwait(false);

        // A failed reply can echo the review in whatever escaping Letterboxd chose, so the error
        // carries only the status.
        if (!response.IsSuccessStatusCode)
            throw new Exception($"Failed to add the review to the diary entry: {response.StatusCode}");

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        // A LogEntryUpdateResponse reports a refused field (a rating off the scale, say) as an
        // Error message in a 200 reply, the same shape as a film relationship update.
        var error = ExtractRelationshipUpdateError(json);
        if (error != null)
            throw new Exception($"Letterboxd refused the review update: {LetterboxdHttpClient.Truncate(LetterboxdDiary.WithoutReview(error, reviewText), 300)}");

        RememberReviewed(target.Id);
        return ReviewAttachResult.Attached;
    }

    /// <summary>The <see cref="FilmSyncLock"/> key for reviews of one film by one Letterboxd member.</summary>
    internal static string ReviewLockKey(string memberId, string filmLid) => $"review\n{memberId}\n{filmLid}";

    /// <summary>How long an entry this server put a review on counts as reviewed, whatever the list says.</summary>
    internal static readonly TimeSpan ReviewedMemory = TimeSpan.FromMinutes(2);

    // "memberId|entryId" -> when the entry stops being remembered. Shared across instances,
    // because each review request signs in with a client of its own.
    private static readonly ConcurrentDictionary<string, DateTime> JustReviewed = new();

    /// <summary>The clock this client reads the reviewed-entry memory with. Tests move it.</summary>
    internal Func<DateTime> ReviewedClock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Test hook: forget the entries of one member, so parallel test classes keep theirs.</summary>
    internal static void ResetReviewedMemoryForTesting(string memberId)
    {
        foreach (var key in JustReviewed.Keys.Where(k => k.StartsWith(memberId + "|", StringComparison.Ordinal)))
            JustReviewed.TryRemove(key, out _);
    }

    private string ReviewedKey(string entryId) => _memberId + "|" + entryId;

    private bool WasJustReviewed(string entryId)
        => JustReviewed.TryGetValue(ReviewedKey(entryId), out var until) && ReviewedClock() < until;

    private void RememberReviewed(string entryId)
    {
        var now = ReviewedClock();
        // Removed by key and value, so an entry another request has just remembered again stays.
        foreach (var expired in JustReviewed.Where(e => e.Value <= now))
            JustReviewed.TryRemove(expired);
        JustReviewed[ReviewedKey(entryId)] = now + ReviewedMemory;
    }

    private string PostedKey(string filmLid, string diaryDate) => _memberId + "|posted|" + filmLid + "|" + diaryDate;

    private bool WasJustPosted(string filmLid, DateTime diaryDate)
        => JustReviewed.TryGetValue(PostedKey(filmLid, diaryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), out var until)
            && ReviewedClock() < until;

    /// <summary>
    /// Remembers an entry just posted with a review: by film and date for while the list does not
    /// show it, and by id (when the reply had one) for while the list shows it without its review.
    /// </summary>
    private void RememberPostedReview(string filmLid, string diaryDate, string? entryId)
    {
        if (entryId != null)
            RememberReviewed(entryId);
        JustReviewed[PostedKey(filmLid, diaryDate)] = ReviewedClock() + ReviewedMemory;
    }

    /// <summary>The id of the LogEntry a <c>POST /log-entries</c> reply carries, or null.</summary>
    private static string? PostedEntryId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(id.GetString())
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The wait before reading a film's diary entries a second time. Tests shorten it.</summary>
    internal TimeSpan EntryReadRetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    private async Task<List<LogEntrySummary>> EntriesOnAsync(string filmLid, DateTime diaryDate)
        => (await GetMemberLogEntriesAsync(filmLid).ConfigureAwait(false))
            .Where(e => e.DiaryDate?.Date == diaryDate.Date)
            .ToList();

    /// <summary>One of the member's log entries for a film, as <c>GET /log-entries</c> lists it.</summary>
    internal sealed record LogEntrySummary(string Id, DateTime? DiaryDate, bool HasReview, double? Rating = null);

    /// <summary>
    /// The member's log entries for one film (<c>GET /log-entries?member=&amp;film=</c>), every
    /// page. A failed or incomplete read throws: reading it as "no entries" would log the film again.
    /// </summary>
    internal async Task<List<LogEntrySummary>> GetMemberLogEntriesAsync(string filmLid)
    {
        EnsureAuthenticated();

        var entries = new List<LogEntrySummary>();
        await ReadAllPagesAsync("/log-entries",
            $"member={Uri.EscapeDataString(_memberId)}&film={Uri.EscapeDataString(filmLid)}&perPage=100",
            "diary entries for this film",
            item =>
            {
                if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String
                    || string.IsNullOrEmpty(idEl.GetString()))
                    return;

                DateTime? date = null;
                if (item.TryGetProperty("diaryDetails", out var details) && details.ValueKind == JsonValueKind.Object
                    && details.TryGetProperty("diaryDate", out var dateEl) && dateEl.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(dateEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    date = parsed;

                // Any review object counts, even an empty one: an entry that has one is never written over.
                var hasReview = item.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object;
                double? rating = item.TryGetProperty("rating", out var ratingEl) && ratingEl.ValueKind == JsonValueKind.Number
                    ? ratingEl.GetDouble()
                    : null;
                entries.Add(new LogEntrySummary(idEl.GetString()!, date, hasReview, rating));
            }, CancellationToken.None).ConfigureAwait(false);

        return entries;
    }

    public async Task SetFilmRatingAsync(string filmSlug, string filmId, double rating, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["rating"] = rating });
        var response = await SendSignedAsync(HttpMethod.Patch, $"/film/{Uri.EscapeDataString(filmId)}/me", body, "application/json", authenticated: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new Exception($"Failed to rate {filmSlug}: {response.StatusCode} {LetterboxdHttpClient.Truncate(json, 300)}");

        // Business-rule rejections (e.g. InvalidRatingValue) come back as HTTP 200 with an
        // Error message, and the rating is left unchanged.
        var error = ExtractRelationshipUpdateError(json);
        if (error != null)
            throw new Exception($"Letterboxd rejected rating {rating} for {filmSlug}: {error}");
    }

    /// <summary>
    /// Puts <paramref name="rating"/> on the member's diary entries for the film dated
    /// <paramref name="diaryDate"/> that have no rating, or that carry
    /// <paramref name="previousRating"/> (the value this server last sent, so a changed rating
    /// follows). An entry rated anything else was rated on Letterboxd and is left alone. Each
    /// entry gets <c>PATCH /log-entry/{id}</c> with only <c>rating</c>, so its date, like, tags
    /// and review stay. The list is read a second time after <see cref="EntryReadRetryDelay"/>
    /// when nothing is on that date, because diary reads lag writes. Returns how many entries
    /// were updated.
    /// </summary>
    public async Task<int> RateDiaryEntriesAsync(string filmId, DateTime diaryDate, double rating, double? previousRating,
        CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();

        var onDate = await EntriesOnAsync(filmId, diaryDate).ConfigureAwait(false);
        if (onDate.Count == 0)
        {
            await Task.Delay(EntryReadRetryDelay, cancellationToken).ConfigureAwait(false);
            onDate = await EntriesOnAsync(filmId, diaryDate).ConfigureAwait(false);
        }

        var updated = 0;
        foreach (var entry in onDate.Where(e => e.Rating == null || (previousRating.HasValue && e.Rating == previousRating)))
        {
            if (entry.Rating == rating)
                continue;

            var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["rating"] = rating });
            var response = await SendSignedAsync(HttpMethod.Patch, $"/log-entry/{Uri.EscapeDataString(entry.Id)}",
                body, "application/json", authenticated: true).ConfigureAwait(false);

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new Exception($"Failed to rate the diary entry: {response.StatusCode} {LetterboxdHttpClient.Truncate(json, 300)}");

            // A LogEntryUpdateResponse reports a refused field as an Error message in a 200 reply.
            var error = ExtractRelationshipUpdateError(json);
            if (error != null)
                throw new Exception($"Letterboxd refused rating {rating} on the diary entry: {error}");

            updated++;
        }

        return updated;
    }

    /// <summary>
    /// First Error-type entry in a FilmRelationshipUpdateResponse's messages, as "code: title",
    /// or null when the update was accepted.
    /// </summary>
    internal static string? ExtractRelationshipUpdateError(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var message in messages.EnumerateArray())
            {
                if (message.TryGetProperty("type", out var type) && type.GetString() == "Error")
                {
                    var code = message.TryGetProperty("code", out var c) ? c.GetString() : null;
                    var title = message.TryGetProperty("title", out var t) ? t.GetString() : null;
                    return $"{code ?? "Error"}: {title}";
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    public async Task<List<int>> GetWatchlistTmdbIdsAsync(string username, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var tmdbIds = new List<int>();
        var seen = new HashSet<int>();

        await ReadAllPagesAsync($"/member/{Uri.EscapeDataString(_memberId)}/watchlist", "perPage=100", "watchlist",
            item =>
            {
                var tmdbId = ExtractTmdbId(item);
                if (tmdbId.HasValue && seen.Add(tmdbId.Value))
                    tmdbIds.Add(tmdbId.Value);
            }, cancellationToken).ConfigureAwait(false);

        return tmdbIds;
    }

    public async Task<List<int>> GetDiaryTmdbIdsAsync(string username)
    {
        var entries = await GetDiaryFilmEntriesAsync(username).ConfigureAwait(false);
        return entries.Select(e => e.TmdbId).ToList();
    }

    /// <summary>
    /// Returns every film the member has marked Watched on Letterboxd, including
    /// ones rated without a diary entry. Each entry includes the member's personal
    /// rating when set. Backed by /films?memberRelationship=Watched, which is a
    /// superset of /log-entries (the diary endpoint), so films you rated without
    /// logging a watch are also included.
    /// </summary>
    public async Task<List<DiaryFilmEntry>> GetDiaryFilmEntriesAsync(string username, CancellationToken cancellationToken = default)
    {
        EnsureAuthenticated();
        var entries = new List<DiaryFilmEntry>();
        var seen = new HashSet<int>();

        await ReadAllPagesAsync("/films",
            $"perPage=100&member={Uri.EscapeDataString(_memberId)}&memberRelationship=Watched&include=MemberRelationship",
            "watched films",
            item =>
            {
                var tmdbId = ExtractTmdbIdFromLinks(item);
                if (!tmdbId.HasValue || !seen.Add(tmdbId.Value)) return;

                double? rating = ExtractMemberRating(item);
                entries.Add(new DiaryFilmEntry(tmdbId.Value, rating));
            }, cancellationToken).ConfigureAwait(false);

        return entries;
    }

    // 200 pages of 100 is 20,000 films, far beyond any real watchlist or diary; the cap only
    // exists so a misbehaving API can never loop forever.
    private const int MaxPages = 200;

    /// <summary>
    /// Reads every page of a cursored Letterboxd list. Letterboxd paginates with an opaque
    /// cursor: each response's <c>next</c> value is sent back unchanged as the <c>cursor</c>
    /// request parameter. There is no offset parameter; an earlier version sent
    /// <c>start=N</c>, which the API ignores, so every "next page" request returned page one
    /// again and lists were silently cut at the first 100 items (issues #109 and #125).
    /// The list ends only when <c>next</c> is absent or null. Anything else that stops the
    /// read early (an empty or malformed page, an unrecognised <c>next</c>, a page with nothing
    /// new, a repeated cursor, or the page cap) throws instead of returning a partial list:
    /// callers treat the result as the complete list (watchlist sync reconciles the playlist
    /// to it), so a short list would quietly remove films, while a throw is logged by the
    /// caller and leaves everything as it was.
    /// </summary>
    private async Task ReadAllPagesAsync(string path, string baseQuery, string what, Action<JsonElement> onItem,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        var seenItemIds = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 0; page < MaxPages; page++)
        {
            var qp = cursor == null ? baseQuery : $"{baseQuery}&cursor={Uri.EscapeDataString(cursor)}";
            var response = await SendSignedAsync(HttpMethod.Get, path, queryParams: qp, authenticated: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                throw IncompleteRead(what, seenItemIds.Count, "a page with no list of items");

            var hasNext = root.TryGetProperty("next", out var nextEl) && nextEl.ValueKind != JsonValueKind.Null;
            if (hasNext && (nextEl.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(nextEl.GetString())))
                throw IncompleteRead(what, seenItemIds.Count, $"a next-page marker it could not read ({nextEl.ValueKind})");

            if (items.GetArrayLength() == 0)
            {
                if (hasNext)
                    throw IncompleteRead(what, seenItemIds.Count, "an empty page in the middle of the list");
                return;
            }

            var newItems = 0;
            foreach (var item in items.EnumerateArray())
            {
                // Letterboxd's own item id, present on every item whether or not it carries a
                // TMDb link, so it reliably tells a fresh page from a repeated one.
                var itemId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()
                    : null;
                if (itemId == null || seenItemIds.Add(itemId))
                    newItems++;
                onItem(item);
            }

            if (!hasNext)
                return;

            var next = nextEl.GetString()!;
            if (newItems == 0)
                throw IncompleteRead(what, seenItemIds.Count, "the same page again instead of the next one");
            if (!seenCursors.Add(next))
                throw IncompleteRead(what, seenItemIds.Count, "a next-page marker it had already followed");

            cursor = next;
        }

        throw IncompleteRead(what, seenItemIds.Count, $"more than {MaxPages} pages");
    }

    private static InvalidOperationException IncompleteRead(string what, int count, string reason)
        => new($"Could not read the whole Letterboxd {what}: after {count} items Letterboxd returned {reason}. Nothing was changed this run.");

    /// <summary>
    /// Pull TMDb ID from a FilmSummary's `links` array.
    /// FilmSummary uses `links: [{type:"tmdb", id:"123"}, ...]` rather than a
    /// nested `film` object with provider IDs (which is what /log-entries returns).
    /// Skips TV-show TMDb links: TMDb has separate ID namespaces for movies
    /// and TV, so e.g. tv/198102 (Hijack, BBC drama) collides with movie/198102
    /// (Cutie Honey Flash). The watchlist/diary syncs target movies only.
    /// </summary>
    internal static int? ExtractTmdbIdFromLinks(JsonElement film)
    {
        if (!film.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var link in links.EnumerateArray())
        {
            if (!link.TryGetProperty("type", out var type)) continue;
            if (!string.Equals(type.GetString(), "tmdb", StringComparison.OrdinalIgnoreCase)) continue;

            if (link.TryGetProperty("url", out var urlEl) &&
                urlEl.GetString() is string url &&
                url.Contains("/tv/", StringComparison.Ordinal))
                continue;

            if (!link.TryGetProperty("id", out var idEl)) continue;
            if (int.TryParse(idEl.GetString(), out var id)) return id;
        }
        return null;
    }

    /// <summary>
    /// Pull the member's personal rating from a FilmSummary returned with
    /// `include=MemberRelationship`. Lives at relationships[0].relationship.rating.
    /// </summary>
    internal static double? ExtractMemberRating(JsonElement film)
    {
        if (!film.TryGetProperty("relationships", out var rels) ||
            rels.ValueKind != JsonValueKind.Array || rels.GetArrayLength() == 0)
            return null;

        var first = rels[0];
        if (!first.TryGetProperty("relationship", out var rel)) return null;
        if (!rel.TryGetProperty("rating", out var ratingEl)) return null;
        if (ratingEl.ValueKind != JsonValueKind.Number) return null;

        return ratingEl.GetDouble();
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    // --- Test-only helpers (InternalsVisibleTo LetterboxdSync.Tests) ---

    /// <summary>
    /// Deletes every diary log entry the authenticated user has for the given film LID.
    /// Used by the integration test suite to clean up after a write so the test account
    /// stays predictable across runs. Best-effort: per-entry failures are swallowed and
    /// logged but the loop continues. Not on ILetterboxdService because production sync
    /// paths never want to delete user data.
    /// </summary>
    internal async Task DeleteAllLogEntriesForFilmAsync(string filmLid)
    {
        EnsureAuthenticated();

        var listResponse = await SendSignedAsync(HttpMethod.Get, "/log-entries",
            queryParams: $"member={Uri.EscapeDataString(_memberId)}&film={Uri.EscapeDataString(filmLid)}&perPage=50",
            authenticated: true).ConfigureAwait(false);

        if (!listResponse.IsSuccessStatusCode) return;

        var json = await listResponse.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return;

        // Throttle deletes so an account with accumulated residue (e.g. from a prior
        // run that died mid-cleanup) doesn't fire dozens of DELETEs back-to-back and
        // trip Letterboxd's rate limit, which would leave entries undeleted and pollute
        // future runs.
        var first = true;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl)) continue;
            var entryId = idEl.GetString();
            if (string.IsNullOrEmpty(entryId)) continue;

            if (!first)
                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            first = false;

            try
            {
                // Letterboxd splits the resource path: /log-entries (collection, GET/POST)
                // vs /log-entry/{id} (individual, GET/PATCH/DELETE). Plural-DELETE returns 404.
                var del = await SendSignedAsync(HttpMethod.Delete,
                    $"/log-entry/{Uri.EscapeDataString(entryId)}", authenticated: true)
                    .ConfigureAwait(false);
                if (!del.IsSuccessStatusCode)
                    _logger.LogWarning("Cleanup: DELETE /log-entry/{Id} returned {Status}", entryId, del.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Cleanup: DELETE /log-entry/{Id} threw: {Message}", entryId, ex.Message);
            }
        }
    }

    // --- Private helpers ---

    /// <summary>
    /// Sends a signed request. A 429 is retried once after its Retry-After (at most
    /// <see cref="RetryAfterLimit.Max"/>; longer, the 429 is returned and the caller fails the
    /// item). The retry is signed afresh, since the signature covers the nonce and timestamp.
    /// <paramref name="cancellationToken"/> cancels that wait and a read in flight, never a write
    /// already sent, which may have landed.
    /// An authenticated request renews the session first when the token is within
    /// <see cref="RenewBefore"/> of expiry, and renews and resends once when refused with a 401.
    /// A 401 that renewal cannot fix ends the session for this client:
    /// <see cref="LetterboxdSessionExpiredException"/>, now and on every later call.
    /// </summary>
    private async Task<HttpResponseMessage> SendSignedAsync(HttpMethod method, string path,
        string? body = null, string? contentType = null, string? queryParams = null, bool authenticated = false,
        CancellationToken cancellationToken = default, bool renewSession = true)
    {
        var renew = authenticated && renewSession;
        // Checked here as well as in EnsureAuthenticated: a method can pass that check and then
        // make several requests (paged reads, the review lookup), and the session can end between them.
        if (renew && _sessionExpired)
            throw new LetterboxdSessionExpiredException();
        // Another client of this account already renewed: take its token instead of sending a
        // request with this one that would only be refused.
        if (renew && TokenCache.TryGetValue(_cacheKey, out var newer) && newer.AccessToken != _accessToken && IsUsable(newer))
            Adopt(newer);
        if (renew && !_renewAheadFailed && _expiresAtUtc <= DateTime.UtcNow + RenewBefore
            && !await TryRenewSessionAsync(_accessToken, cancellationToken).ConfigureAwait(false))
            _renewAheadFailed = true;

        var response = await SendWithRateLimitRetryAsync(method, path, body, contentType, queryParams, authenticated,
            cancellationToken).ConfigureAwait(false);
        if (!renew || response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        // Refused although the token looked current (revoked early, or the clock is off). A 401
        // means Letterboxd did not act on the request, so sending it again cannot duplicate a write.
        response.Dispose();
        if (await TryRenewSessionAsync(_accessToken, cancellationToken).ConfigureAwait(false))
        {
            response = await SendWithRateLimitRetryAsync(method, path, body, contentType, queryParams, authenticated,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;
            response.Dispose();
        }

        ExpireSession();
        throw new LetterboxdSessionExpiredException();
    }

    /// <summary>
    /// Renews the session with the refresh token, or adopts a token another client of the same
    /// account renewed while this one waited for the lock. Returns false on failure, leaving the
    /// client's state as it was: the caller sends with the token it has, and a 401 then ends in
    /// <see cref="LetterboxdSessionExpiredException"/>. Only cancellation throws: of the lock wait,
    /// or of a 429's Retry-After wait (a 429 means the refresh token was not spent). A refresh
    /// request already sent is never cancelled, since Letterboxd may have spent the old refresh
    /// token, so its reply is always read rather than dropped.
    /// The password is not kept, so a refused refresh token is not followed by a full sign-in;
    /// the next run signs in again, through the auth breaker like any sign-in. A refresh token
    /// Letterboxd refuses (400 or 401) is dropped from the shared cache, so other clients of the account do not
    /// send it again. <paramref name="lockWait"/> bounds the wait for the lock (a sign-in passes
    /// <see cref="SignInLockWait"/>); when it runs out, this returns false.
    /// </summary>
    private async Task<bool> TryRenewSessionAsync(string staleToken, CancellationToken cancellationToken,
        TimeSpan? lockWait = null)
    {
        if (string.IsNullOrEmpty(_cacheKey))
            return false;

        var gate = RenewLocks.GetOrAdd(_cacheKey, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(lockWait ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug("Another renewal of this Letterboxd account is still running; signing in with the password");
            return false;
        }

        TokenInfo? cached = null;
        try
        {
            TokenCache.TryGetValue(_cacheKey, out cached);
            if (cached != null && cached.AccessToken != staleToken && IsUsable(cached))
            {
                Adopt(cached);
                return true;
            }

            // The refresh token and the member id come from the same place, so a renewal can
            // never pair one account's token with another's member id. A cached entry always
            // carries its member id. The member id of an account never changes, so a renewal keeps
            // it instead of asking /me again: one request fewer, and no way to end up with a token
            // but no member id.
            var fromCache = !string.IsNullOrEmpty(cached?.RefreshToken);
            var refreshToken = fromCache ? cached!.RefreshToken : _refreshToken;
            var memberId = fromCache ? cached!.MemberId : _memberId;
            if (string.IsNullOrEmpty(refreshToken))
                return false;

            cancellationToken.ThrowIfCancellationRequested();
            await RefreshTokenAsync(refreshToken, memberId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Renewed the Letterboxd API session");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Sanitized like every sign-in error: a token reply must never reach the log.
            _logger.LogWarning("Could not renew the Letterboxd API session: {Message}", AuthBreaker.Sanitize(ex.Message));
            // Only a refused grant (400 invalid_grant, or 401) says the refresh token is dead; a 403
            // is a block in front of the API, and a 429 means the token was not spent.
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized })
                ForgetRefusedRefreshToken(cached);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Letterboxd refused the refresh token: keep the cached access token (it works until it
    /// runs out) but drop the refresh token from the cache and this client, so neither this client
    /// nor a new sign-in of the account sends it again. Never touches a newer entry another
    /// client cached in the meantime.
    /// </summary>
    private void ForgetRefusedRefreshToken(TokenInfo? cached)
    {
        _refreshToken = string.Empty;
        if (cached != null && !string.IsNullOrEmpty(cached.RefreshToken))
            TokenCache.TryUpdate(_cacheKey, cached with { RefreshToken = string.Empty }, cached);
    }

    // An entry is only ever stored with its member id, but one without it is never used: every
    // member-scoped call would send "member=" and get a 404.
    private static bool IsUsable(TokenInfo t)
        => t.ExpiresAtUtc > DateTime.UtcNow + RenewBefore && !string.IsNullOrEmpty(t.MemberId);

    private void Adopt(TokenInfo cached)
    {
        _accessToken = cached.AccessToken;
        _refreshToken = cached.RefreshToken;
        _expiresAtUtc = cached.ExpiresAtUtc;
        _memberId = cached.MemberId;
        _sessionExpired = false;
        _renewAheadFailed = false;
    }

    private async Task<HttpResponseMessage> SendWithRateLimitRetryAsync(HttpMethod method, string path,
        string? body, string? contentType, string? queryParams, bool authenticated, CancellationToken cancellationToken)
    {
        var sendToken = method == HttpMethod.Get ? cancellationToken : CancellationToken.None;
        var response = await SendSignedOnceAsync(method, path, body, contentType, queryParams, authenticated, sendToken)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return response;

        var wait = RetryAfterLimit.Wait(response.Headers.RetryAfter);
        if (wait == null)
        {
            _logger.LogWarning("Letterboxd API rate limited {Path} for longer than {Max}s, not retrying",
                path, RetryAfterLimit.Max.TotalSeconds);
            return response;
        }

        _logger.LogWarning("Letterboxd API rate limited, waiting {Seconds}s", wait.Value.TotalSeconds);
        response.Dispose();
        await Task.Delay(wait.Value, cancellationToken).ConfigureAwait(false);
        return await SendSignedOnceAsync(method, path, body, contentType, queryParams, authenticated, sendToken)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendSignedOnceAsync(HttpMethod method, string path,
        string? body, string? contentType, string? queryParams, bool authenticated, CancellationToken cancellationToken)
    {
        var nonce = Guid.NewGuid().ToString();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        var url = $"{LetterboxdApiConstants.BaseUrl}{path}?apikey={LetterboxdApiConstants.ApiKey}&nonce={nonce}&timestamp={timestamp}";
        if (!string.IsNullOrEmpty(queryParams))
            url = $"{LetterboxdApiConstants.BaseUrl}{path}?{queryParams}&apikey={LetterboxdApiConstants.ApiKey}&nonce={nonce}&timestamp={timestamp}";

        var bodyStr = body ?? string.Empty;
        var sigInput = $"{method.Method}\0{url}\0{bodyStr}";
        var signature = ComputeHmacSha256(LetterboxdApiConstants.ApiSecret, sigInput);

        url += $"&signature={signature}";

        using var request = new HttpRequestMessage(method, url);

        if (authenticated && !string.IsNullOrEmpty(_accessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        if (body != null && contentType != null)
            request.Content = new StringContent(body, Encoding.UTF8, contentType);

        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static string ComputeHmacSha256(string secret, string message)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Takes the token from an /auth/token reply, reads the member id with it, and only then
    /// caches the pair. Caching the token first left a window (and, if /me failed, an hour) in
    /// which another sign-in of the same account reused it with no member id, so its diary reads
    /// sent "member=" and Letterboxd answered 404.
    /// </summary>
    private async Task CompleteSignInAsync(string tokenJson, string? knownMemberId = null)
    {
        string refreshToken;
        int expiresIn;
        using (var doc = JsonDocument.Parse(tokenJson))
        {
            var root = doc.RootElement;
            _accessToken = root.GetProperty("access_token").GetString()!;
            refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;
            expiresIn = root.TryGetProperty("expires_in", out var ei) ? ei.GetInt32() : 3600;
        }

        _refreshToken = refreshToken;
        _expiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn);
        _sessionExpired = false;
        _renewAheadFailed = false;
        if (!string.IsNullOrEmpty(knownMemberId))
        {
            _memberId = knownMemberId;
        }
        else
        {
            _memberId = string.Empty;
            await FetchMemberIdAsync().ConfigureAwait(false);
        }

        TokenCache[_cacheKey] = new TokenInfo(_accessToken, refreshToken, _expiresAtUtc, _memberId);
    }

    private async Task RefreshTokenAsync(string refreshToken, string? knownMemberId = null,
        CancellationToken cancellationToken = default)
    {
        var body = $"grant_type=refresh_token&refresh_token={Uri.EscapeDataString(refreshToken)}";
        // A POST: the token cancels only a 429 wait, never the request itself.
        var response = await SendSignedAsync(HttpMethod.Post, "/auth/token", body, "application/x-www-form-urlencoded",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        await CompleteSignInAsync(json, knownMemberId).ConfigureAwait(false);
    }

    private async Task FetchMemberIdAsync()
    {
        // Part of a sign-in already: a 401 here must fail it, not start a renewal.
        var response = await SendSignedAsync(HttpMethod.Get, "/me", authenticated: true, renewSession: false)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var memberId = doc.RootElement.GetProperty("member").GetProperty("id").GetString();
        if (string.IsNullOrEmpty(memberId))
            throw new InvalidOperationException("Letterboxd's /me reply had no member id.");
        _memberId = memberId;
    }

    /// <summary>
    /// Ends this client's session after a 401 that renewal could not fix: drops its token from
    /// the shared cache (never a newer one another client cached) so the next run signs in
    /// afresh, and makes every later call throw <see cref="LetterboxdSessionExpiredException"/>.
    /// </summary>
    private void ExpireSession()
    {
        if (TokenCache.TryGetValue(_cacheKey, out var cached) && cached.AccessToken == _accessToken
            && TokenCache.TryRemove(new KeyValuePair<string, TokenInfo>(_cacheKey, cached)))
            _logger.LogWarning("Letterboxd API session expired and could not be renewed; dropped the cached token");
        else
            _logger.LogWarning("Letterboxd API session expired and could not be renewed");
        _accessToken = string.Empty;
        _refreshToken = string.Empty;
        _sessionExpired = true;
    }

    private void EnsureAuthenticated()
    {
        if (_sessionExpired)
            throw new LetterboxdSessionExpiredException();
        if (string.IsNullOrEmpty(_accessToken))
            throw new InvalidOperationException("Not authenticated. Call AuthenticateAsync first.");
        // Every member-scoped call needs it; without it Letterboxd answers "member=" with a 404.
        if (string.IsNullOrEmpty(_memberId))
            throw new InvalidOperationException("Signed in to Letterboxd without a member id. Call AuthenticateAsync again.");
    }

    private static string ExtractSlugFromLink(JsonElement film)
    {
        if (film.TryGetProperty("links", out var links))
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.TryGetProperty("type", out var type) && type.GetString() == "letterboxd" &&
                    link.TryGetProperty("url", out var url))
                {
                    var urlStr = url.GetString() ?? string.Empty;
                    // https://letterboxd.com/film/fight-club/ -> fight-club
                    var parts = urlStr.TrimEnd('/').Split('/');
                    return parts.Length > 0 ? parts[^1] : string.Empty;
                }
            }
        }

        // Fallback: extract from top-level link property
        if (film.TryGetProperty("link", out var directLink))
        {
            var urlStr = directLink.GetString() ?? string.Empty;
            var parts = urlStr.TrimEnd('/').Split('/');
            return parts.Length > 0 ? parts[^1] : string.Empty;
        }

        return string.Empty;
    }

    private static int? ExtractTmdbId(JsonElement film) => ExtractTmdbIdFromLinks(film);

    internal record TokenInfo(string AccessToken, string RefreshToken, DateTime ExpiresAtUtc, string MemberId);
}
