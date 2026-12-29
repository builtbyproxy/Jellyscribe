using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LetterboxdSync.Tests;

/// <summary>
/// LetterboxdApiClient.AddReviewToDiaryEntryAsync: a review of a film already on the diary goes
/// onto that entry with PATCH /log-entry/{id}, never as a second POST /log-entries. The mocked
/// replies follow the shapes the live test (Integration/ReviewExistingEntryLiveTests) reads back:
/// GET /log-entries lists LogEntry objects with diaryDetails.diaryDate as yyyy-MM-dd and an
/// optional review object; PATCH answers with a LogEntryUpdateResponse (data + messages).
/// </summary>
public class ApiClientReviewExistingEntryTests
{
    // Distinct from every other test's TMDb ids: the film lookup cache is process-wide.
    private const int TmdbId = 389;
    private const string Lid = "2b8k";
    private static readonly DateTime Watched = new(2024, 3, 9);

    private sealed record Sent(HttpMethod Method, string Path, string Query, string? Body);

    private static string Entry(string id, string date, string? reviewLbml = null, double? rating = null)
    {
        var entry = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = "12 Angry Men",
            ["film"] = new { id = Lid, name = "12 Angry Men" },
            ["diaryDetails"] = new { diaryDate = date, rewatch = false },
            ["like"] = false,
            ["whenCreated"] = date + "T20:00:00Z",
        };
        if (reviewLbml != null)
            entry["review"] = new { lbml = reviewLbml, text = $"<p>{reviewLbml}</p>", containsSpoilers = false, spoilersLocked = false, moderated = false };
        if (rating.HasValue)
            entry["rating"] = rating.Value;
        return JsonSerializer.Serialize(entry);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    private static async Task<(LetterboxdApiClient Client, List<Sent> Sent)> ClientAsync(
        string[] entries, HttpStatusCode listStatus = HttpStatusCode.OK, Func<string, HttpResponseMessage>? patch = null,
        bool keepReviewedMemory = false, Func<string, HttpResponseMessage>? post = null)
    {
        LetterboxdApiClient.ResetFilmCacheForTesting(TmdbId);
        // Each test starts with no remembered reviews. A test that needs a second client of the
        // same account passes keepReviewedMemory.
        if (!keepReviewedMemory)
            LetterboxdApiClient.ResetReviewedMemoryForTesting("mock-member");
        var sent = new List<Sent>();
        var handler = ApiTestHelpers.CreateAuthenticatedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content?.ReadAsStringAsync().Result;
            if (path.EndsWith("/films", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    items = new[]
                    {
                        new
                        {
                            id = Lid,
                            name = "12 Angry Men",
                            links = new[] { new { type = "letterboxd", id = Lid, url = "https://letterboxd.com/film/12-angry-men/" } }
                        }
                    }
                }));
            if (path.EndsWith("/auth/token", StringComparison.Ordinal) || path.EndsWith("/me", StringComparison.Ordinal))
                return null;

            sent.Add(new Sent(request.Method, path, request.RequestUri.Query, body));
            if (path.EndsWith("/log-entries", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                return Json(listStatus, listStatus == HttpStatusCode.OK ? $"{{\"items\":[{string.Join(',', entries)}]}}" : "{}");
            if (path.Contains("/log-entry/", StringComparison.Ordinal) && request.Method == HttpMethod.Patch)
                return patch?.Invoke(body!) ?? Json(HttpStatusCode.OK, $"{{\"data\":{entries.Last()},\"messages\":[]}}");
            if (path.EndsWith("/log-entries", StringComparison.Ordinal) && request.Method == HttpMethod.Post && post != null)
                return post(body!);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new LetterboxdApiClient(NullLogger.Instance, handler) { EntryReadRetryDelay = TimeSpan.Zero };
        await client.AuthenticateAsync("review-existing-user", "pass");
        return (client, sent);
    }

    [Fact]
    public async Task EntryOnThatDate_IsPatchedWithTheReviewAndRating_AndNothingIsLogged()
    {
        var (client, sent) = await ClientAsync(new[]
        {
            Entry("newer", "2025-01-02"),
            Entry("ours", "2024-03-09", rating: 3.0),
        });
        using var owned = client;

        var result = await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "A tense room.", containsSpoilers: true, rating: 4.5);

        Assert.Equal(ReviewAttachResult.Attached, result);
        var list = sent.Single(s => s.Method == HttpMethod.Get);
        Assert.Contains("member=mock-member", list.Query);
        Assert.Contains($"film={Lid}", list.Query);

        var patch = Assert.Single(sent, s => s.Method == HttpMethod.Patch);
        Assert.EndsWith("/log-entry/ours", patch.Path);
        using var doc = JsonDocument.Parse(patch.Body!);
        var root = doc.RootElement;
        Assert.Equal("A tense room.", root.GetProperty("review").GetProperty("text").GetString());
        Assert.True(root.GetProperty("review").GetProperty("containsSpoilers").GetBoolean());
        Assert.Equal(4.5, root.GetProperty("rating").GetDouble());
        // Only the review and rating change: the entry keeps its date, like and tags.
        Assert.Equal(new[] { "rating", "review" }, root.EnumerateObject().Select(p => p.Name).OrderBy(n => n));
        Assert.DoesNotContain(sent, s => s.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task NoRating_LeavesTheEntrysRatingOutOfTheUpdate()
    {
        var (client, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09", rating: 3.0) });
        using var owned = client;

        await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words only.", false, rating: null);

        using var doc = JsonDocument.Parse(Assert.Single(sent, s => s.Method == HttpMethod.Patch).Body!);
        Assert.False(doc.RootElement.TryGetProperty("rating", out _));
    }

    [Fact]
    public async Task NoEntryOnThatDate_ChangesNothing()
    {
        var (client, sent) = await ClientAsync(new[] { Entry("other", "2024-03-10") });
        using var owned = client;

        var result = await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "A tense room.", false, 4.0);

        Assert.Equal(ReviewAttachResult.NoEntry, result);
        // Read twice, since diary reads lag writes, before answering that there is none.
        Assert.Equal(2, sent.Count(s => s.Method == HttpMethod.Get));
        Assert.DoesNotContain(sent, s => s.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task AnEntryNotListedYet_IsFoundOnTheSecondRead()
    {
        LetterboxdApiClient.ResetFilmCacheForTesting(TmdbId);
        var reads = 0;
        var patched = new List<string>();
        var handler = ApiTestHelpers.CreateAuthenticatedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/films", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, "{\"items\":[{\"id\":\"" + Lid + "\",\"name\":\"12 Angry Men\",\"links\":[]}]}");
            if (path.EndsWith("/log-entries", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, ++reads == 1 ? "{\"items\":[]}" : "{\"items\":[" + Entry("fresh", "2024-03-09") + "]}");
            if (request.Method == HttpMethod.Patch)
            {
                patched.Add(path);
                return Json(HttpStatusCode.OK, "{\"data\":{},\"messages\":[]}");
            }
            return null;
        });
        using var client = new LetterboxdApiClient(NullLogger.Instance, handler) { EntryReadRetryDelay = TimeSpan.Zero };
        await client.AuthenticateAsync("review-existing-user", "pass");

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, null));
        Assert.EndsWith("/log-entry/fresh", Assert.Single(patched));
    }

    [Fact]
    public async Task EntryWithAReview_IsNeverOverwritten()
    {
        var (client, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09", reviewLbml: "Written on Letterboxd.") });
        using var owned = client;

        var result = await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "A tense room.", false, 4.0);

        Assert.Equal(ReviewAttachResult.AlreadyReviewed, result);
        Assert.DoesNotContain(sent, s => s.Method != HttpMethod.Get);
    }

    // The entry list lags writes: these tests keep listing the entry without the review that
    // was just added, as Letterboxd did in the weekly live check of 2026-12-15.
    [Fact]
    public async Task SecondReview_WhileTheListStillShowsNoReview_IsRefused_AndNothingIsSent()
    {
        var (client, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var owned = client;

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, 4.0));
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));

        Assert.Contains("First.", Assert.Single(sent, s => s.Method == HttpMethod.Patch).Body);
    }

    [Fact]
    public async Task SecondReview_FromAnotherClientOfTheAccount_IsRefusedToo()
    {
        var (first, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var ownedFirst = first;
        Assert.Equal(ReviewAttachResult.Attached, await first.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));

        var (second, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09") }, keepReviewedMemory: true);
        using var ownedSecond = second;

        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await second.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));
        Assert.DoesNotContain(sent, s => s.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task TwoEntriesOnThatDate_TheOneJustReviewedIsSkipped()
    {
        var (client, sent) = await ClientAsync(new[] { Entry("first", "2024-03-09"), Entry("second", "2024-03-09") });
        using var owned = client;

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "One.", false, null));
        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Two.", false, null));
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Three.", false, null));

        Assert.Equal(new[] { "/log-entry/first", "/log-entry/second" },
            sent.Where(s => s.Method == HttpMethod.Patch).Select(s => s.Path[s.Path.IndexOf("/log-entry/", StringComparison.Ordinal)..]));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{}")]
    [InlineData(HttpStatusCode.OK, "{\"data\":{},\"messages\":[{\"type\":\"Error\",\"code\":\"InvalidRatingValue\",\"title\":\"no\"}]}")]
    public async Task UpdateLetterboxdDidNotAccept_LeavesTheEntryOpenForARetry(HttpStatusCode status, string reply)
    {
        var fail = true;
        var (client, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09") },
            patch: _ => fail ? Json(status, reply) : null!);
        using var owned = client;

        await Assert.ThrowsAnyAsync<Exception>(() => client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, 4.0));
        fail = false;

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, 4.0));
        Assert.Equal(2, sent.Count(s => s.Method == HttpMethod.Patch));
    }

    [Fact]
    public async Task AfterTheMemoryRunsOut_TheListDecidesAgain()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var (client, sent) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var owned = client;
        client.ReviewedClock = () => now;
        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));

        now += LetterboxdApiClient.ReviewedMemory - TimeSpan.FromSeconds(1);
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));

        now += TimeSpan.FromSeconds(1);
        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Third.", false, null));
        Assert.Equal(2, sent.Count(s => s.Method == HttpMethod.Patch));
    }

    // Two Jellyfin users can share one Letterboxd account, and each review request has a client
    // of its own. The first update is held open here, as a slow reply from Letterboxd would.
    [Fact]
    public async Task TwoClientsOfOneAccount_ReviewingTogether_SendOneUpdate_AndTheSecondIsRefused()
    {
        using var firstIsUpdating = new SemaphoreSlim(0);
        using var letFirstFinish = new ManualResetEventSlim();
        var updates = 0;
        HttpResponseMessage Held(string _)
        {
            Interlocked.Increment(ref updates);
            firstIsUpdating.Release();
            Assert.True(letFirstFinish.Wait(TimeSpan.FromSeconds(30)));
            return null!; // null: ClientAsync answers with its default accepted reply
        }

        var (first, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") }, patch: Held);
        using var ownedFirst = first;
        var (second, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") }, patch: Held);
        using var ownedSecond = second;

        var one = Task.Run(() => first.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));
        Assert.True(await firstIsUpdating.WaitAsync(TimeSpan.FromSeconds(30)));
        var two = Task.Run(() => second.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));

        // The second has had time to read the list and send its update, had nothing stopped it.
        await Task.Delay(300);
        Assert.False(two.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref updates));

        letFirstFinish.Set();
        Assert.Equal(ReviewAttachResult.Attached, await one);
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await two);
        Assert.Equal(1, Volatile.Read(ref updates));
    }

    [Fact]
    public async Task TwoClientsOfOneAccount_WhenTheFirstUpdateFails_TheSecondIsSent()
    {
        using var firstIsUpdating = new SemaphoreSlim(0);
        using var letFirstFinish = new ManualResetEventSlim();

        var (first, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") }, patch: _ =>
        {
            firstIsUpdating.Release();
            Assert.True(letFirstFinish.Wait(TimeSpan.FromSeconds(30)));
            return Json(HttpStatusCode.InternalServerError, "{}");
        });
        using var ownedFirst = first;
        var (second, secondSent) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var ownedSecond = second;

        var one = Task.Run(() => first.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));
        Assert.True(await firstIsUpdating.WaitAsync(TimeSpan.FromSeconds(30)));
        var two = Task.Run(() => second.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));

        // The second waits for the first to end before it reads or sends anything.
        await Task.Delay(300);
        Assert.False(two.IsCompleted);
        Assert.DoesNotContain(secondSent, s => s.Method == HttpMethod.Patch);

        letFirstFinish.Set();
        Assert.Contains("Failed to add the review", (await Assert.ThrowsAnyAsync<Exception>(() => one)).Message);
        Assert.Equal(ReviewAttachResult.Attached, await two);
        Assert.Contains("Second.", Assert.Single(secondSent, s => s.Method == HttpMethod.Patch).Body);
    }

    [Fact]
    public async Task AReviewWaits_OnlyForReviewsOfTheSameFilmByTheSameMember()
    {
        var (client, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var owned = client;

        // Another film and another member are being reviewed: neither is waited for.
        using (await FilmSyncLock.AcquireAsync(LetterboxdApiClient.ReviewLockKey("mock-member", "another-film")))
        using (await FilmSyncLock.AcquireAsync(LetterboxdApiClient.ReviewLockKey("another-member", Lid)))
            Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));

        LetterboxdApiClient.ResetReviewedMemoryForTesting("mock-member");
        Task<ReviewAttachResult> waiting;
        using (await FilmSyncLock.AcquireAsync(LetterboxdApiClient.ReviewLockKey("mock-member", Lid)))
        {
            waiting = Task.Run(() => client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Again.", false, null));
            await Task.Delay(300);
            Assert.False(waiting.IsCompleted);
        }

        Assert.Equal(ReviewAttachResult.Attached, await waiting);
    }

    // What POST Review does with a client: hold the member lock, look for the entry, and post a
    // new one on the viewing date when Letterboxd lists none.
    private static async Task<ReviewAttachResult> ReviewAsTheControllerDoesAsync(LetterboxdApiClient client, string text)
    {
        using var held = await client.HoldReviewLockAsync(TmdbId);
        var outcome = await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, text, false, null);
        if (outcome == ReviewAttachResult.NoEntry)
            await client.PostReviewAsync("12-angry-men", text, false, false, "2024-03-09", null, TmdbId);
        return outcome;
    }

    [Fact]
    public async Task TwoClientsOfOneAccount_ReviewingAnUnlistedViewingTogether_PostOneEntry()
    {
        // Issue #220: both found no entry, and both posted a new one. The list never shows the
        // new entry here, as when Letterboxd's reads lag the write.
        using var firstIsPosting = new SemaphoreSlim(0);
        using var letFirstFinish = new ManualResetEventSlim();
        var posts = 0;
        HttpResponseMessage Held(string _)
        {
            Interlocked.Increment(ref posts);
            firstIsPosting.Release();
            Assert.True(letFirstFinish.Wait(TimeSpan.FromSeconds(30)));
            return Json(HttpStatusCode.OK, Entry("new", "2024-03-09", reviewLbml: "First."));
        }

        var (first, _) = await ClientAsync(Array.Empty<string>(), post: Held);
        using var ownedFirst = first;
        var (second, secondSent) = await ClientAsync(Array.Empty<string>(), post: Held, keepReviewedMemory: true);
        using var ownedSecond = second;

        var one = Task.Run(() => ReviewAsTheControllerDoesAsync(first, "First."));
        Assert.True(await firstIsPosting.WaitAsync(TimeSpan.FromSeconds(30)));
        var two = Task.Run(() => ReviewAsTheControllerDoesAsync(second, "Second."));

        // The second has had time to read the list and post, had nothing stopped it.
        await Task.Delay(300);
        Assert.False(two.IsCompleted);
        Assert.Empty(secondSent);

        letFirstFinish.Set();
        Assert.Equal(ReviewAttachResult.NoEntry, await one);
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await two);
        Assert.Equal(1, Volatile.Read(ref posts));
        // The remembered post also spares the second read of the list.
        Assert.Single(secondSent, s => s.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task TwoClientsOfOneAccount_WhenTheFirstPostFails_TheSecondIsPosted()
    {
        using var firstIsPosting = new SemaphoreSlim(0);
        using var letFirstFinish = new ManualResetEventSlim();

        var (first, _) = await ClientAsync(Array.Empty<string>(), post: _ =>
        {
            firstIsPosting.Release();
            Assert.True(letFirstFinish.Wait(TimeSpan.FromSeconds(30)));
            return Json(HttpStatusCode.InternalServerError, "{}");
        });
        using var ownedFirst = first;
        var (second, secondSent) = await ClientAsync(Array.Empty<string>(), keepReviewedMemory: true,
            post: _ => Json(HttpStatusCode.OK, Entry("new", "2024-03-09", reviewLbml: "Second.")));
        using var ownedSecond = second;

        var one = Task.Run(() => ReviewAsTheControllerDoesAsync(first, "First."));
        Assert.True(await firstIsPosting.WaitAsync(TimeSpan.FromSeconds(30)));
        var two = Task.Run(() => ReviewAsTheControllerDoesAsync(second, "Second."));

        await Task.Delay(300);
        Assert.False(two.IsCompleted);

        letFirstFinish.Set();
        Assert.Contains("Failed to post review", (await Assert.ThrowsAnyAsync<Exception>(() => one)).Message);
        Assert.Equal(ReviewAttachResult.NoEntry, await two);
        Assert.Contains("Second.", Assert.Single(secondSent, s => s.Method == HttpMethod.Post).Body);
    }

    [Fact]
    public async Task APostedReviewEntry_IsRememberedForTwoMinutes_WhileTheListDoesNotShowIt()
    {
        var now = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var (first, _) = await ClientAsync(Array.Empty<string>(),
            post: _ => Json(HttpStatusCode.OK, Entry("new", "2024-03-09", reviewLbml: "First.")));
        using var ownedFirst = first;
        first.ReviewedClock = () => now;
        Assert.Equal(ReviewAttachResult.NoEntry, await ReviewAsTheControllerDoesAsync(first, "First."));

        var (second, _) = await ClientAsync(Array.Empty<string>(), keepReviewedMemory: true);
        using var ownedSecond = second;
        second.ReviewedClock = () => now + LetterboxdApiClient.ReviewedMemory - TimeSpan.FromSeconds(1);
        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await second.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));
        // Another date of the same film is not remembered.
        Assert.Equal(ReviewAttachResult.NoEntry, await second.AddReviewToDiaryEntryAsync(TmdbId, Watched.AddDays(1), "Second.", false, null));

        second.ReviewedClock = () => now + LetterboxdApiClient.ReviewedMemory;
        Assert.Equal(ReviewAttachResult.NoEntry, await second.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));
    }

    [Fact]
    public async Task APostedReviewEntry_ListedWithoutItsReview_IsNotWrittenOver()
    {
        var (first, _) = await ClientAsync(Array.Empty<string>(),
            post: _ => Json(HttpStatusCode.OK, Entry("new", "2024-03-09", reviewLbml: "First.")));
        using var ownedFirst = first;
        Assert.Equal(ReviewAttachResult.NoEntry, await ReviewAsTheControllerDoesAsync(first, "First."));

        var (second, secondSent) = await ClientAsync(new[] { Entry("new", "2024-03-09") }, keepReviewedMemory: true);
        using var ownedSecond = second;

        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await ReviewAsTheControllerDoesAsync(second, "Second."));
        Assert.DoesNotContain(secondSent, s => s.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task AnEntryPostedWithoutAReview_IsNotRemembered()
    {
        var (client, _) = await ClientAsync(Array.Empty<string>(),
            post: _ => Json(HttpStatusCode.OK, Entry("new", "2024-03-09")));
        using var owned = client;

        await client.PostReviewAsync("12-angry-men", null, false, false, "2024-03-09", 4.0, TmdbId);

        Assert.Equal(ReviewAttachResult.NoEntry, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, null));
    }

    [Fact]
    public async Task TheHeldLock_IsReleasedWhenItsHandleIsDisposed_AndOnlyThen()
    {
        var (client, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") });
        using var owned = client;
        var (other, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") }, keepReviewedMemory: true);
        using var ownedOther = other;

        Task<ReviewAttachResult> waiting;
        using (await client.HoldReviewLockAsync(TmdbId))
        {
            // Holding it twice takes nothing more, and the holder's own review does not wait.
            Assert.Null(await client.HoldReviewLockAsync(TmdbId));
            Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "First.", false, null));

            waiting = Task.Run(() => other.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second.", false, null));
            await Task.Delay(300);
            Assert.False(waiting.IsCompleted);
        }

        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await waiting);
    }

    [Fact]
    public async Task TwoEntriesOnThatDate_TheUnreviewedOneGetsTheReview()
    {
        var (client, sent) = await ClientAsync(new[]
        {
            Entry("reviewed", "2024-03-09", reviewLbml: "First viewing."),
            Entry("plain", "2024-03-09"),
        });
        using var owned = client;

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Second look.", false, null));
        Assert.EndsWith("/log-entry/plain", Assert.Single(sent, s => s.Method == HttpMethod.Patch).Path);
    }

    [Fact]
    public async Task UnreadableDiary_Throws_InsteadOfReportingNoEntry()
    {
        // "No entry" would make the caller log a new one, the duplicate this exists to prevent.
        var (client, sent) = await ClientAsync(Array.Empty<string>(), listStatus: HttpStatusCode.InternalServerError);
        using var owned = client;

        await Assert.ThrowsAnyAsync<Exception>(() => client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "A tense room.", false, 4.0));
        Assert.DoesNotContain(sent, s => s.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task RefusedUpdate_Throws_WithoutQuotingTheReview()
    {
        const string review = "A very private opinion.";
        var (client, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") },
            patch: _ => Json(HttpStatusCode.OK,
                "{\"data\":{},\"messages\":[{\"type\":\"Error\",\"code\":\"InvalidRatingValue\",\"title\":\"" + review + " is not allowed\"}]}"));
        using var owned = client;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.AddReviewToDiaryEntryAsync(TmdbId, Watched, review, false, 4.0));

        Assert.Contains("InvalidRatingValue", ex.Message);
        Assert.DoesNotContain(review, ex.Message);
    }

    [Fact]
    public async Task FailedUpdate_Throws_WithTheStatusOnly_NeverTheEchoedReview()
    {
        const string review = "Line one\n\"quoted\" caf\u00e9";
        var (client, _) = await ClientAsync(new[] { Entry("ours", "2024-03-09") },
            patch: body => Json(HttpStatusCode.BadRequest, "{\"message\":\"invalid\",\"echo\":" + body + "}"));
        using var owned = client;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.AddReviewToDiaryEntryAsync(TmdbId, Watched, review, false, null));

        Assert.Contains("BadRequest", ex.Message);
        Assert.DoesNotContain("quoted", ex.Message);
        Assert.DoesNotContain("Line one", ex.Message);
    }

    [Fact]
    public async Task EntriesOnALaterPage_AreFound()
    {
        LetterboxdApiClient.ResetFilmCacheForTesting(TmdbId);
        var patched = new List<string>();
        var handler = ApiTestHelpers.CreateAuthenticatedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/films", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, "{\"items\":[{\"id\":\"" + Lid + "\",\"name\":\"12 Angry Men\",\"links\":[]}]}");
            if (path.EndsWith("/log-entries", StringComparison.Ordinal))
            {
                // Letterboxd pages with an opaque cursor: next goes back as cursor.
                return request.RequestUri.Query.Contains("cursor=page2", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, "{\"items\":[" + Entry("old", "2024-03-09") + "]}")
                    : Json(HttpStatusCode.OK, "{\"next\":\"page2\",\"items\":[" + Entry("new", "2025-06-01") + "]}");
            }
            if (request.Method == HttpMethod.Patch)
            {
                patched.Add(path);
                return Json(HttpStatusCode.OK, "{\"data\":{},\"messages\":[]}");
            }
            return null;
        });
        using var client = new LetterboxdApiClient(NullLogger.Instance, handler) { EntryReadRetryDelay = TimeSpan.Zero };
        await client.AuthenticateAsync("review-existing-user", "pass");

        Assert.Equal(ReviewAttachResult.Attached, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, null));
        Assert.EndsWith("/log-entry/old", Assert.Single(patched));
    }

    [Fact]
    public async Task ListedEntries_AreReadWithTheirDateRatingAndWhetherTheyHaveAReview()
    {
        var (client, _) = await ClientAsync(new[]
        {
            Entry("a", "2024-03-09", reviewLbml: "Kept.", rating: 4.0),
            Entry("b", "2024-03-10"),
        });
        using var owned = client;

        var entries = await client.GetMemberLogEntriesAsync(Lid);

        Assert.Equal(new[]
        {
            new LetterboxdApiClient.LogEntrySummary("a", Watched, true, 4.0),
            new LetterboxdApiClient.LogEntrySummary("b", Watched.AddDays(1), false),
        }, entries);
    }

    [Fact]
    public async Task AnEmptyReviewObject_StillCountsAsAReview()
    {
        var withEmptyReview = Entry("ours", "2024-03-09").TrimEnd('}') + ",\"review\":{}}";
        var (client, sent) = await ClientAsync(new[] { withEmptyReview });
        using var owned = client;

        Assert.Equal(ReviewAttachResult.AlreadyReviewed, await client.AddReviewToDiaryEntryAsync(TmdbId, Watched, "Words.", false, null));
        Assert.DoesNotContain(sent, s => s.Method != HttpMethod.Get);
    }
}
