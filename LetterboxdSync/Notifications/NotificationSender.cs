using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LetterboxdSync;

public enum NotificationOutcome
{
    Sent,
    NotConfigured,
    InvalidAddress,
    InvalidToken,
    CouldNotConnect,
    TimedOut,
    Refused
}

/// <summary>How a send ended. <see cref="Status"/> is the HTTP status of a refusal.</summary>
public readonly record struct NotificationResult(NotificationOutcome Outcome, int? Status = null)
{
    public bool Success => Outcome == NotificationOutcome.Sent;
}

/// <summary>
/// Sends push notifications to the ntfy topic the admin saved: one POST with the message as the
/// body and the title, priority and tags as headers. Nothing is sent until an address is saved.
/// A send never throws and is tried once; the caller's sync carries on whatever happens here.
/// </summary>
public sealed class NotificationSender : IHostedService
{
    /// <summary>Test-only transport. Production never assigns it.</summary>
    internal static HttpMessageHandler? HandlerForTesting { get; set; }

    /// <summary>How long one send may take. A test hook shortens it.</summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    // Redirects are not followed: the token is for the saved address only, and the server
    // should request the one address the admin chose.
    private static readonly Lazy<HttpClient> SharedClient = new(() =>
        new HttpClient(CreateHandler())
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        });

    /// <summary>The production transport. Internal so a test can pin that it follows no redirect.</summary>
    internal static SocketsHttpHandler CreateHandler() => new() { AllowAutoRedirect = false };

    private readonly IUserManager _userManager;
    private readonly ILogger<NotificationSender> _logger;

    public NotificationSender(IUserManager userManager, ILogger<NotificationSender> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Notifications.Current = this;
        Notifications.Logger = _logger;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (ReferenceEquals(Notifications.Current, this))
            Notifications.Current = null;
        return Task.CompletedTask;
    }

    /// <summary>True when an admin has saved a usable address.</summary>
    public bool IsConfigured => Notifications.IsValidAddress(Plugin.Instance?.Configuration?.NotificationUrl);

    /// <summary>The Jellyfin user's name for a message, from an id in either form.</summary>
    public string UserName(string? userJellyfinId)
    {
        var wanted = userJellyfinId?.Replace("-", string.Empty);
        if (string.IsNullOrEmpty(wanted))
            return "an unknown user";
        try
        {
            var user = _userManager.GetUsers().FirstOrDefault(u =>
                string.Equals(u.Id.ToString("N"), wanted, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(user?.Username) ? "an unknown user" : user!.Username;
        }
        catch (Exception)
        {
            return "an unknown user";
        }
    }

    /// <summary>The name of the Jellyfin user who linked this Serializd email, looked up in the plugin configuration.</summary>
    public string UserNameForSerializdEmail(string? email)
    {
        var owner = Plugin.Instance?.Configuration?.SerializdAccounts?.FirstOrDefault(a =>
            string.Equals(a.Email?.Trim(), email?.Trim(), StringComparison.OrdinalIgnoreCase));
        return UserName(owner?.UserJellyfinId);
    }

    /// <summary>Sends to the saved address with the saved token. Reads the configuration on every call.</summary>
    public Task<NotificationResult> SendAsync(NotificationMessage message)
    {
        var config = Plugin.Instance?.Configuration;
        if (string.IsNullOrWhiteSpace(config?.NotificationUrl))
            return Task.FromResult(new NotificationResult(NotificationOutcome.NotConfigured));
        return PostAsync(config!.NotificationUrl, config.NotificationToken, message, _logger);
    }

    /// <summary>One POST to <paramref name="url"/>. Never throws; a failure is logged with the server's host only, never the topic, the query string or the token.</summary>
    internal static async Task<NotificationResult> PostAsync(string? url, string? token, NotificationMessage message, ILogger logger)
    {
        if (!Notifications.IsValidAddress(url))
            return new NotificationResult(NotificationOutcome.InvalidAddress);

        // A token with a space, a line break or a non-ASCII character cannot be sent in a header.
        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        if (token != null && token.Any(c => c <= ' ' || c > '~'))
            return new NotificationResult(NotificationOutcome.InvalidToken);

        var address = new Uri(url!.Trim(), UriKind.Absolute);
        var shown = Notifications.AddressForLog(address);
        HttpClient? ownClient = null;
        try
        {
            var client = HandlerForTesting == null
                ? SharedClient.Value
                : ownClient = new HttpClient(HandlerForTesting, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            request.Headers.TryAddWithoutValidation("Title", message.Title);
            request.Headers.TryAddWithoutValidation("Priority", message.Priority);
            if (!string.IsNullOrEmpty(message.Tags))
                request.Headers.TryAddWithoutValidation("Tags", message.Tags);
            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(message.Body, Encoding.UTF8, "text/plain");

            using var timeout = new CancellationTokenSource(Timeout);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return new NotificationResult(NotificationOutcome.Sent);

            logger.LogWarning("Notification \"{Title}\" was refused by {Address} with status {Status}",
                message.Title, shown, (int)response.StatusCode);
            return new NotificationResult(NotificationOutcome.Refused, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Notification \"{Title}\" to {Address} got no answer within {Seconds} seconds",
                message.Title, shown, (int)Timeout.TotalSeconds);
            return new NotificationResult(NotificationOutcome.TimedOut);
        }
        catch (Exception ex)
        {
            // The exception type only: its message can repeat the full address, query string included.
            logger.LogWarning("Notification \"{Title}\" could not be sent to {Address} ({Error})",
                message.Title, shown, ex.GetType().Name);
            return new NotificationResult(NotificationOutcome.CouldNotConnect);
        }
        finally
        {
            ownClient?.Dispose();
        }
    }
}
