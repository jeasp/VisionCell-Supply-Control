using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private readonly DispatcherTimer jogTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly JogInputGate jogInput = new();
    private HeldJog? heldJog;
    private int selectedJoint;
    private IntPtr mainHandle;

    private bool HoldModeSelected => HoldModeButton.IsChecked == true;
    private int SelectedJogSpeed => FastSpeedButton.IsChecked == true ? 120 : NormalSpeedButton.IsChecked == true ? 60 : 20;
    private int AppliedJogSpeed(int joint) => Math.Min(SelectedJogSpeed, activeMotion.Limits[joint].MaxUsPerSecond);
    private bool JogWindowIsActive => !closing && !disconnecting && IsActive
        && WindowState != WindowState.Minimized && mainHandle != IntPtr.Zero && GetForegroundWindow() == mainHandle;
    private bool MotorKeysAreEligible => !MonitoringSupply && JogWindowIsActive && IsKeyboardFocusWithin
        && Keyboard.Modifiers == ModifierKeys.None
        && !FocusConsumesJog(Keyboard.FocusedElement as DependencyObject);
    private bool JogFocusIsEligible => HoldModeSelected && MotorKeysAreEligible;
    private bool StepKeysAreEligible => !HoldModeSelected && MotorCard.IsKeyboardFocusWithin && MotorKeysAreEligible;

    private void StartJogInput()
    {
        mainHandle = new WindowInteropHelper(this).Handle;
        ComponentDispatcher.ThreadFilterMessage += FilterKeyMessage;
        jogTimer.Start();
    }

    private void StopJogInput()
    {
        jogTimer.Stop();
        ComponentDispatcher.ThreadFilterMessage -= FilterKeyMessage;
    }

    private void FilterKeyMessage(ref MSG message, ref bool handled)
    {
        const int keyDown = 0x100;
        const int keyUp = 0x101;
        const long extendedKey = 1L << 24;
        const long previouslyDown = 1L << 30;
        if (handled || message.hwnd != mainHandle || message.message is not (keyDown or keyUp))
            return;
        var key = message.wParam.ToInt32();
        var lParam = message.lParam.ToInt64();
        var scanCode = (lParam >> 16) & 0xff;
        // NumLock-off keypad navigation keys never act as movement arrows.
        if ((lParam & extendedKey) != 0)
            return;
        if (!HoldModeSelected)
        {
            if (StepKeysAreEligible && (key, scanCode) is (0x26, 0x48) or (0x28, 0x50))
                handled = true;
            return;
        }
        if (!JogFocusIsEligible)
            return;
        var joint = scanCode switch
        {
            0x4f => 0, 0x50 => 1, 0x51 => 2, 0x4b => 3, 0x4c => 4, 0x4d => 5, _ => -1,
        };
        if (joint < 0 && !(key == 0x26 && scanCode == 0x48))
            return;
        handled = true;
        if (joint >= 0 && message.message == keyDown && (lParam & previouslyDown) == 0)
            SelectJoint(joint);
    }

    private static bool FocusConsumesJog(DependencyObject? target)
    {
        for (var element = target; element is not null;)
        {
            if (element is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem or TabItem or MenuItem or MenuBase
                or DataGrid or DataGridCell or DataGridRow or ScrollBar or Popup)
                return true;
            element = element is Visual or Visual3D ? VisualTreeHelper.GetParent(element)
                : (element as FrameworkContentElement)?.Parent;
        }
        return false;
    }

    private bool HandleJogKeyDown(KeyEventArgs e)
    {
        if (!JogFocusIsEligible)
            return false;
        var joint = e.Key is >= Key.D1 and <= Key.D6 ? e.Key - Key.D1
            : e.Key is >= Key.NumPad1 and <= Key.NumPad6 ? e.Key - Key.NumPad1 : -1;
        if (joint >= 0)
        {
            if (!e.IsRepeat)
                SelectJoint(joint);
            return true;
        }
        if (e.Key is not (Key.Up or Key.Down))
            return false;

        PressKeyboardJog(e.Key == Key.Up ? 1 : -1, e.IsRepeat, ReadPhysicalJogButtons());
        return true;
    }

    private void PressKeyboardJog(int direction, bool isRepeat, JogButtons buttons)
    {
        if (buttons.Conflict || (jogInput.KeyboardPending && jogInput.Direction != direction)
            || (heldJog is { Ending: false } owner
                && (owner.Source == JogInputSource.Mouse || owner.Direction != direction)))
        {
            EndHeldJog(sendEnd: true);
            return;
        }
        if (isRepeat || !CanStartJog() || !jogInput.Press(JogInputSource.Keyboard, direction, buttons, Environment.TickCount64))
            return;
        if (!layoutCheck)
            MotorCard.Focus();
        UpdateScreen();
    }

    private async void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || !HoldModeSelected)
            return;
        var eligible = JogFocusIsEligible;
        e.Handled = eligible;
        var release = ReleaseKeyboardJogAsync(e.Key == Key.Up ? 1 : -1, ReadPhysicalJogButtons(), eligible);
        PollJogInput();
        await release;
    }

    private async Task ReleaseKeyboardJogAsync(int direction, JogButtons buttons, bool eligible)
    {
        if (jogInput.KeyboardPending && jogInput.Direction == direction)
        {
            if (jogInput.ReleaseKeyboard(direction, buttons, eligible, Environment.TickCount64))
                await MoveJointStepAsync(selectedJoint, direction, stepUs: 1);
            UpdateScreen();
            return;
        }
        if (heldJog is { Source: JogInputSource.Keyboard, Ending: false } jog
            && jog.Direction == direction)
            EndHeldJog(sendEnd: true);
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (jogInput.KeyboardPending || heldJog is { Source: JogInputSource.Keyboard, Ending: false })
            EndHeldJog(sendEnd: true);
    }

    private void Window_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if ((jogInput.KeyboardPending || heldJog is not null) && FocusConsumesJog(e.NewFocus as DependencyObject))
            EndHeldJog(sendEnd: true);
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        EndHeldJog(sendEnd: true);
        PollJogInput();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        ReleaseCylinderBack();
        EndHeldJog(sendEnd: true);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            EndHeldJog(sendEnd: true);
    }

    private void JogMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        EndHeldJog(sendEnd: true);
        StepSelector.Visibility = HoldModeSelected ? Visibility.Collapsed : Visibility.Visible;
        SpeedSelector.Visibility = HoldModeSelected ? Visibility.Visible : Visibility.Collapsed;
        PollJogInput();
        UpdateScreen();
    }

    private void JogSpeed_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        EndHeldJog(sendEnd: true);
        PollJogInput();
        UpdateScreen();
    }

    private void SelectMotor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MotorRow joint })
            SelectJoint(joint.Index);
    }

    private void SelectJoint(int joint)
    {
        if (selectedJoint == joint)
            return;
        EndHeldJog(sendEnd: true);
        selectedJoint = joint;
        PollJogInput();
        UpdateScreen();
    }

    private async void JogStep_Click(object sender, RoutedEventArgs e)
    {
        if (!HoldModeSelected && sender is Button { DataContext: MotorRow joint } button)
            await MoveJointStepAsync(joint.Index, ButtonDirection(button));
    }

    private Task MoveJointStepAsync(int joint, int direction, int? stepUs = null)
    {
        if (!motors.Snapshot.CanJog)
            return Task.CompletedTask;
        SelectJoint(joint);
        var step = stepUs ?? (TwentyStepButton.IsChecked == true ? 20 : TenStepButton.IsChecked == true ? 10
            : FiveStepButton.IsChecked == true ? 5 : 1);
        return ManualMoveAsync(() => motors.StepAsync(joint, direction * step), $"M{joint + 1} 명령 출력 완료");
    }

    private void JogButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HoldModeSelected || sender is not Button { DataContext: MotorRow joint } button)
            return;
        e.Handled = true;
        if (!JogWindowIsActive || !CanStartJog())
            return;
        button.Focus();
        var direction = ButtonDirection(button);
        if (JogFocusIsEligible && jogInput.Press(JogInputSource.Mouse, direction, ReadPhysicalJogButtons(), Environment.TickCount64))
            _ = BeginHeldJogAsync(joint.Index, direction, JogInputSource.Mouse, button);
    }

    private void JogButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!HoldModeSelected)
            return;
        if (heldJog is { Button: not null } jog && ReferenceEquals(jog.Button, sender))
            EndHeldJog(sendEnd: true);
        PollJogInput();
        e.Handled = true;
    }

    private void JogButton_MouseLeave(object sender, MouseEventArgs e)
    {
        if (heldJog is { Button: not null } jog && ReferenceEquals(jog.Button, sender))
            EndHeldJog(sendEnd: true);
    }

    private void JogButton_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (heldJog is { Button: not null } jog && ReferenceEquals(jog.Button, sender) && Mouse.Captured != jog.Button)
            EndHeldJog(sendEnd: true);
    }

    private static int ButtonDirection(Button button) => button.Tag is "-1" ? -1 : 1;

    private static bool SuppressRepeatedStepKey(Key key, bool repeat, object source) =>
        repeat && (key is Key.Enter or Key.Space) && source is Button { Tag: "-1" or "1" };

    private static JogButtons ReadPhysicalJogButtons()
    {
        const int swapButton = 23;
        var primaryMouseButton = GetSystemMetrics(swapButton) == 0 ? 0x01 : 0x02;
        return new(IsPhysicallyDown(0x26), IsPhysicallyDown(0x28), IsPhysicallyDown(primaryMouseButton));
    }

    private static bool IsPhysicallyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private bool PointerCapturedInside()
    {
        if (heldJog?.Button is not { } button || Mouse.Captured != button)
            return false;
        var point = Mouse.GetPosition(button);
        return point.X >= 0 && point.X < button.ActualWidth && point.Y >= 0 && point.Y < button.ActualHeight;
    }

    private void PollJogInput()
    {
        if (ready && !layoutCheck)
            _ = ObserveJogInput(ReadPhysicalJogButtons(), JogFocusIsEligible, PointerCapturedInside());
    }

    private Task ObserveJogInput(JogButtons buttons, bool eligible, bool pointerCapturedInside)
    {
        var wasPending = jogInput.KeyboardPending;
        switch (jogInput.Observe(buttons, eligible, pointerCapturedInside, Environment.TickCount64))
        {
            case JogObservation.StartKeyboard:
                if (CanStartJog())
                    return BeginHeldJogAsync(selectedJoint, jogInput.Direction, JogInputSource.Keyboard, null);
                EndHeldJog(sendEnd: true);
                UpdateScreen();
                break;
            case JogObservation.Keep:
                if (heldJog is { Ending: false, Handle: { } handle })
                    handle.Renew();
                break;
            case JogObservation.End:
                EndHeldJog(sendEnd: true);
                if (wasPending)
                    UpdateScreen();
                break;
        }
        return Task.CompletedTask;
    }

    private bool CanStartJog()
    {
        var state = motors.Snapshot;
        return HoldModeSelected && state.CanJog && CanEditProject(state);
    }

    private async Task BeginHeldJogAsync(int joint, int direction, JogInputSource source, Button? button)
    {
        var jog = new HeldJog(joint, direction, AppliedJogSpeed(joint), source, button);
        heldJog = jog;
        selectedJoint = joint;
        try
        {
            if (button is not null && !button.CaptureMouse())
                return;
            var handle = await motors.StartJogAsync(joint, direction, jog.Speed);
            jog.Handle = handle;
            if (jog.Ending && jog.SendEnd)
                _ = RequestJogEndAsync(jog);
            else if (!jog.Ending)
                PollJogInput();
            UpdateScreen();
            var outcome = await handle.Completion;
            if (!stopping && !disconnecting && !closing && !jog.SuppressFeedback)
            {
                if (outcome == JogOutcome.Limit)
                    Feedback($"M{joint + 1} 펄스 제한에 도달했습니다. 입력을 놓은 뒤 다시 조작하세요.");
                else if (outcome == JogOutcome.Released)
                    Feedback($"M{joint + 1} 조그 정지 확인 · {motors.Snapshot.PositionUs?[joint]} µs");
            }
        }
        catch (TeachingException ex)
        {
            if (ex.Code != "STOPPED" && !stopping && !disconnecting && !closing && !jog.SuppressFeedback)
                Feedback(ex.Message, warning: true);
        }
        finally
        {
            EndHeldJog(sendEnd: false);
            heldJog = null;
            PollJogInput();
            UpdateScreen();
        }
    }

    private void EndHeldJog(bool sendEnd)
    {
        var wasPending = jogInput.KeyboardPending;
        jogInput.Revoke();
        if (heldJog is not { } jog)
        {
            if (wasPending)
                UpdateScreen();
            return;
        }
        if (!sendEnd)
            jog.SuppressFeedback = true;
        if (jog.Ending)
            return;
        jog.Ending = true;
        jog.SendEnd = sendEnd;
        if (jog.Button is { } button && Mouse.Captured == button)
            button.ReleaseMouseCapture();
        if (sendEnd && jog.Handle is not null)
            _ = RequestJogEndAsync(jog);
        UpdateScreen();
    }

    private async Task RequestJogEndAsync(HeldJog jog)
    {
        try
        {
            await jog.Handle!.EndAsync();
        }
        catch (TeachingException ex)
        {
            if (ex.Code != "STOPPED" && !stopping && !disconnecting && !closing && !jog.SuppressFeedback)
                Feedback(ex.Message, warning: true);
        }
    }

    private sealed record HeldJog(int Axis, int Direction, int Speed, JogInputSource Source, Button? Button)
    {
        public JogHandle? Handle { get; set; }
        public bool Ending { get; set; }
        public bool SendEnd { get; set; }
        public bool SuppressFeedback { get; set; }
    }
}
