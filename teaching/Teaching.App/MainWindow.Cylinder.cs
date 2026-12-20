using Teaching.Core;
using System.Windows;
using System.Windows.Input;

namespace Teaching.App;

public partial class MainWindow
{
    private CancellationTokenSource? manualCylinderRun;
    private CancellationTokenSource? cylinderBackPress;
    private JogHandle? cylinderBackMotion;
    private long cylinderBackObservedAt;

    private bool CanRetractCylinder(MotorSnapshot state) =>
        CanEditProject(state) && !MonitoringSupply && interpolationCheck is null && state.CanInitialize &&
        motors.Cylinder is not { Phase: 1 or 2 or 3 };

    private async void CylinderBack_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!CanRetractCylinder(motors.Snapshot) || !JogWindowIsActive || !CylinderBackButton.CaptureMouse()) return;
        using var press = new CancellationTokenSource();
        cylinderBackPress = press;
        cylinderBackObservedAt = Environment.TickCount64;
        try
        {
            UpdateScreen();
            if (!ObserveCylinderBack()) return;
            if (motors.Cylinder is null)
            {
                await motors.EnableCylinderAsync(); // CYLIO only enables status reports.
                var started = Environment.TickCount64;
                while (motors.Cylinder is null && ObserveCylinderBack())
                {
                    if (Environment.TickCount64 - started >= 1500)
                        throw new TeachingException("TIMEOUT", "실린더 상태 응답이 없습니다.");
                    await Task.Delay(25, press.Token);
                }
            }
            if (!ObserveCylinderBack()) return;
            cylinderBackMotion = motors.StartCylinderRetraction();
            cylinderBackMotion.Renew();
            var result = await cylinderBackMotion.Completion;
            if (!closing && !disconnecting && !stopping)
                Feedback(result switch
                {
                    JogOutcome.Limit => "후진 시간 제한으로 정지했습니다. 실제 위치를 확인하세요.",
                    JogOutcome.Released => "후진 출력 정지 · 실린더 위치를 확인하세요.",
                    _ => "실린더 후진이 중단됐습니다."
                });
        }
        catch (OperationCanceledException) when (press.IsCancellationRequested) { }
        catch (TeachingException ex) { if (!closing && !disconnecting && !stopping) Feedback(ex.Message, warning: true); }
        finally
        {
            ReleaseCylinderBack();
            cylinderBackMotion = null;
            cylinderBackPress = null;
            UpdateScreen();
        }
    }

    private bool ObserveCylinderBack()
    {
        if (cylinderBackPress is not { IsCancellationRequested: false }) return false;
        var now = Environment.TickCount64;
        var point = Mouse.GetPosition(CylinderBackButton);
        if (!JogWindowIsActive || !CylinderBackButton.IsMouseCaptured || now - cylinderBackObservedAt >= 100 ||
            ReadPhysicalJogButtons() is not { MouseLeft: true, Conflict: false } ||
            point.X < 0 || point.X >= CylinderBackButton.ActualWidth || point.Y < 0 || point.Y >= CylinderBackButton.ActualHeight)
        {
            ReleaseCylinderBack();
            return false;
        }
        cylinderBackObservedAt = now;
        cylinderBackMotion?.Renew();
        return true;
    }

    private void CylinderBack_Release(object sender, MouseEventArgs e) => ReleaseCylinderBack();

    private void ReleaseCylinderBack()
    {
        if (cylinderBackPress is not { IsCancellationRequested: false } press) return;
        press.Cancel();
        if (cylinderBackMotion is { } hold) _ = hold.EndAsync(); // Completion is awaited by the press handler.
        if (CylinderBackButton.IsMouseCaptured) CylinderBackButton.ReleaseMouseCapture();
    }

    private bool CanTestCylinder(MotorSnapshot state) =>
        CanEditProject(state) && interpolationCheck is null && state.CanMove &&
        state.PositionUs is { } positions && positions.Take(5).SequenceEqual(activeMotion.Limits.Take(5).Select(l => l.InitialUs)) &&
        motors.Cylinder is not { Phase: 1 or 2 or 3 or 5 };

    private async void ManualCylinder_Click(object sender, RoutedEventArgs e) => await RunManualCylinderAsync();

    private async Task RunManualCylinderAsync()
    {
        if (!CanTestCylinder(motors.Snapshot)) return;
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost);
        manualCylinderRun = run;
        UpdateScreen();
        try
        {
            if (motors.Cylinder is null)
            {
                await motors.EnableCylinderAsync();
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                wait.CancelAfter(TimeSpan.FromSeconds(2));
                while (motors.Cylinder is null) await Task.Delay(30, wait.Token);
            }
            var id = await motors.StartManualCylinderAsync(run.Token);
            Feedback("실린더 수동 왕복 중");
            using var stroke = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            stroke.CancelAfter(TimeSpan.FromSeconds(8));
            while (true)
            {
                stroke.Token.ThrowIfCancellationRequested();
                var status = motors.Cylinder ?? throw new TeachingException("LINK", "실린더 상태 응답이 끊겼습니다.");
                if (status.Cycle == id && status.Phase == 4) break;
                if (status.Phase == 5) throw new TeachingException("STOPPED", "실린더가 중단됐습니다.");
                await Task.Delay(30, stroke.Token);
            }
            Feedback("수동 왕복 시간 종료 · 실린더 후진 위치를 확인하세요.");
        }
        catch (Exception ex) when (ex is TeachingException or OperationCanceledException)
        {
            var reason = ex is TeachingException ? ex.Message : run.IsCancellationRequested
                ? "실린더 수동 시험을 중단했습니다." : "실린더 수동 시험 상태 응답 시간이 초과됐습니다.";
            if (!run.IsCancellationRequested && motors.Snapshot.CanStop)
            {
                try { await motors.StopAsync(); }
                catch (TeachingException stopError) { reason += " " + stopError.Message; }
            }
            Feedback(reason, warning: true);
        }
        finally { manualCylinderRun = null; UpdateScreen(); }
    }

    private async void CylinderEnable_Click(object sender, RoutedEventArgs e)
    {
        if (!CylinderTrialBox.IsChecked) return;
        try { await motors.EnableCylinderAsync(); }
        catch (TeachingException ex) { CylinderTrialBox.IsChecked = false; Feedback(ex.Message, warning: true); }
    }
    private static string CylinderPhase(int phase) => phase switch
    {
        0 => "대기", 1 => "전진", 2 => "전환 대기", 3 => "후진", 4 => "왕복 시간 종료", _ => "중단·원점 확인",
    };

    private async Task RunCylinderTrialAsync(List<PlaybackStep> steps) =>
        await RunCylinderCycleAsync(steps, CancellationToken.None, false);

    private async Task<bool> RunCylinderCycleAsync(List<PlaybackStep> steps, CancellationToken externalToken, bool allowBatch)
    {
        if (motors.Cylinder is not { Phase: 0 or 4 })
            throw new TeachingException("INPUT", "실린더 상태를 확인하세요. 새 우노 펌웨어와 Pi relay.py가 필요합니다.");
        var returns = PrepareCylinderReturn(steps);
        return await RunPreparedCylinderAsync(steps, returns, externalToken, allowBatch);
    }

    private (TaughtPose Lift, TaughtPose Home) PrepareCylinderReturn(List<PlaybackStep> steps)
    {
        var initial = activeMotion.Limits.Select(l => l.InitialUs).ToArray();
        // A previously taught return at the end is reused through the same two return groups.
        if (steps.Count > 0 && steps[^1].Pose.Name.Replace(" ", "") == "초기자세")
        {
            if (!steps[^1].Pose.PositionUs.SequenceEqual(initial))
                throw new TeachingException("INPUT", "저장된 초기 자세와 연결 설정의 초기 펄스가 다릅니다. 복귀 목표를 확인하세요.");
            steps.RemoveAt(steps.Count - 1);
        }
        if (steps.Count == 0 || steps[^1].Pose.PositionUs[5] != settings.Gripper.OpenUs)
            throw new TeachingException("INPUT", "내려놓기 마지막 자세에 연결 설정의 집게 열기 펄스를 저장하세요.");
        var liftTarget = (int[])initial.Clone();
        liftTarget[0] = steps[^1].Pose.PositionUs[0];
        var lift = new TaughtPose { Name = "복귀 M2~M6", PositionUs = liftTarget,
            MotorGroups = [new([2, 3, 4, 5, 6], activeMotion.InitMs, 0)] };
        var turn = new TaughtPose { Name = "복귀 M1", PositionUs = initial,
            MotorGroups = [new([1], activeMotion.InitMs, 0)] };
        steps.Add(new(lift, "실린더 연동 복귀", 1, false, "복귀 중"));
        steps.Add(new(turn, "실린더 연동 복귀", 2, false, "복귀 중"));
        return (lift, turn);
    }

    private async Task<bool> RunPreparedCylinderAsync(List<PlaybackStep> steps, (TaughtPose Lift, TaughtPose Home) returns,
        CancellationToken externalToken, bool allowBatch, Action? onCylinderStart = null)
    {
        int? cycle = null;
        var strokeClock = new System.Diagnostics.Stopwatch();
        var completed = false;
        async Task TryStartStrokeAsync(CancellationToken token)
        {
            if (allowBatch)
            {
                await WaitForSupplyResumeAsync(token);
                // STOP after dispatch must abort the stroke, including during the base return.
                supplyCanPause = false;
            }
            cycle = await motors.TryStartDetectedCylinderAsync(token);
            if (cycle.HasValue)
            {
                strokeClock.Start();
                onCylinderStart?.Invoke();
            }
            else if (allowBatch) supplyCanPause = true;
        }

        try
        {
            var result = await PlaySequenceAsync(steps, "실린더 연동 보간 시험", null, async (step, token) =>
            {
                if (ReferenceEquals(step.Pose, returns.Lift))
                {
                    await TryStartStrokeAsync(token);
                    return;
                }
                if (!ReferenceEquals(step.Pose, returns.Home)) return;

                if (!cycle.HasValue)
                {
                    playbackMessage = "투입구 감지 대기";
                    if (allowBatch) supplyActivity = playbackMessage;
                    UpdateScreen();
                    while (!cycle.HasValue)
                    {
                        await TryStartStrokeAsync(token);
                        if (!cycle.HasValue) await Task.Delay(30, token);
                    }
                }
                playbackMessage = "실린더 왕복 중";
                if (allowBatch) supplyActivity = playbackMessage;
                UpdateScreen();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var state = motors.Cylinder ?? throw new TeachingException("LINK", "실린더 상태 응답이 끊겼습니다.");
                    if (state.Cycle == cycle && state.Phase == 4) break;
                    if (state.Phase == 5) throw new TeachingException("STOPPED", "실린더가 중단됐습니다. 원점을 확인하세요.");
                    if (strokeClock.Elapsed >= TimeSpan.FromSeconds(8))
                        throw new TeachingException("TIMEOUT", "실린더 시작 후 왕복 종료 응답을 8초 안에 받지 못했습니다.");
                    await Task.Delay(30, token);
                }
                completed = true;
            }, externalToken, allowBatch);
            if (!completed)
            {
                if (allowBatch) throw new TeachingException("STATE", result);
                Feedback(result, warning: true);
            }
        }
        catch (OperationCanceledException)
        {
            var reason = externalToken.IsCancellationRequested || stopping ? "실린더 연동 시험을 중단했습니다."
                : cycle.HasValue ? "실린더 연동 복귀를 중단했습니다."
                : "실린더 시작 전에 공급을 중단했습니다.";
            if (allowBatch) throw new TeachingException("STATE", reason);
            Feedback(reason, warning: true);
        }
        finally
        {
            if (!completed && motors.Snapshot.CanStop)
                await motors.StopAsync();
            if (completed) Feedback("실린더 왕복 시간 종료 · 실제 투입과 후진 위치를 확인하세요.");
        }
        return completed;
    }
}
