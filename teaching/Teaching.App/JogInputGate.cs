namespace Teaching.App;

internal enum JogInputSource { Keyboard, Mouse }
internal enum JogObservation { None, StartKeyboard, Keep, End }

internal readonly record struct JogButtons(bool Up = false, bool Down = false, bool MouseLeft = false)
{
    public bool Neutral => !Up && !Down && !MouseLeft;
    public bool Conflict => Up && Down || MouseLeft && (Up || Down);
}

internal sealed class JogInputGate
{
    private const long MaxObservationGapMs = 100;
    private const long KeyboardHoldDelayMs = 250;
    private JogInputSource? source;
    private long lastObservationMs;
    private long? keyboardPressedAtMs;
    private bool awaitingKeyUp;

    public bool NeedsRelease { get; private set; } = true;
    public bool KeyboardPending => keyboardPressedAtMs.HasValue;
    public int Direction { get; private set; }

    public bool Press(JogInputSource requestedSource, int requestedDirection, JogButtons buttons, long nowMs)
    {
        if (buttons.Conflict)
            NeedsRelease = true;
        // A quick tap can already be physically up when its key-down message is processed.
        var quickTap = requestedSource == JogInputSource.Keyboard && buttons.Neutral;
        if (NeedsRelease || source is not null || (!quickTap && !Matches(requestedSource, requestedDirection, buttons)))
            return false;
        source = requestedSource;
        Direction = requestedDirection;
        lastObservationMs = nowMs;
        keyboardPressedAtMs = requestedSource == JogInputSource.Keyboard ? nowMs : null;
        awaitingKeyUp = quickTap;
        return true;
    }

    public bool ReleaseKeyboard(int releasedDirection, JogButtons buttons, bool eligible, long nowMs)
    {
        if (!KeyboardPending || releasedDirection != Direction)
            return false;
        var tap = eligible && buttons.Neutral && nowMs - lastObservationMs < MaxObservationGapMs;
        Revoke();
        return tap;
    }

    public JogObservation Observe(JogButtons buttons, bool eligible, bool pointerCapturedInside, long nowMs)
    {
        if (source is not { } owner)
        {
            if (!eligible || buttons.Conflict)
                NeedsRelease = true;
            else if (buttons.Neutral)
                NeedsRelease = false;
            return JogObservation.None;
        }

        var fresh = nowMs - lastObservationMs < MaxObservationGapMs;
        if (KeyboardPending && eligible && fresh && buttons.Neutral)
        {
            // Only key-up can authorize a tap. Polling a release disables hold promotion.
            awaitingKeyUp = true;
            return JogObservation.None;
        }

        if (!eligible || !fresh || awaitingKeyUp || !Matches(owner, Direction, buttons)
            || owner == JogInputSource.Mouse && !pointerCapturedInside)
        {
            Revoke();
            // With a sampled neutral state, the next physical press may be accepted.
            if (buttons.Neutral && eligible)
                NeedsRelease = false;
            return JogObservation.End;
        }
        lastObservationMs = nowMs;
        if (keyboardPressedAtMs is { } pressedAt)
        {
            if (nowMs - pressedAt < KeyboardHoldDelayMs)
                return JogObservation.None;
            keyboardPressedAtMs = null;
            return JogObservation.StartKeyboard;
        }
        return JogObservation.Keep;
    }

    public bool Revoke()
    {
        var active = source is not null;
        source = null;
        keyboardPressedAtMs = null;
        awaitingKeyUp = false;
        NeedsRelease = true;
        return active;
    }

    private static bool Matches(JogInputSource source, int direction, JogButtons buttons) => source switch
    {
        JogInputSource.Mouse => buttons.MouseLeft && !buttons.Up && !buttons.Down,
        _ => !buttons.MouseLeft && (direction > 0 ? buttons.Up && !buttons.Down : buttons.Down && !buttons.Up),
    };
}
