using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows.Controls;

// One sequential decoder publishes frozen frames to the render thread. Small GIFs
// retain the first pass; larger ones recycle each slot only after the UI leaves it.
internal sealed class GifFrameBuffer : FrameSequence
{
    private const int Window = 3; // current + two pending
    internal const int LocalFileLimit = 16 * 1024 * 1024;
    private readonly (BitmapSource Image, int Delay)[] frames;
    private readonly SemaphoreSlim? slots;
    private readonly int total;
    private int position, published;

    private GifFrameBuffer(GifPreview gif)
    {
        total = gif.FrameCount * gif.Plays; // zero means infinite
        bool stream = (long)gif.FrameBytes * gif.FrameCount > GifPreview.PixelBudget;
        frames = new (BitmapSource, int)[stream ? Window : gif.FrameCount];
        if (stream) slots = new(frames.Length);
    }

    internal override bool HasMotion => true;
    internal override ImageSource Current => frames[position % frames.Length].Image;
    internal override TimeSpan Delay => TimeSpan.FromMilliseconds(frames[position % frames.Length].Delay);

    internal override FrameStep Step()
    {
        if (total != 0 && position + 1 == total) return FrameStep.Ended;
        int available = Volatile.Read(ref published);
        if (position + 1 >= available && (slots is not null || available < frames.Length))
            return FrameStep.Waiting;
        position++;
        slots?.Release();
        return FrameStep.Advanced;
    }

    internal static async Task Decode(Stream source, int pixels, Func<GifFrameBuffer, Task> ready, CancellationToken token)
    {
        using var gif = GifPreview.Open(source, pixels, bufferedFrames: Window);
        if (gif is null) return;
        var buffer = new GifFrameBuffer(gif);
        int count = buffer.slots is null ? gif.FrameCount : buffer.total;
        for (int i = 0; count == 0 || i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (buffer.slots is not null) await buffer.slots.WaitAsync(token).ConfigureAwait(false);
            if (i > 0) gif.Advance();
            buffer.frames[i % buffer.frames.Length] = (gif.Snapshot(), gif.DelayMs);
            Volatile.Write(ref buffer.published, i + 1);
            if (i == 1) await ready(buffer).ConfigureAwait(false);
        }
    }
}
