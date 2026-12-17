using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LetterboxdSync.Tests;

/// <summary>
/// LetterboxdApiClient.RateDiaryEntriesAsync: a rating given right after a watch was logged goes
/// onto that viewing's diary entry with PATCH /log-entry/{id} carrying only the rating. The mocked
/// replies follow the shapes ApiClientReviewExistingEntryTests uses: GET /log-entries lists
/// LogEntry objects with diaryDetails.diaryDate as yyyy-MM-dd and an optional rating; PATCH
/// answers with a LogEntryUpdateResponse (data + messages).
/// </summary>
public class ApiClientRateDiaryEntryTests
{
    private const string Lid = "2b8m";
    private static readonly DateTime Watched = new(2026, 12, 17);

    private sealed record Sent(HttpMethod Method, string Path, string Query, string? Body);

    private static string Entry(string id, string date, double? rating = null, bool review = false)
    {
        var entry = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = "Godzilla",
            ["film"] = new { id = Lid, name = "Godzilla" },
            ["diaryDetails"] = new { diaryDate = date, rewatch = false },
            ["like"] = false,
            ["whenCreated"] = date + "T11:52:10Z",
        };
        if (rating.HasValue)
            entry["rating"] = rating.Value;
        if (review)
            entry["review"] = new { lbml = "Big.", text = "<p>Big.</p>", containsSpoilers = false };
        return JsonSerializer.Serialize(entry);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    private static async Task<(LetterboxdApiClient Client, List<Sent> Sent)> ClientAsync(
        Func<int, string[]> entriesOnRead, Func<string, HttpResponseMessage>? patch = null)
    {
        var sent = new List<Sent>();
        var reads = 0;
        var handler = ApiTestHelpers.CreateAuthenticatedHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/auth/token", StringComparison.Ordinal) || path.EndsWith("/me", StringComparison.Ordinal))
                return null;

            var body = request.Content?.ReadAsStringAsync().Result;
            sent.Add(new Sent(request.Method, path, request.RequestUri.Query, body));
            if (path.EndsWith("/log-entries", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, $"{{\"items\":[{string.Join(',', entriesOnRead(++reads))}]}}");
            if (path.Contains("/log-entry/", StringComparison.Ordinal) && request.Method == HttpMethod.Patch)
                return patch?.Invoke(body!) ?? Json(HttpStatusCode.OK, "{\"data\":{},\"messages\":[]}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new LetterboxdApiClient(NullLogger.Instance, handler) { EntryReadRetryDelay = TimeSpan.Zero };
        await client.AuthenticateAsync("rate-entry-user", "pass");
        return (client, sent);
    }

    private static string[] Always(params string[] entries) => entries;

    [Fact]
    public async Task UnratedEntryOnThatDate_GetsOnlyTheRating()
    {
        var (client, sent) = await ClientAsync(_ => Always(
            Entry("older", "2026-06-01"),
            Entry("ours", "2026-12-17")));
        using var owned = client;

        var updated = await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null);

        Assert.Equal(1, updated);
        var list = sent.First(s => s.Method == HttpMethod.Get);
        Assert.Contains("member=mock-member", list.Query);
        Assert.Contains($"film={Lid}", list.Query);
        var patch = Assert.Single(sent, s => s.Method == HttpMethod.Patch);
        Assert.EndsWith("/log-entry/ours", patch.Path);
        using var doc = JsonDocument.Parse(patch.Body!);
        // Only the rating changes: the entry keeps its date, like, tags and review.
        Assert.Equal(new[] { "rating" }, doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(4.0, doc.RootElement.GetProperty("rating").GetDouble());
    }

    [Fact]
    public async Task EntryWithAReview_KeepsIt_AndIsRated()
    {
        var (client, sent) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17", review: true)));
        using var owned = client;

        Assert.Equal(1, await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null));
        var patch = Assert.Single(sent, s => s.Method == HttpMethod.Patch);
        Assert.DoesNotContain("review", patch.Body!);
    }

    [Fact]
    public async Task EntryStillCarryingThePreviousValue_FollowsTheChange()
    {
        var (client, sent) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17", rating: 4.0)));
        using var owned = client;

        Assert.Equal(1, await client.RateDiaryEntriesAsync(Lid, Watched, 3.0, previousRating: 4.0));
        var patch = Assert.Single(sent, s => s.Method == HttpMethod.Patch);
        Assert.Contains("3", patch.Body!);
    }

    [Fact]
    public async Task EntryRatedOnLetterboxd_IsLeftAlone()
    {
        var (client, sent) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17", rating: 2.5)));
        using var owned = client;

        Assert.Equal(0, await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: 3.0));
        Assert.DoesNotContain(sent, s => s.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task EntryAlreadyAtThatRating_SendsNothing()
    {
        var (client, sent) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17", rating: 4.0)));
        using var owned = client;

        Assert.Equal(0, await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: 4.0));
        Assert.DoesNotContain(sent, s => s.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task EntryNotListedYet_IsFoundOnTheSecondRead()
    {
        // Diary reads lag writes: the entry logged moments ago appears on the second read.
        var (client, sent) = await ClientAsync(read => read == 1 ? Always() : Always(Entry("ours", "2026-12-17")));
        using var owned = client;

        Assert.Equal(1, await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null));
        Assert.Equal(2, sent.Count(s => s.Method == HttpMethod.Get));
        Assert.Single(sent, s => s.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task NoEntryOnThatDate_SendsNothing()
    {
        var (client, sent) = await ClientAsync(_ => Always(Entry("other", "2026-12-15")));
        using var owned = client;

        Assert.Equal(0, await client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null));
        Assert.DoesNotContain(sent, s => s.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task RefusedUpdate_Throws()
    {
        var (client, _) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17")),
            patch: _ => Json(HttpStatusCode.OK,
                "{\"data\":{},\"messages\":[{\"type\":\"Error\",\"code\":\"InvalidRatingValue\",\"title\":\"Bad rating\"}]}"));
        using var owned = client;

        var ex = await Assert.ThrowsAsync<Exception>(() => client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null));
        Assert.Contains("InvalidRatingValue", ex.Message);
    }

    [Fact]
    public async Task FailedUpdate_Throws()
    {
        var (client, _) = await ClientAsync(_ => Always(Entry("ours", "2026-12-17")),
            patch: _ => Json(HttpStatusCode.InternalServerError, "{}"));
        using var owned = client;

        await Assert.ThrowsAsync<Exception>(() => client.RateDiaryEntriesAsync(Lid, Watched, 4.0, previousRating: null));
    }

    [Fact]
    public async Task WebsiteSession_UpdatesNothing()
    {
        // The website session cannot edit an existing entry, so it keeps the interface default.
        using var website = new ScrapingLetterboxdService(NullLogger.Instance);
        Assert.Equal(0, await ((ILetterboxdService)website).RateDiaryEntriesAsync(Lid, Watched, 4.0, null));
    }
}
