namespace Teaching.App;

internal static class JogInputCheck
{
    public static void Run()
    {
        var gate = new JogInputGate();
        var up = new JogButtons(Up: true);
        var down = new JogButtons(Down: true);
        var both = new JogButtons(Up: true, Down: true);
        var mouse = new JogButtons(MouseLeft: true);

        Require(!gate.Press(JogInputSource.Keyboard, 1, up, 0), "held key at focus activation must not start");
        Require(gate.Observe(default, true, false, 10) == JogObservation.None, "neutral rearms input");
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 20), "fresh Up starts");
        Require(!gate.Press(JogInputSource.Keyboard, 1, up, 25), "another press cannot enqueue a jog");
        Require(gate.Observe(up, true, false, 50) == JogObservation.None, "brief Up waits for key-up");
        Require(gate.Observe(both, true, false, 60) == JogObservation.End, "both directions cancel");
        Require(!gate.ReleaseKeyboard(1, default, true, 65), "a canceled press cannot become a tap");
        Require(!gate.Press(JogInputSource.Keyboard, -1, down, 70), "releasing one arrow is insufficient");
        gate.Observe(default, true, false, 80);
        Require(gate.Press(JogInputSource.Keyboard, -1, down, 90), "fresh Down after neutral starts");
        Require(gate.Observe(down, false, false, 100) == JogObservation.End, "loss of focus cancels");
        Require(gate.Observe(down, true, false, 110) == JogObservation.None && gate.NeedsRelease,
            "returning focus while still held does not rearm");
        gate.Observe(default, true, false, 120);

        Require(gate.Press(JogInputSource.Mouse, -1, mouse, 130), "fresh mouse starts");
        Require(gate.Observe(mouse, true, true, 150) == JogObservation.Keep, "captured pointer inside renews");
        Require(gate.Observe(mouse, true, false, 160) == JogObservation.End, "pointer leave or capture loss cancels");
        Require(!gate.Press(JogInputSource.Mouse, -1, mouse, 170), "hovering back while held does not start");
        gate.Observe(default, true, false, 180);
        Require(gate.Press(JogInputSource.Mouse, 1, mouse, 190), "fresh mouse after neutral starts");
        Require(gate.Observe(new(Up: true, MouseLeft: true), true, true, 200) == JogObservation.End,
            "keyboard and mouse conflict cancels");
        gate.Observe(default, true, false, 210);
        Require(gate.Press(JogInputSource.Mouse, 1, mouse, 220), "fresh mouse can start again");
        Require(gate.Observe(default, true, true, 240) == JogObservation.End, "physical release works without a mouse-up event");
        gate.Observe(default, true, false, 250);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 260), "fresh keyboard can start again");
        Require(gate.Revoke() && !gate.Press(JogInputSource.Keyboard, 1, up, 270), "axis change requires neutral");
        gate.Observe(default, true, false, 280);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 290), "fresh keyboard starts after axis change");
        Require(gate.Observe(up, true, false, 391) == JogObservation.End, "stale validation cannot renew");
        gate.Observe(default, true, false, 400);
        Require(!gate.Press(JogInputSource.Keyboard, 1, both, 410) && gate.NeedsRelease,
            "a simultaneous initial press never starts or arms one direction");
        gate.Observe(default, true, false, 420);
        Require(!gate.Press(JogInputSource.Keyboard, 1, down, 430), "physical state must match the requested direction");

        gate.Observe(default, true, false, 440);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 450), "fresh arrow prepares a tap");
        Require(gate.Observe(up, true, false, 500) == JogObservation.None, "pending tap sends no keep");
        Require(gate.Observe(default, true, false, 520) == JogObservation.None, "release polling waits for key-up");
        Require(gate.ReleaseKeyboard(1, default, true, 530) && !gate.ReleaseKeyboard(1, default, true, 531),
            "only the matching key-up can consume a tap, exactly once");

        gate.Observe(default, true, false, 540);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 550), "fresh hold accepted");
        foreach (var now in new long[] { 600, 650, 700, 750, 799 })
            Require(gate.Observe(up, true, false, now) == JogObservation.None, "no hold before 250ms");
        Require(gate.Observe(up, true, false, 800) == JogObservation.StartKeyboard, "held arrow starts at 250ms");
        Require(gate.Observe(up, true, false, 830) == JogObservation.Keep, "held arrow renews the active jog");
        Require(!gate.ReleaseKeyboard(1, default, true, 850), "ending a hold never adds a step");
        Require(gate.Observe(default, true, false, 851) == JogObservation.End, "physical release still ends a held jog");

        Require(gate.Press(JogInputSource.Keyboard, 1, up, 860), "fresh press after release");
        Require(gate.Observe(default, true, false, 900) == JogObservation.None, "missing key-up produces no tap");
        Require(gate.Observe(default, true, false, 960) == JogObservation.End
            && !gate.ReleaseKeyboard(1, default, true, 970), "an unconfirmed release times out without motion");

        gate.Observe(default, true, false, 1000);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 1010), "workflow hold begins pending");
        Require(gate.Observe(up, true, false, 1035) == JogObservation.None, "fresh polling keeps the hold pending");
        Require(gate.Observe(up, true, false, 1185) == JogObservation.End
            && !gate.KeyboardPending && gate.NeedsRelease,
            "a 150ms scheduling gap expires the press instead of promoting it to a hold");
        Require(gate.Observe(up, true, false, 1210) == JogObservation.None
            && !gate.Press(JogInputSource.Keyboard, 1, up, 1210),
            "resuming observations of the same held key cannot revive an expired press");
        gate.Observe(default, true, false, 1220);
        Require(gate.Press(JogInputSource.Keyboard, 1, up, 1230), "only neutral and a fresh press rearm after the gap");
        foreach (var now in new long[] { 1280, 1330, 1380, 1430 })
            Require(gate.Observe(up, true, false, now) == JogObservation.None, "the new press gets its own hold delay");
        Require(gate.Observe(up, true, false, 1480) == JogObservation.StartKeyboard,
            "a fresh press can start after its own 250ms of valid observations");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
}
