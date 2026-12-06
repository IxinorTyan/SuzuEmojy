using System;

namespace SuzuEmojy.Windows.Desktop;

internal readonly record struct WindowIdentity(uint Thread, uint Process);
internal readonly record struct PasteTarget(nint Handle, WindowIdentity Identity, nint FocusedControl);

internal interface IPastePlatform
{
    nint Foreground { get; }
    uint ClipboardSequence { get; }
    bool ModifiersDown { get; }
    uint OwnProcess { get; }
    WindowIdentity? Identify(nint window);
    bool IsPasteTarget(nint window);
    nint FocusedControl(PasteTarget target);
    void RestoreForeground(nint window);
    void RetryForegroundHandoff(PasteTarget target, nint source, uint sequence);
    // True once a native recovery was attempted; false if the recipient isn't ready yet.
    bool TryRestoreControlFocus(PasteTarget target, uint sequence);
    bool SendPaste();
}

internal enum PasteStatus { Idle, Waiting, Pasted, Skipped }

// Owns one bounded paste request; its caller supplies scheduling and presentation.
internal sealed class AutoPaste(IPastePlatform platform, TimeProvider clock)
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan SourceYieldDelay = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(800);
    private enum ControlFocus { Expected, Pending, Changed }
    private readonly record struct Request(PasteTarget Target, nint Source, uint Sequence, long Started);
    private Request? pending;
    private long? focusedSince, missingSince;
    private bool focusRestoreTried;
    private Action? yieldSource;

    internal PasteTarget? CaptureForeground()
    {
        var handle = platform.Foreground;
        var target = CaptureWindow(handle);
        return platform.Foreground == handle ? target : null;
    }

    internal PasteTarget? CaptureWindow(nint handle)
    {
        var identity = platform.Identify(handle);
        if (identity is not { } owner || owner.Process == platform.OwnProcess || !platform.IsPasteTarget(handle))
            return null;
        var target = new PasteTarget(handle, owner, 0);
        return target with { FocusedControl = platform.FocusedControl(target) };
    }

    internal bool Begin(PasteTarget target, nint source, uint sequence, Action? yieldSource = null)
    {
        Cancel();
        var request = new Request(target, source, sequence, clock.GetTimestamp());
        if (!IsCurrent(request) || target.Identity.Process == platform.OwnProcess ||
            platform.Identify(source)?.Process != platform.OwnProcess) return false;

        // Never take focus back if the user has already switched to a different app.
        var foreground = platform.Foreground;
        if (foreground != target.Handle)
        {
            if (foreground != source || platform.Foreground != source) return false;
            platform.RestoreForeground(target.Handle);
            // 1.x also retried the captured foreground handoff with attached
            // input queues. For a keep-open panel, do that before it has to hide.
            if (yieldSource is not null && platform.Foreground == source &&
                !platform.ModifiersDown && IsCurrent(request))
                platform.RetryForegroundHandoff(target, source, sequence);
        }

        // Activation may complete after the source panel hides. Wait without sending or
        // forcing focus again; passing through an unrelated foreground cancels the handoff.
        foreground = platform.Foreground;
        if (!IsHandoffWindow(foreground, request) || !IsCurrent(request)) return false;
        pending = request;
        this.yieldSource = yieldSource;
        if (foreground == target.Handle && FocusOf(target) == ControlFocus.Expected)
            focusedSince = clock.GetTimestamp();
        return true;
    }

    internal void Cancel()
    {
        pending = null;
        focusedSince = missingSince = null;
        focusRestoreTried = false;
        yieldSource = null;
    }

    internal PasteStatus Tick()
    {
        if (pending is not { } request) return PasteStatus.Idle;
        if (Check(request) is { } status) return status;
        // Revalidate immediately before the one input batch. A transient null
        // foreground is still a handoff in progress, not a different destination.
        if (Check(request) is { } changed) return changed;

        Cancel();
        return platform.SendPaste() ? PasteStatus.Pasted : PasteStatus.Skipped;
    }

    private PasteStatus? Check(Request request)
    {
        bool modifiersDown = platform.ModifiersDown;
        if (clock.GetElapsedTime(request.Started) >= Deadline || !IsCurrent(request))
            return Finish(PasteStatus.Skipped);
        var focus = FocusOf(request.Target);
        var foreground = platform.Foreground;
        if (!IsHandoffWindow(foreground, request) || (foreground == request.Target.Handle && focus == ControlFocus.Changed))
            return Finish(PasteStatus.Skipped);
        if (foreground != request.Target.Handle)
        {
            focusedSince = missingSince = null;
            if (foreground == request.Source && !modifiersDown && yieldSource is { } release &&
                clock.GetElapsedTime(request.Started) >= SourceYieldDelay)
            {
                yieldSource = null;
                release();
            }
            return PasteStatus.Waiting;
        }
        yieldSource = null;
        if (focus == ControlFocus.Pending)
        {
            focusedSince = null;
            missingSince ??= clock.GetTimestamp();
            // Let the receiving application restore focus itself first. Only a
            // captured native child can be restored; never route to a new control.
            if (!focusRestoreTried && !modifiersDown && request.Target.FocusedControl != 0 &&
                request.Target.FocusedControl != request.Target.Handle && clock.GetElapsedTime(missingSince.Value) >= Settle)
                focusRestoreTried = platform.TryRestoreControlFocus(request.Target, request.Sequence);
            return PasteStatus.Waiting;
        }
        missingSince = null;
        focusedSince ??= clock.GetTimestamp();
        return modifiersDown || clock.GetElapsedTime(focusedSince.Value) < Settle ? PasteStatus.Waiting : null;
    }

    private static bool IsHandoffWindow(nint window, Request request) =>
        window == 0 || window == request.Source || window == request.Target.Handle;

    private ControlFocus FocusOf(PasteTarget target)
    {
        var actual = platform.FocusedControl(target);
        if (actual == 0) return ControlFocus.Pending;
        if (target.FocusedControl == 0 || actual == target.FocusedControl) return ControlFocus.Expected;
        // A restored top-level window can temporarily own focus before its edit control does.
        return actual == target.Handle ? ControlFocus.Pending : ControlFocus.Changed;
    }

    private bool IsCurrent(Request request) => request.Sequence != 0 &&
        platform.Identify(request.Target.Handle) == request.Target.Identity &&
        platform.IsPasteTarget(request.Target.Handle) &&
        platform.ClipboardSequence == request.Sequence;

    private PasteStatus Finish(PasteStatus result)
    {
        Cancel();
        return result;
    }
}
