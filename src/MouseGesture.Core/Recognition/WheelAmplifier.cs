using MouseGesture.Core.Hooks;
using MouseGesture.Core.Input;
using MouseGesture.Core.Native;
using R3;

namespace MouseGesture.Core.Recognition;

/// <summary>
/// While a side modifier button (the "back" X1 or "forward" X2) is held, wheel notches
/// (vertical and horizontal) are suppressed and re-emitted with an amplified delta so
/// scrolling moves further per notch.
/// On release, if the wheel was not used while the button was down (however long it was
/// held), a normal click of that button is synthesized so its usual action (e.g. browser
/// back) still works. The hold itself is never handed back to the system.
///
/// The hook callback only decides suppression and queues work; all synthetic input runs
/// on the shared <see cref="IWorkQueue"/>, never on the hook thread.
/// </summary>
public sealed class WheelAmplifier : IDisposable
{
    // Notches emitted per queue turn (each costs ~1 ms, see Win32InputSynthesizer.Wheel).
    // Anything beyond is re-queued so clicks and gesture chords can interleave.
    private const int MaxNotchesPerCycle = WheelSettings.MaxMultiplier;

    private readonly object _gate = new();
    private readonly IDisposable _subscription;
    private readonly IWorkQueue _queue;
    private readonly IInputSynthesizer _input;
    private readonly Action _flush;

    private bool _capturing;
    private TriggerButton _heldButton;
    private bool _wheelUsed;

    // Accumulated wheel delta, written on the hook thread and drained on the queue thread.
    private int _pendingVertical;
    private int _pendingHorizontal;
    private int _flushScheduled;
    // Sub-notch carry; queue thread only.
    private int _remainderVertical;
    private int _remainderHorizontal;

    private bool _isEnabled = WheelSettings.Default.Enabled;
    private TriggerButton _modifier = WheelSettings.Default.Modifier;
    private int _multiplier = WheelSettings.Default.Multiplier;

    public WheelAmplifier(IMouseEventSource source, IWorkQueue queue, IInputSynthesizer input)
    {
        _queue = queue;
        _input = input;
        _flush = Flush;
        _subscription = source.Events.Subscribe(this, static (args, self) => self.OnMouseEvent(args));
    }

    /// <summary>When false, wheel events pass through untouched and the modifier behaves normally.</summary>
    public bool IsEnabled
    {
        get { lock (_gate) return _isEnabled; }
        set { lock (_gate) _isEnabled = value; }
    }

    /// <summary>The side button held to amplify the wheel. Coerced to a valid side button.</summary>
    public TriggerButton Modifier
    {
        get { lock (_gate) return _modifier; }
        set { lock (_gate) _modifier = WheelSettings.IsValidModifier(value) ? value : WheelSettings.Default.Modifier; }
    }

    /// <summary>Scroll distance multiplier applied while the modifier is held (clamped to a sane range).</summary>
    public int Multiplier
    {
        get { lock (_gate) return _multiplier; }
        set { lock (_gate) _multiplier = Math.Clamp(value, WheelSettings.MinMultiplier, WheelSettings.MaxMultiplier); }
    }

    /// <summary>Optional probe on modifier DOWN; returning true leaves the press untouched.</summary>
    public Func<int, int, bool>? ShouldBypass { get; set; }

    public void Apply(WheelSettings settings)
    {
        var normalized = settings.Normalized();
        lock (_gate)
        {
            _modifier = normalized.Modifier;
            _multiplier = normalized.Multiplier;
            _isEnabled = normalized.Enabled;
        }
    }

    private void OnMouseEvent(MouseHookEventArgs args)
    {
        var ev = args.Event;
        lock (_gate)
        {
            // 1. Balance a previously-suppressed modifier DOWN with its UP — even if the
            //    feature was just disabled or the modifier was reconfigured mid-hold —
            //    otherwise the app would see a lone UP (or a stuck button).
            if (_capturing && _heldButton.Matches(ev, down: false))
            {
                args.Suppress = true;
                _capturing = false;
                var button = _heldButton;
                if (!_wheelUsed)
                    _queue.Post(() => _input.ButtonClick(button));
                return;
            }

            // At 1x there is nothing to amplify, so don't hijack the button at all.
            if (!_isEnabled || _multiplier <= 1)
                return;

            // 2. Start (or restart, replacing any stale capture) on modifier DOWN.
            if (_modifier.Matches(ev, down: true))
            {
                _capturing = false;
                if (ShouldBypass?.Invoke(ev.X, ev.Y) == true)
                    return;

                _capturing = true;
                _heldButton = _modifier;
                _wheelUsed = false;
                args.Suppress = true;
                // Drop any sub-notch fraction left from a previous hold (FIFO: runs after
                // any flush already queued for it).
                _queue.Post(() => _remainderVertical = _remainderHorizontal = 0);
                return;
            }

            // 3. Wheel while the modifier is held.
            if (_capturing && ev.Type is MouseEventType.Wheel or MouseEventType.HWheel)
            {
                // NOTE: we can't validate "is the button still physically down?" via
                // GetAsyncKeyState here — because we suppressed the button's DOWN, the
                // system's async key state never registered it. Capture is instead cleared
                // by the modifier UP, or replaced when the modifier is pressed again.
                _wheelUsed = true;
                args.Suppress = true;
                var amount = ev.WheelDelta * _multiplier;
                if (ev.Type == MouseEventType.Wheel)
                    Interlocked.Add(ref _pendingVertical, amount);
                else
                    Interlocked.Add(ref _pendingHorizontal, amount);
                ScheduleFlush();
            }
        }
    }

    private void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 0)
            _queue.Post(_flush);
    }

    // Queue thread: coalesce wheel motion accumulated since the last flush and emit it as
    // discrete WHEEL_DELTA notches, carrying any sub-notch fraction forward.
    private void Flush()
    {
        Volatile.Write(ref _flushScheduled, 0);
        var more = FlushAxis(ref _pendingVertical, ref _remainderVertical, horizontal: false);
        more |= FlushAxis(ref _pendingHorizontal, ref _remainderHorizontal, horizontal: true);
        if (more)
            ScheduleFlush();
    }

    private bool FlushAxis(ref int pending, ref int remainder, bool horizontal)
    {
        var delta = Interlocked.Exchange(ref pending, 0) + remainder;
        var count = Math.Abs(delta) / Win32.WHEEL_DELTA;
        if (count == 0)
        {
            remainder = delta;
            return false;
        }

        var notch = delta >= 0 ? Win32.WHEEL_DELTA : -Win32.WHEEL_DELTA;
        var batch = Math.Min(count, MaxNotchesPerCycle);
        remainder = delta - notch * batch;
        _input.Wheel(notch, batch, horizontal);
        return count > batch;
    }

    public void Dispose() => _subscription.Dispose();
}
