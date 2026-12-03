using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LetterboxdSync;

/// <summary>
/// The one way the rest of the plugin raises a notification. The breaker, the Serializd factory
/// and the stores are static, so they reach the sender through <see cref="Current"/>, which is
/// set when the sender starts. Until then (and in tests that do not set it) every call does
/// nothing. No call here throws.
/// </summary>
internal static class Notifications
{
    /// <summary>A rejected Serializd login notifies at most once per account in this window.</summary>
    public static readonly TimeSpan SerializdRejectedWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// A changed password lifts the daily window, but never below one notification per account
    /// in this time, so saving passwords in a loop cannot flood the admin.
    /// </summary>
    public static readonly TimeSpan SerializdRejectedFloor = TimeSpan.FromHours(1);

    internal static NotificationSender? Current { get; set; }

    internal static ILogger? Logger { get; set; }

    /// <summary>True for an absolute http or https URL with a host: the only addresses the plugin sends to.</summary>
    public static bool IsValidAddress(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
           && !string.IsNullOrEmpty(uri.Host)
           // A login in the address would be stored and returned as plain text, and is not sent anyway.
           && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>
    /// The address as it may be logged: scheme, host and port only. User info and a query string
    /// can hold a credential, and on a public ntfy server the topic name in the path is the only
    /// thing keeping the topic private. Log lines reach the Logs tab and log bundles.
    /// </summary>
    public static string AddressForLog(Uri address)
        => address.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    /// <summary>
    /// Builds a message with the registered sender and sends it. Returns true only when the
    /// notification server accepted it.
    /// </summary>
    public static async Task<bool> Notify(Func<NotificationSender, NotificationMessage> build)
    {
        var sender = Current;
        if (sender == null)
            return false;
        try
        {
            if (!sender.IsConfigured)
                return false;
            var result = await sender.SendAsync(build(sender)).ConfigureAwait(false);
            return result.Success;
        }
        catch (Exception ex)
        {
            Logger?.LogWarning("A notification could not be built or sent ({Error})", ex.GetType().Name);
            return false;
        }
    }

    public static Task LetterboxdPausedAsync(Guid jellyfinUserId, string letterboxdUsername, DateTime failingSinceUtc)
        => Notify(s => NotificationMessages.LetterboxdPaused(s.UserName(jellyfinUserId.ToString("N")), letterboxdUsername, failingSinceUtc));

    /// <summary>
    /// Serializd refused this account's login. Sent at most once per account per
    /// <see cref="SerializdRejectedWindow"/> (a changed password shortens that to
    /// <see cref="SerializdRejectedFloor"/>); a send that fails is not counted, so the next
    /// rejected login tries again.
    /// </summary>
    public static async Task SerializdRejectedAsync(string email)
    {
        try
        {
            if (Current?.IsConfigured != true)
                return;
            var key = NotificationLog.SerializdRejectedKey(email);
            if (!NotificationLog.TryBegin(key, SerializdRejectedWindow, SerializdRejectedFloor))
                return;
            var sent = false;
            try
            {
                sent = await Notify(s => NotificationMessages.SerializdRejected(s.UserNameForSerializdEmail(email))).ConfigureAwait(false);
            }
            finally
            {
                if (sent) NotificationLog.Sent(key);
                else NotificationLog.Failed(key);
            }
        }
        catch (Exception ex)
        {
            Logger?.LogWarning("The Serializd login notification could not be sent ({Error})", ex.GetType().Name);
        }
    }

    public static Task FilmsGivenUpAsync(Guid jellyfinUserId, string letterboxdUsername, IReadOnlyList<string> films)
        => films.Count == 0
            ? Task.CompletedTask
            : Notify(s => NotificationMessages.FilmsGivenUp(s.UserName(jellyfinUserId.ToString("N")), letterboxdUsername, films));
}
