using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LetterboxdSync.Tests;

/// <summary>
/// A registered notification sender whose requests land in <see cref="Requests"/> and never
/// leave the process. Needs a <see cref="ControllerTestHarness"/> (for the plugin configuration
/// and the user list). Disposing puts every static back.
/// </summary>
internal sealed class NotificationTestRig : IDisposable
{
    public const string Url = "https://ntfy.example.com/jellyscribe";

    public sealed record Sent(string Address, string? Title, string? Priority, string? Tags, string? Authorization, string Body);

    public List<Sent> Requests { get; } = new();

    public ListLogger Log { get; } = new();

    /// <summary>What the notification server answers. Defaults to 200.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
        = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    private readonly string _logPath;

    public NotificationTestRig(ControllerTestHarness harness, string? url = Url)
    {
        harness.Config.NotificationUrl = url;
        _logPath = Path.Combine(harness.TempDir, "notification-log.json");
        NotificationLog.DataPathOverride = _logPath;
        NotificationLog.ResetForTesting();
        NotificationSender.HandlerForTesting = new Handler(this);
        var sender = new NotificationSender(harness.UserManager, new TypedLogger(Log));
        sender.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public string LogFileText => File.Exists(_logPath) ? File.ReadAllText(_logPath) : string.Empty;

    public void Dispose()
    {
        Notifications.Current = null;
        Notifications.Logger = null;
        NotificationSender.HandlerForTesting = null;
        NotificationSender.Timeout = TimeSpan.FromSeconds(10);
        NotificationLog.UtcNow = () => DateTime.UtcNow;
        NotificationLog.DataPathOverride = null;
        NotificationLog.ResetForTesting();
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly NotificationTestRig _rig;
        public Handler(NotificationTestRig rig) => _rig = rig;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_rig.Requests)
            {
                _rig.Requests.Add(new Sent(request.RequestUri!.ToString(), Header("Title"), Header("Priority"), Header("Tags"),
                    request.Headers.Authorization?.ToString(), body));
            }
            return await _rig.Respond(request, cancellationToken);
        }
    }

    private sealed class TypedLogger : Microsoft.Extensions.Logging.ILogger<NotificationSender>
    {
        private readonly ListLogger _inner;
        public TypedLogger(ListLogger inner) => _inner = inner;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
