using MouseGesture.Core.Actions;
using MouseGesture.Core.Hooks;
using MouseGesture.Core.Input;
using R3;

namespace MouseGesture.Core.Recognition;

/// <summary>
/// Turns a short click of the middle button (wheel click) into an action. The DOWN is
/// swallowed; then:
/// <list type="bullet">
/// <item>released without moving → <see cref="Clicked"/> fires with the action;</item>
/// <item>moved beyond the dead zone, or held for <see cref="HoldTimeoutMs"/> → the press is
/// handed back to the system (synthetic DOWN, later UP) so middle-drag panning and
/// autoscroll keep working.</item>
/// </list>
///
/// The hook callback only decides suppression and queues work; synthetic input runs on
/// the shared <see cref="IWorkQueue"/>, never on the hook thread.
/// </summary>
public sealed class MiddleClickTrigger : IDisposable
{
    private enum HoldState
    {
        Idle,
        /// <summary>DOWN swallowed; a release now counts as a click.</summary>
        Capturing,
        /// <summary>Hold handed back: synthetic DOWN sent, the real UP will be replaced by a synthetic UP.</summary>
        PassThrough,
    }

    private const TriggerButton Button = TriggerButton.Middle;

    private readonly object _gate = new();
    private readonly Subject<IGestureAction> _clicked = new();
    private readonly IDisposable _subscription;
    private readonly IWorkQueue _queue;
    private readonly IInputSynthesizer _input;
    private readonly TimeProvider _time;
    private readonly ITimer _holdTimer;

    private HoldState _state;
    private IGestureAction? _pressedAction;
    private (int X, int Y) _origin;
    private int _deadZone;
    private long _holdArmedAt;
    private IGestureAction? _action;

    public MiddleClickTrigger(IMouseEventSource source, IWorkQueue queue, IInputSynthesizer input, TimeProvider? time = null)
    {
        _queue = queue;
        _input = input;
        _time = time ?? TimeProvider.System;
        _holdTimer = _time.CreateTimer(static s => ((MiddleClickTrigger)s!).OnHoldTimeout(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _subscription = source.Events.Subscribe(this, static (args, self) => self.OnMouseEvent(args));
    }

    /// <summary>The action a wheel click runs. Null leaves the middle button untouched.</summary>
    public IGestureAction? Action
    {
        get { lock (_gate) return _action; }
        set { lock (_gate) _action = value; }
    }

    /// <summary>Same meaning as <see cref="GestureRecognizer.HoldTimeoutMs"/>; 0 disables the passthrough.</summary>
    public int HoldTimeoutMs { get; set; } = 500;

    /// <summary>Pixels (at 96 DPI) the cursor may drift while pressed and still count as a click.</summary>
    public int InitialDeadZone { get; set; } = 10;

    /// <summary>Optional probe on middle DOWN; returning true leaves the press untouched.</summary>
    public Func<int, int, bool>? ShouldBypass { get; set; }

    /// <summary>Optional DPI scale (1.0 = 96 DPI) at a screen point; the dead zone is multiplied by it.</summary>
    public Func<int, int, double>? DpiScale { get; set; }

    /// <summary>Raised on the hook thread with the action bound at the time of the press.</summary>
    public Observable<IGestureAction> Clicked => _clicked;

    private void OnMouseEvent(MouseHookEventArgs args)
    {
        var ev = args.Event;
        IGestureAction? clicked = null;

        lock (_gate)
        {
            // The UP of a press we swallowed is always handled, even if the action was
            // cleared mid-hold, so the app never sees an unbalanced DOWN/UP.
            if (_state != HoldState.Idle && Button.Matches(ev, down: false))
            {
                args.Suppress = true;
                var state = _state;
                _state = HoldState.Idle;
                StopHoldTimer();
                if (state == HoldState.PassThrough)
                    _queue.Post(() => _input.ButtonUp(Button));
                else if (_action is not null)
                    clicked = _pressedAction;
                else
                    _queue.Post(() => _input.ButtonClick(Button));
            }
            else if (_state == HoldState.Capturing && ev.Type == MouseEventType.Move)
            {
                var dx = (long)(ev.X - _origin.X);
                var dy = (long)(ev.Y - _origin.Y);
                if (dx * dx + dy * dy >= (long)_deadZone * _deadZone)
                    PassThrough();
            }
            else if (Button.Matches(ev, down: true))
            {
                // A previous UP was lost (e.g. secure desktop): balance it, then restart.
                if (_state == HoldState.PassThrough)
                    _queue.Post(() => _input.ButtonUp(Button));
                _state = HoldState.Idle;
                StopHoldTimer();
                if (_action is null || ShouldBypass?.Invoke(ev.X, ev.Y) == true)
                    return;

                _state = HoldState.Capturing;
                _pressedAction = _action;
                _origin = (ev.X, ev.Y);
                _deadZone = (int)Math.Round(InitialDeadZone * Math.Max(0.5, DpiScale?.Invoke(ev.X, ev.Y) ?? 1.0));
                args.Suppress = true;

                var timeout = HoldTimeoutMs;
                if (timeout > 0)
                {
                    _holdArmedAt = _time.GetTimestamp();
                    _holdTimer.Change(TimeSpan.FromMilliseconds(timeout), Timeout.InfiniteTimeSpan);
                }
            }
        }

        // Raise outside the lock: subscribers must not be able to deadlock the hook.
        if (clicked is not null)
            _clicked.OnNext(clicked);
    }

    private void OnHoldTimeout()
    {
        lock (_gate)
        {
            if (_state != HoldState.Capturing)
                return;
            // Ignore a stale tick from an earlier hold whose timer was re-armed.
            var timeout = HoldTimeoutMs;
            if (timeout <= 0 || _time.GetElapsedTime(_holdArmedAt).TotalMilliseconds < timeout - 1)
                return;
            PassThrough();
        }
    }

    private void PassThrough()
    {
        _state = HoldState.PassThrough;
        StopHoldTimer();
        _queue.Post(() => _input.ButtonDown(Button));
    }

    private void StopHoldTimer() => _holdTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public void Dispose()
    {
        _subscription.Dispose();
        _holdTimer.Dispose();
        _clicked.Dispose();
    }
}
