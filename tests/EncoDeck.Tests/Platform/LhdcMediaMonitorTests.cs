// SPDX-License-Identifier: GPL-3.0-only
using EncoDeck.Platform.Lhdc;

namespace EncoDeck.Tests.Platform;

public sealed class LhdcMediaMonitorTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly LhdcMediaMonitor _monitor;
    private static readonly LhdcLiveStatus Playing = new(true, 1000, 48000, 24, 1000);

    public LhdcMediaMonitorTests()
    {
        _monitor = new(_path);
        Append(Report(9000000, 96000));
        Assert.Null(_monitor.Read(Playing, 0));
    }

    public void Dispose() => File.Delete(_path);

    private void Append(string line) => File.AppendAllText(_path, line + "\n");

    private static string Report(long elapsed, long skipped, int depth = 15) =>
        $$"""{"event":"direct_audio_progress","sample_rate":48000,"stream_us":{{elapsed}},"queue_ms":{{depth}},"queue_limit_ms":200,"timeline_skipped_samples":{{skipped}}}""";

    [Fact]
    public void OnlyNewLossIsHighlightedAndTheHighlightExpires()
    {
        Append(Report(1000000, 2400));
        Assert.Equal(new LhdcMediaSample(15, 200, 50, null), _monitor.Read(Playing, 1000));
        Append(Report(2000000, 11040, 160));
        var sample = _monitor.Read(Playing, 2000);
        Assert.Equal(new LhdcMediaSample(160, 200, 230, 180), sample);
        Assert.True(sample!.High);
        Append(Report(3000000, 11040));
        Assert.Equal(180, _monitor.Read(Playing, 3000)!.RecentSkipMs);
        Assert.Null(_monitor.Read(Playing, 5000)!.RecentSkipMs);
        Assert.Null(_monitor.Read(Playing, 7100));
    }

    [Fact]
    public void HandlesPartialLinesAndMissingCounters()
    {
        Append("incomplete");
        Append("""{"event":"media_pressure","queue_ms":180}""");
        File.AppendAllText(_path, """{"event":"direct_audio_progress","sample_rate":48000,"stream_us":1,"queue_ms":12.5,""");
        Assert.Null(_monitor.Read(Playing, 1000));
        Append("\"queue_limit_ms\":100}");
        Assert.Equal(new LhdcMediaSample(12.5, 100, null, null), _monitor.Read(Playing, 2000));
    }

    [Fact]
    public void RestartsAndPausesClearTheBaseline()
    {
        Append(Report(9000000, 0));
        _monitor.Read(Playing, 1000);
        Append(Report(1000000, 2400));
        Assert.Null(_monitor.Read(Playing, 2000)!.RecentSkipMs);
        Append("""{"event":"direct_audio_complete"}""");
        Assert.Null(_monitor.Read(Playing, 3000));
        Append(Report(2000000, 4800));
        Assert.Null(_monitor.Read(Playing, 4000)!.RecentSkipMs);
        Assert.Null(_monitor.Read(Playing with { ActiveKbps = 0 }, 5000));
        Assert.Null(_monitor.Read(Playing, 6000));
    }

    [Fact]
    public void RotationAndMissingFilesDoNotLeaveStaleValues()
    {
        Append(Report(1000000, 0));
        Assert.NotNull(_monitor.Read(Playing, 1000));
        File.WriteAllText(_path, Report(2000000, 9600) + "\n");
        Assert.Equal(new LhdcMediaSample(15, 200, 200, null), _monitor.Read(Playing, 2000));
        File.Delete(_path);
        Assert.Null(_monitor.Read(Playing, 3000));
    }
}
