// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;

namespace EncoDeck.Platform.Lhdc;

public sealed record LhdcMediaSample(double QueueMs, double LimitMs, double? SkippedMs, double? RecentSkipMs)
{
    public bool High => QueueMs >= LimitMs * 0.8;
}

/// <summary>Follows the service's one-second progress reports only while the lab is open and playing.</summary>
public sealed class LhdcMediaMonitor
{
    private readonly string _path;
    private readonly byte[] _buffer = new byte[32 * 1024];
    private long _offset = -1;
    private long _lastReport, _lastSkip;
    private long? _streamUs;
    private int _rate;
    private LhdcMediaSample? _sample;

    public LhdcMediaMonitor() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.CommonApplicationData), "LHDC-Win", "service.jsonl")) { }

    internal LhdcMediaMonitor(string path) => _path = path;

    public LhdcMediaSample? Read(LhdcLiveStatus? live) => Read(live, Environment.TickCount64);

    internal LhdcMediaSample? Read(LhdcLiveStatus? live, long now)
    {
        if (live is not { Playing: true, SampleRate: > 0 })
        {
            _offset = -1;
            Reset();
            return null;
        }
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            long end = file.Length;
            // Reports lack a wall clock. Establish a cursor first so an old session can never
            // appear live when opening the page or resuming playback.
            if (_offset < 0 || _rate != live.SampleRate || now - _lastReport > 4000 && _sample != null)
            {
                Reset();
                _rate = live.SampleRate;
                _offset = end;
                return null;
            }
            if (end < _offset || end - _offset > _buffer.Length)
            {
                Reset();
                _offset = Math.Max(0, end - _buffer.Length);
            }
            file.Position = _offset;
            int count = (int)(end - _offset);
            file.ReadExactly(_buffer.AsSpan(0, count));
            var remaining = _buffer.AsMemory(0, count);
            int length;
            while ((length = remaining.Span.IndexOf((byte)'\n')) >= 0)
            {
                Process(remaining[..length], now);
                remaining = remaining[(length + 1)..];
            }
            // Leave a partial final record for the next tick.
            _offset = end - remaining.Length;
            if (_sample?.RecentSkipMs != null && now - _lastSkip >= 3000)
                _sample = _sample with { RecentSkipMs = null };
            return _sample;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _offset = -1;
            Reset();
            return null;
        }
    }

    private void Reset()
    {
        _streamUs = null;
        _sample = null;
    }

    private void Process(ReadOnlyMemory<byte> line, long now)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("event", out var name)
                || name.ValueKind != JsonValueKind.String) return;
            switch (name.GetString())
            {
                case "direct_audio_started":
                case "direct_audio_complete":
                case "direct_audio_prepare":
                case "media_session_restart":
                    Reset();
                    return;
                case "direct_audio_progress": break;
                default: return;
            }

            if (Integer(data, "sample_rate") != _rate || Integer(data, "stream_us") is not long elapsed
                || Integer(data, "queue_limit_ms") is not (> 0 and var limit)
                || !data.TryGetProperty("queue_ms", out var depth) || depth.ValueKind != JsonValueKind.Number
                || !depth.TryGetDouble(out double queue) || !double.IsFinite(queue) || queue < 0 || queue > limit)
            {
                Reset();
                return;
            }
            if (elapsed < _streamUs) Reset();
            double? skipped = Integer(data, "timeline_skipped_samples") * 1000.0 / _rate;
            double? recent = _sample?.RecentSkipMs;
            if (skipped is null || skipped < _sample?.SkippedMs) recent = null;
            else if (skipped > _sample?.SkippedMs)
            {
                recent = skipped - _sample.SkippedMs;
                _lastSkip = now;
            }
            _sample = new(queue, limit, skipped, recent);
            _streamUs = elapsed;
            _lastReport = now;
        }
        catch (JsonException) { } // An interrupted write must not break the bitrate display.
    }

    private static long? Integer(JsonElement data, string key) =>
        data.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number
        && field.TryGetInt64(out long value) && value >= 0 ? value : null;
}
