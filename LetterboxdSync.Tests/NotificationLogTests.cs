using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LetterboxdSync.Tests;

[Collection("Plugin")]
public class NotificationLogTests : IDisposable
{
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
    private readonly string _path;
    private DateTime _now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    public NotificationLogTests()
    {
        _path = Path.Combine(Path.GetTempPath(), "lbs-notify-" + Guid.NewGuid().ToString("N") + ".json");
        NotificationLog.DataPathOverride = _path;
        NotificationLog.UtcNow = () => _now;
        NotificationLog.ResetForTesting();
    }

    public void Dispose()
    {
        NotificationLog.UtcNow = () => DateTime.UtcNow;
        NotificationLog.DataPathOverride = null;
        NotificationLog.ResetForTesting();
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    [Fact]
    public void SentKey_IsHeldForTheWindow_ThenAllowedAgain()
    {
        var key = NotificationLog.SerializdRejectedKey("me@example.com");

        Assert.True(NotificationLog.TryBegin(key, Day));
        NotificationLog.Sent(key);

        _now = _now.AddHours(23);
        Assert.False(NotificationLog.TryBegin(key, Day));

        _now = _now.AddHours(2);
        Assert.True(NotificationLog.TryBegin(key, Day));
    }

    [Fact]
    public void Window_SurvivesARestart()
    {
        var key = NotificationLog.SerializdRejectedKey("me@example.com");
        Assert.True(NotificationLog.TryBegin(key, Day));
        NotificationLog.Sent(key);

        NotificationLog.ResetForTesting();

        Assert.False(NotificationLog.TryBegin(key, Day));
    }

    [Fact]
    public void FailedSend_IsNotRecorded()
    {
        var key = NotificationLog.SerializdRejectedKey("me@example.com");

        Assert.True(NotificationLog.TryBegin(key, Day));
        NotificationLog.Failed(key);

        Assert.True(NotificationLog.TryBegin(key, Day));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Clear_LiftsTheLimit()
    {
        var key = NotificationLog.SerializdRejectedKey("me@example.com");
        Assert.True(NotificationLog.TryBegin(key, Day));
        NotificationLog.Sent(key);

        NotificationLog.Clear(key);

        Assert.True(NotificationLog.TryBegin(key, Day));
    }

    [Fact]
    public void Clear_DoesNotLiftTheFloor()
    {
        var floor = TimeSpan.FromHours(1);
        Assert.True(NotificationLog.TryBegin("k", Day, floor));
        NotificationLog.Sent("k");

        for (var i = 0; i < 5; i++)
        {
            _now = _now.AddMinutes(10);
            NotificationLog.Clear("k");
            Assert.False(NotificationLog.TryBegin("k", Day, floor));
        }

        _now = _now.AddMinutes(15);
        Assert.True(NotificationLog.TryBegin("k", Day, floor));
    }

    [Fact]
    public void Clear_WhileASendIsUnderWay_KeepsTheWindowLifted()
    {
        Assert.True(NotificationLog.TryBegin("k", Day));
        NotificationLog.Clear("k");
        NotificationLog.Sent("k");

        Assert.True(NotificationLog.TryBegin("k", Day));
        NotificationLog.Sent("k");
        Assert.False(NotificationLog.TryBegin("k", Day));
    }

    [Fact]
    public void KeyAndFile_HoldNoEmailAddress()
    {
        var key = NotificationLog.SerializdRejectedKey("Person@Example.com");
        Assert.True(NotificationLog.TryBegin(key, Day));
        NotificationLog.Sent(key);

        var text = File.ReadAllText(_path);
        Assert.DoesNotContain("example.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("person", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", text);
        Assert.Equal(key, NotificationLog.SerializdRejectedKey("  person@example.COM "));
        Assert.NotEqual(key, NotificationLog.SerializdRejectedKey("other@example.com"));
    }

    [Fact]
    public void OldEntries_AreDroppedOnWrite()
    {
        Assert.True(NotificationLog.TryBegin("old", Day));
        NotificationLog.Sent("old");

        _now = _now.AddDays(31);
        Assert.True(NotificationLog.TryBegin("new", Day));
        NotificationLog.Sent("new");

        var text = File.ReadAllText(_path);
        Assert.DoesNotContain("\"old\"", text);
        Assert.Contains("\"new\"", text);
    }

    [Fact]
    public async Task ConcurrentBegins_ForOneKey_LetExactlyOneThrough()
    {
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return NotificationLog.TryBegin("same-key", Day);
        })).ToArray();

        start.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(won => won));
    }

    [Fact]
    public void UnreadableFile_CountsAsEmpty()
    {
        File.WriteAllText(_path, "{ this is not json");
        NotificationLog.ResetForTesting();

        Assert.True(NotificationLog.TryBegin("k", Day));
    }
}
