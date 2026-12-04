using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace LetterboxdSync.Serializd;

public static class SerializdServiceFactory
{
    /// <summary>
    /// Test-only override. When non-null, <see cref="CreateAuthenticatedAsync"/>
    /// returns this instead of constructing a real client. Mirrors
    /// <see cref="LetterboxdServiceFactory.OverrideForTesting"/>. Production never sets it.
    /// </summary>
    internal static Func<string, string, ILogger, Task<ISerializdService>>? OverrideForTesting;

    public static async Task<ISerializdService> CreateAuthenticatedAsync(string email, string password, ILogger logger)
    {
        try
        {
            if (OverrideForTesting != null)
                return await OverrideForTesting(email, password, logger).ConfigureAwait(false);

            var client = new SerializdApiClient(logger);
            await client.AuthenticateAsync(email, password).ConfigureAwait(false);
            return client;
        }
        catch (SerializdRequestException ex) when (
            ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            // Serializd turned the login down. Every sync entry point signs in here, so this is
            // the one place that tells the admin (at most once a day per account). A timeout, a
            // 429 or a 5xx is the service being unavailable and says nothing about the login.
            await Notifications.SerializdRejectedAsync(email).ConfigureAwait(false);
            throw;
        }
    }
}
