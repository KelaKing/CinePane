using System;
using System.Threading;
using System.Threading.Tasks;

namespace CinePane.Jellyfin;

internal sealed class PlaybackSession(JellyfinClient client, RangeInput input, string title, Guid itemId,
    string mediaSourceId, string playSessionId, long startTicks)
{
    private Task reporting = Task.CompletedTask;
    private Task? stopping;
    private bool started, paused, muted, progressDue;
    private long position = startTicks;
    private long nextReport;

    internal RangeInput Input { get; } = input;
    internal string Title { get; } = title;
    internal long StartTicks { get; } = startTicks;
    internal JellyfinException? ReportError { get; private set; }

    internal void Update(double seconds, bool isPaused, bool isMuted, bool restarted)
    {
        if (stopping != null || (!started && !restarted)) return;
        long now = Environment.TickCount64;
        if (started || seconds > 0)
            position = (long)Math.Round(Math.Max(0, seconds) * TimeSpan.TicksPerSecond);
        progressDue |= restarted || paused != isPaused || muted != isMuted || now >= nextReport;
        paused = isPaused;
        muted = isMuted;
        // Coalesce while a report is in flight; a late progress request must never overtake Stopped.
        if (!progressDue || !reporting.IsCompleted) return;
        string path = started ? "Sessions/Playing/Progress" : "Sessions/Playing";
        started = true;
        progressDue = false;
        nextReport = now + 10_000;
        reporting = ReportAsync(path, new
        {
            ItemId = itemId, MediaSourceId = mediaSourceId, PlaySessionId = playSessionId,
            PlayMethod = "DirectPlay", CanSeek = true, IsPaused = paused, IsMuted = muted, PositionTicks = position
        });
    }

    internal Task StopAsync(bool failed) => stopping ??= FinishAsync(failed);

    private async Task FinishAsync(bool failed)
    {
        if (!started) return;
        await reporting;
        await ReportAsync("Sessions/Playing/Stopped", new
        {
            ItemId = itemId, MediaSourceId = mediaSourceId, PlaySessionId = playSessionId,
            PositionTicks = position, Failed = failed
        });
    }

    private async Task ReportAsync(string path, object body)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await client.ReportAsync(path, body, deadline.Token);
            ReportError = null;
        }
        catch (JellyfinException ex) { ReportError = ex; }
        catch (OperationCanceledException) { ReportError = new JellyfinException("Playback progress sync timed out."); }
    }
}
