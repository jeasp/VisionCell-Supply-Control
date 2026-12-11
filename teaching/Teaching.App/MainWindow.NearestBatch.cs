using System.Windows;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private CancellationTokenSource? batchRun;
    private string? supplyPhase;
    private bool continuousSupply;
    private bool finishAfterGear;

    private string? SupplyStartBlocker(MotorSnapshot state)
    {
        if (interpolationCheck is not null) return "보간 시험이 끝날 때까지 기다리세요.";
        if (!CanEditProject(state) || !state.CanMove)
            return state.Mode == MotorMode.Offline ? "장비를 연결하세요." : MotionUnavailableReason(state);
        if (!AutoMatchEnabled) return "자동 매칭을 켜세요.";
        if (!InterpolationMode) return "검출 설정에서 기어 또는 원 보간을 선택하세요.";
        if (!CylinderTrialBox.IsChecked) return "시험 설정에서 실린더 연동을 켜세요.";
        if (motors.Cylinder is null) return "실린더 센서 응답을 확인하세요.";
        if (cameraFeed?.Snapshot.Problem == CameraFeed.MarkersMissing) return CameraFeed.MarkersMissing;
        if (cameraFeed?.Snapshot is not { Problem: null, Frame: { IsFresh: true } frame } || Cam1Origin(frame) is null)
            return "CAM1의 최신 4:3 영상을 확인하세요.";
        if (CurrentCameraProfile is null) return "검출 설정에서 카메라 설치 프로필을 입력하세요.";
        return null;
    }

    private void UpdateSupplyPanel(MotorSnapshot state, bool canEdit)
    {
        ManualCenterPanel.Visibility = AutoMatchEnabled ? Visibility.Collapsed : Visibility.Visible;
        AutoMatchSummary.Visibility = AutoMatchEnabled ? Visibility.Visible : Visibility.Collapsed;
        SupplySettingsMenu.IsEnabled = canEdit;
        SupplyHistoryButton.IsEnabled = canEdit;
        var blocked = batchRun is null ? SupplyStartBlocker(state) : "공급 시험 진행 중";
        SingleSupplyButton.IsEnabled = ContinuousSupplyButton.IsEnabled = blocked is null;
        ContinuousSupplyButton.Visibility = continuousSupply ? Visibility.Collapsed : Visibility.Visible;
        FinishGearButton.Visibility = continuousSupply ? Visibility.Visible : Visibility.Collapsed;
        FinishGearButton.IsEnabled = continuousSupply && !finishAfterGear;
        if (supplyHold is not null) FinishGearButton.Visibility = Visibility.Collapsed;
        ResumeSupplyButton.Visibility = supplyHold is null ? Visibility.Collapsed : Visibility.Visible;
        ResumeSupplyButton.IsEnabled = CanContinueSupply(state);
        FinishGearButton.Content = finishAfterGear ? "종료 예약됨" : "이번 기어까지만";
        ManualCylinderButton.IsEnabled = CanTestCylinder(state);
        ManualCylinderButton.ToolTip = ManualCylinderButton.IsEnabled
            ? "팔과 실린더 경로가 비어 있는지 확인하세요. 기어 없이도 한 번 왕복합니다."
            : "다른 시험을 종료하고 M1~M5를 초기 자세로 복귀시키세요.";
        SingleSupplyButton.ToolTip = blocked ?? "다음 집기 대상으로 표시된 기어 한 개를 공급합니다.";
        ContinuousSupplyButton.ToolTip = blocked ?? "선택한 기어를 먼저 공급하고 남은 기어는 가까운 순으로 공급합니다.";
        var sensor = motors.Cylinder is { } c
            ? $"투입구 {(c.Detected ? "감지" : "미감지")} · {CylinderPhase(c.Phase)}" : "실린더 미확인";
        var phase = supplyHold is { } hold ? $"정지됨 · {hold.Reason}" : manualCylinderRun is not null ? "실린더 수동 왕복 시험" :
            batchRun is null ? blocked ?? "시작 가능" : playbackMessage ?? supplyPhase;
        SupplyStatusText.Text = $"{phase}   ·   연동 {(CylinderTrialBox.IsChecked ? "켜짐" : "꺼짐")} · {sensor}";
    }

    private static GearPoint? Cam1Origin(CameraFrame frame)
    {
        var w = frame.Image.PixelWidth;
        var h = frame.Image.PixelHeight;
        return (long)w * 480 == (long)h * 640
            ? new((int)Math.Round(529.0 * w / 640), (int)Math.Round(105.0 * h / 480), w, h) : null;
    }

    private void NearestMode_Click(object sender, RoutedEventArgs e)
    {
        if (!NearestModeBox.IsChecked) priorityGear = null;
        InvalidateAutomaticMatch();
        DrawVideoOverlay();
    }

    private async void NearestBatch_Click(object sender, RoutedEventArgs e) => await StartSupplyAsync(true);
    private async void NearestSingle_Click(object sender, RoutedEventArgs e) => await StartSupplyAsync(false);

    private void FinishGear_Click(object sender, RoutedEventArgs e)
    {
        if (!continuousSupply) return;
        finishAfterGear = true;
        UpdateScreen();
    }

    private async Task StartSupplyAsync(bool continuous)
    {
        if (SupplyStartBlocker(motors.Snapshot) is { } reason)
        {
            Feedback(reason, warning: true);
            return;
        }
        NearestModeBox.IsChecked = true;
        await RunSupplyAsync(continuous);
    }

    private async Task RunSupplyAsync(bool continuous)
    {
        if (!CanEditProject(motors.Snapshot) || !motors.Snapshot.CanMove || cameraFeed is not { } feed
            || feed.Snapshot.Frame is not { } initialFrame || Cam1Origin(initialFrame) is not { } origin
            || !InterpolationMode || !CylinderTrialBox.IsChecked || !NearestModeBox.IsChecked || CurrentCameraProfile is null)
            return;
        var savedProject = project;
        var profile = CurrentCameraProfile!;
        var options = settings.Vision;
        var gearId = 0;
        var session = Guid.NewGuid();
        SupplyAttempt? record = null;
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost);
        var requestedGear = priorityGear;
        priorityGear = null;
        batchRun = run;
        supplyResult = null;
        supplyActivity = "대기 중";
        continuousSupply = continuous;
        finishAfterGear = false;
        supplyPhase = "공급 대상 확인 중";
        playingInterpolation = true;
        matchDetection?.Cancel();
        var normalEnd = false;
        var cycles = 0;
        bool waitingForCandidate = false;
        string? interruption = null;
        var lastFrame = initialFrame;
        UpdateScreen();
        void CheckCamera()
        {
            run.Token.ThrowIfCancellationRequested();
            var live = feed.Snapshot;
            // A moving arm can cover a sticker after a route has been verified. Still check
            // the live camera throughout that route; Scene requires a registered image for every new target.
            if (live.Problem == CameraFeed.MarkersMissing) live = feed.RawSnapshot;
            if (!ReferenceEquals(cameraFeed, feed) || !ReferenceEquals(project, savedProject) || options != settings.Vision
                || profile != CurrentCameraProfile || !AutoMatchEnabled || !NearestModeBox.IsChecked
                || !CylinderTrialBox.IsChecked || live.Problem is not null || live.Frame is not { IsFresh: true } frame
                || frame.Epoch != initialFrame.Epoch || frame.Continuity != initialFrame.Continuity
                || !SameCameraGeometry(frame, initialFrame))
                throw new TeachingException("CAMERA", "영상 연결·해상도·설정이 바뀌어 반복 시험을 중단했습니다.");
        }
        async Task<SupplyScene> Scene()
        {
            await WaitForSupplyResumeAsync(run.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            CameraFrame? next;
            do
            {
                await Task.Delay(120, timeout.Token);
                CheckCamera();
                next = feed.Snapshot is { Problem: null } aligned ? aligned.Frame : null;
            } while (next is null || next.Sequence <= lastFrame.Sequence);
            var scene = await Task.Run(() => AnalyzeWorktable(next, options, savedProject, profile, origin, timeout.Token), timeout.Token);
            CheckCamera();
            if (!next.IsFresh) throw new TeachingException("CAMERA", "검출 영상이 오래됐습니다.");
            lastFrame = next;
            return scene;
        }
        async Task<T> WithCamera<T>(Task<T> operation)
        {
            try
            {
                while (!operation.IsCompleted)
                {
                    CheckCamera();
                    await Task.WhenAny(operation, Task.Delay(80, run.Token));
                }
                CheckCamera();
                return await operation;
            }
            catch
            {
                run.Cancel();
                if (motors.Snapshot.CanStop) await motors.StopAsync();
                await operation;
                throw;
            }
        }
        try
        {
            checkSupplyCamera = CheckCamera;
            while (true)
            {
                CheckCamera();
                supplyCanPause = false;
                supplyActivity = "대기 중";
                activeSupplyTarget = null;
                activePriority = false;
                if (finishAfterGear)
                {
                    normalEnd = true;
                    if (cycles > 0) supplyResult = "공급 완료";
                    Feedback($"종료 예약 완료 · 공급 {cycles}개");
                    break;
                }
                if (!waitingForCandidate)
                {
                    supplyPhase = "다음 기어 확인 중";
                    SetMatchSummary(supplyPhase, false);
                }
                var first = await Scene();
                var second = await Scene();
                var emptyFrames = first.Objects.Count == 0 && second.Objects.Count == 0 ? 2 : second.Objects.Count == 0 ? 1 : 0;
                for (var scan = 2; emptyFrames < 3
                    && (second.Objects.Count == 0 || !SupplyVision.SameScene(first.Objects, second.Objects)); scan++)
                {
                    if (scan >= 6) throw new TeachingException("CAMERA", "기어 검출이 불안정해 작업대 상태를 확인할 수 없습니다.");
                    first = second;
                    second = await Scene();
                    emptyFrames = second.Objects.Count == 0 ? emptyFrames + 1 : 0;
                }
                monitorWorktable = second;
                var a = first.Next(requestedGear);
                var b = second.Next(requestedGear);
                if (requestedGear is not null && (!requestedGear.SameCamera(second.Frame) || a is null || b is null))
                {
                    normalEnd = true;
                    supplyResult = "선택한 기어 확인 필요";
                    Feedback("선택한 기어를 확인할 수 없습니다. 영상을 확인하고 다시 선택하세요.");
                    break;
                }
                if (second.Objects.Count == 0)
                {
                    normalEnd = true;
                    if (cycles > 0) supplyResult = "공급 완료";
                    Feedback($"공급 시험 종료 · 작업대 비었음 · 공급 {cycles}개");
                    break;
                }
                if (a is null && b is null)
                {
                    if (!continuous)
                    {
                        normalEnd = true;
                        Feedback($"1회 공급 시험 종료 · 기어 {second.Objects.Count}개 남음 · 집기 가능 0개");
                        break;
                    }
                    if (!motors.Snapshot.CanMove || motors.Cylinder is null or { Phase: 5 })
                        throw new TeachingException("STATE", "공급 대기 중 장비 상태가 바뀌었습니다. 모터와 실린더 상태를 확인하세요.");
                    waitingForCandidate = true;
                    supplyPhase = $"기어 {second.Objects.Count}개 남음 · 집기 가능 0개 · 다시 확인 중";
                    SetMatchSummary(supplyPhase, false);
                    matchedFrame = second.Frame;
                    detectedCircles = second.Objects;
                    pickupRanks = [];
                    automaticCircleOverlay = null;
                    SetInterpolationPreview(null);
                    DrawVideoOverlay();
                    await Task.Delay(400, run.Token);
                    continue;
                }
                waitingForCandidate = false;
                if (a is null || b is null)
                    throw new TeachingException("INPUT", "새 좌표가 보간 범위 밖이거나 다른 기어와 가깝습니다.");
                if (NearestGearSelector.Distance(a.Detection.X, a.Detection.Y, b.Detection.X, b.Detection.Y) > 9)
                    throw new TeachingException("INPUT", "선택 기어의 검출 좌표가 불안정합니다. 정지된 물체와 조명을 확인하세요.");
                supplyPhase = "투입구가 비기를 기다리는 중";
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(run.Token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(5));
                    while (motors.Cylinder is not { Detected: false, Phase: 0 or 4 })
                    {
                        CheckCamera();
                        if (finishAfterGear) break;
                        if (motors.Cylinder is null) throw new TeachingException("LINK", "실린더 응답이 없습니다.");
                        try { await Task.Delay(30, wait.Token); }
                        catch (OperationCanceledException) when (!run.IsCancellationRequested)
                        { throw new TeachingException("INPUT", "출발 전 5초 동안 투입구가 비고 실린더가 대기 상태가 되기를 기다렸습니다. 투입구를 확인하세요."); }
                    }
                }
                if (finishAfterGear) continue;
                // The scene may have changed while waiting for an empty inlet.
                var verified = await Scene();
                if (finishAfterGear) continue;
                var candidate = RankPickupOverlay(verified.Pickable, requestedGear);
                if (!SupplyVision.SameScene(second.Objects, verified.Objects) || candidate is null || NearestGearSelector.Distance(candidate.Detection.X, candidate.Detection.Y,
                    b.Detection.X, b.Detection.Y) > 9)
                    throw new TeachingException("INPUT", "출발 전에 물체 좌표가 바뀌었습니다. 반복 시험을 중단합니다.");
                matchedFrame = verified.Frame;
                monitorWorktable = verified;
                activeSupplyTarget = candidate.Detection;
                activePriority = requestedGear is not null;
                detectedCircles = verified.Objects;
                automaticCircleOverlay = null;
                var plan = candidate.Plan;
                SetInterpolationPreview(plan, refresh: true);
                gearId++;
                SetMatchSummary($"집기 1순위 · {gearId}번째 기어 · ({plan.Point.X}, {plan.Point.Y})", true);
                supplyPhase = "집기 준비 중";
                DrawVideoOverlay();
                var route = PlaybackSteps(plan.Pickup, "보간 집기", false)
                    .Select(step => step with { SupplyActivity = "집는 중" }).ToList();
                foreach (var step in PlaybackSteps(plan.Transit, "기준 경유", true))
                {
                    var lifting = string.Concat(step.Pose.Name.Where(c => !char.IsWhiteSpace(c))) == "들어올리기";
                    route.Add(step with { SupplyActivity = lifting ? "집는 중" : "이동 중" });
                }
                route.AddRange(PlaybackSteps(plan.Dropoff, "기준 내려놓기", false)
                    .Select(step => step with { SupplyActivity = "내려놓는 중" }));
                var returns = PrepareCylinderReturn(route);
                ValidatePlayback(route, motors.CapturePositionUs(), null);
                record = SupplyAttempt.Begin(paths.Directory, session, gearId, projectPath, profile, plan,
                    verified.Frame, verified.Objects, continuous, MonitorPage.ObserveReport);
                CheckCamera();
                if (!verified.Frame.IsFresh || feed.Snapshot.Problem is not null || motors.Cylinder is not { Detected: false, Phase: 0 or 4 })
                    throw new TeachingException("STATE", "출발 직전 영상 또는 투입구 상태가 달라졌습니다.");
                requestedGear = null;
                supplyCanPause = true;
                if (!await WithCamera(RunPreparedCylinderAsync(route, returns, run.Token, true, record.NoteCylinderStart)))
                    throw new TeachingException("INPUT", "투입 감지 또는 실린더 왕복 미확인 · 공급을 중단했습니다.");
                record.Finish();
                record = null;
                cycles++;
                if (!continuous)
                {
                    normalEnd = true;
                    supplyResult = "공급 완료";
                    Feedback($"1회 공급 시험 완료 · 기어 {gearId}");
                    break;
                }
                // Wait for post-return frames, not images captured during arm movement.
                CheckCamera();
                lastFrame = feed.Snapshot.Frame ?? feed.RawSnapshot.Frame ?? lastFrame;
            }
        }
        catch (OperationCanceledException)
        {
            interruption = supplyHold is { } held ? $"공급 중단 · {held.Reason}"
                : "공급 시험이 중단됐거나 영상·센서 대기 시간이 초과됐습니다.";
            Feedback(interruption, warning: true);
        }
        catch (TeachingException ex)
        {
            interruption = ex.Message;
            Feedback(ex.Message, warning: true);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        { Feedback("공급 시험 기록을 저장할 수 없습니다. 저장 공간과 권한을 확인하세요.", warning: true); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Feedback("반복 검출에 실패했습니다. 영상과 티칭 데이터를 확인하세요.", warning: true);
        }
        finally
        {
            run.Cancel();
            if (!normalEnd && motors.Snapshot.CanStop)
            {
                try { await motors.StopAsync(); }
                catch (TeachingException ex) { Feedback(ex.Message, warning: true); }
            }
            if (record is not null)
            {
                try { record.Interrupt(interruption ?? "시험 미완료"); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                { Feedback("미완료 시도의 기록을 갱신할 수 없습니다.", warning: true); }
            }
            batchRun = null;
            supplyHold = null;
            checkSupplyCamera = null;
            supplyCanPause = false;
            if (!normalEnd) supplyResult = "정지됨";
            monitorWorktable = null;
            activeSupplyTarget = null;
            activePriority = false;
            continuousSupply = false;
            finishAfterGear = false;
            supplyPhase = null;
            playingInterpolation = false;
            InvalidateAutomaticMatch();
            UpdateScreen();
        }
    }
    private static SupplyScene AnalyzeWorktable(CameraFrame frame, VisionOptions options, TeachingProject project,
        CameraProfile profile, GearPoint origin, CancellationToken cancellation)
    {
        var objects = Detect(frame, options, cancellation);
        var pickable = NearestGearSelector.InPickupOrder(project, profile, origin, objects).ToArray();
        return new(frame, objects, pickable);
    }

    private sealed record SupplyScene(CameraFrame Frame, IReadOnlyList<DetectedCircle> Objects, IReadOnlyList<NearestGear> Pickable)
    {
        public NearestGear? Next(PickupPriority? priority) => priority is null ? Pickable.FirstOrDefault()
            : Pickable.FirstOrDefault(candidate => priority.Matches(candidate.Detection));
    }
}
