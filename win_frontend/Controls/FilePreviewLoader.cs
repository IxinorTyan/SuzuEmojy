using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;

namespace SuzuEmojy.Windows.Controls;

// One local-file preview slot. The host owns presentation and decides when
// playback is allowed; this slot owns replacement and cancellation of both loads.
internal sealed class FilePreviewLoader(Image target, LibraryCommands? commands)
{
    private readonly ThumbnailDecoder decoder = new(1);
    private readonly GifPlayback playback = new(commands);
    private CancellationTokenSource? pending;
    private Request? current;
    private bool playbackEnabled = true;
    internal ImageDetails Details { get; private set; }

    internal async Task Load(string path, int pixels, Action<ImageSource?> present)
    {
        Stop();
        var request = current = new Request(path, pixels, present);
        using var cancellation = new CancellationTokenSource();
        pending = cancellation;
        try
        {
            ImageDetails details = default;
            var still = await decoder.LoadAsync(path, pixels, cancellation.Token, value => details = value);
            if (current != request) return;
            Details = details;
            present(still);
            if (current != request) return; // The host can dismiss while handling the first frame.
            request.StillReady = true;
            StartPlayback(request);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { if (ReferenceEquals(pending, cancellation)) pending = null; }
    }

    internal void SetPlaybackEnabled(bool enabled)
    {
        if (playbackEnabled == enabled) return;
        playbackEnabled = enabled;
        if (!enabled) playback.Stop();
        else if (current is { } request) StartPlayback(request);
    }

    internal void Stop(bool restoreStill = true)
    {
        current = null;
        var cancellation = pending;
        pending = null;
        cancellation?.Cancel();
        playback.Stop(restoreStill);
    }

    private void StartPlayback(Request request)
    {
        if (playbackEnabled && request.StillReady)
            playback.Play(target, request.Path, request.Pixels, () => request.Present(target.Source));
    }

    private sealed class Request(string path, int pixels, Action<ImageSource?> present)
    {
        internal string Path { get; } = path;
        internal int Pixels { get; } = pixels;
        internal Action<ImageSource?> Present { get; } = present;
        internal bool StillReady { get; set; }
    }
}
