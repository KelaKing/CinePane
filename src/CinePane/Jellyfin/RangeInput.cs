using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CinePane.Playback;

namespace CinePane.Jellyfin;

internal sealed class RangeInput : IMediaInput, IDisposable
{
    private readonly Func<long, CancellationToken, Task<HttpResponseMessage>> open;
    private readonly CancellationTokenSource cancellation = new();
    private readonly byte[] buffer = new byte[128 * 1024];
    private HttpResponseMessage? response;
    private long position;
    private volatile bool cancelled;
    internal volatile JellyfinException? Error;
    public long Length { get; }

    private RangeInput(Func<long, CancellationToken, Task<HttpResponseMessage>> open, HttpResponseMessage response)
    {
        this.open = open;
        this.response = response;
        Length = CheckRange(response, 0);
    }

    internal static async Task<RangeInput> OpenAsync(Func<long, CancellationToken, Task<HttpResponseMessage>> open,
        CancellationToken ct) => new(open, await open(0, ct));

    private static long CheckRange(HttpResponseMessage response, long offset)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode == HttpStatusCode.PartialContent && headers.ContentRange is { Unit: "bytes", Length: > 0 } range
            && range.From == offset && range.To == range.Length - 1)
            return range.Length.Value;
        if (offset == 0 && response.StatusCode == HttpStatusCode.OK && headers.ContentLength is > 0 &&
            response.Headers.AcceptRanges.Contains("bytes"))
            return headers.ContentLength.Value;
        response.Dispose();
        throw new JellyfinException("The server did not return a seekable HTTP byte stream, so direct playback is unavailable.");
    }

    public long Seek(long offset)
    {
        if (offset < 0 || offset > Length || cancelled) return -1;
        if (offset != position)
        {
            response?.Dispose();
            response = null;
            position = offset;
        }
        return position;
    }

    // Only libmpv's demux thread blocks for bytes. A separate callback can cancel a pending seek/read.
    public int Read(Span<byte> destination)
    {
        if (cancelled || Error != null) return -1;
        if (position == Length || destination.IsEmpty) return 0;
        try
        {
            cancellation.CancelAfter(TimeSpan.FromSeconds(20));
            if (response == null)
            {
                response = open(position, cancellation.Token).GetAwaiter().GetResult();
                if (CheckRange(response, position) != Length) throw new JellyfinException("The media file changed during playback.");
            }
            int count = (int)Math.Min(Length - position, Math.Min(destination.Length, buffer.Length));
            int read = response.Content.ReadAsStream().ReadAsync(buffer.AsMemory(0, count), cancellation.Token)
                .AsTask().GetAwaiter().GetResult();
            if (read == 0) throw new JellyfinException("The video stream ended unexpectedly. Check the network and try again.");
            buffer.AsSpan(0, read).CopyTo(destination);
            position += read;
            return read;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            if (!cancelled) Error = ex as JellyfinException ?? new JellyfinException("The video stream could not be read or timed out. Check the network.");
            return -1;
        }
        finally { cancellation.CancelAfter(Timeout.Infinite); }
    }

    public void Cancel()
    {
        cancelled = true;
        _ = cancellation.CancelAsync();
    }

    public void Dispose()
    {
        response?.Dispose();
        cancellation.Dispose();
    }
}
