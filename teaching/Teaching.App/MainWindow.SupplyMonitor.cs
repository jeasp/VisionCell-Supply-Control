using System.Windows;
using System.Windows.Controls;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private bool MonitoringSupply => WorkspaceTabs.SelectedIndex == 1;
    private SupplyScene? monitorWorktable;
    private DetectedCircle? activeSupplyTarget;
    private PickupPriority? priorityGear;
    private bool activePriority;

    private void CancelPriority()
    {
        if (batchRun is not null || interpolationCheck is not null || playingInterpolation || priorityGear is null) return;
        priorityGear = null;
        if (InterpolationMode && matchedFrame is { IsFresh: true } frame && CurrentCameraProfile is { } profile)
            UpdateInterpolationPreview(profile, frame, detectedCircles);
        DrawVideoOverlay();
        UpdateScreen();
    }

    private void SelectPriorityGear(CameraFrame frame, int x, int y)
    {
        if (!InterpolationMode || interpolationCheck is not null || playingInterpolation || !CanEditProject(motors.Snapshot)
            || cameraFeed?.Snapshot is not { Problem: null, Frame: { IsFresh: true } live } || !frame.IsFresh
            || matchedFrame is not { IsFresh: true } matched || !SameCameraGeometry(matched, frame)
            || !SameCameraGeometry(live, frame) || matched.Continuity != frame.Continuity || live.Continuity != frame.Continuity
            || Cam1Origin(frame) is not { } origin || CurrentCameraProfile is not { } profile) return;
        var gear = SupplyVision.GearAtPixel(frame, settings.Vision, x, y, detectedCircles, project, profile, origin);
        if (gear is null) return;
        priorityGear = new(gear.Value, frame);
        if (supplyResult == "선택한 기어 확인 필요") supplyResult = null;
        NearestModeBox.IsChecked = true;
        UpdateInterpolationPreview(profile, matched, detectedCircles);
        DrawVideoOverlay();
        UpdateScreen();
    }

    private void WorkspaceTab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || !ReferenceEquals(e.OriginalSource, WorkspaceTabs)) return;
        if (MonitoringSupply && (heldJog is not null || jogInput.KeyboardPending))
            EndHeldJog(sendEnd: true);
        TeachingToolbar.Visibility = TeachingWorkspace.Visibility = TeachingCommands.Visibility =
            MonitoringSupply ? Visibility.Collapsed : Visibility.Visible;
        MonitorPage.Visibility = MonitoringSupply ? Visibility.Visible : Visibility.Collapsed;
        if (MonitoringSupply)
            _ = MonitorPage.LoadHistoryAsync(paths.Directory);
        UpdateScreen();
    }

    private async void MonitorContinuousRequested(object? sender, RoutedEventArgs e)
    {
        if (!MonitoringSupply) return;
        if (batchRun is not null)
        {
            if (continuousSupply && !finishAfterGear) FinishGear_Click(this, e);
            return;
        }
        await StartSupplyAsync(true);
    }

    private void RefreshSupplyMonitor(MotorSnapshot state)
    {
        var update = cameraFeed?.Snapshot;
        var live = update is { Problem: null, Frame: { IsFresh: true } frame } && frame.Continuity == update.Continuity ? frame : null;
        var preview = update is { Preview: { IsFresh: true } display } && display.Continuity == update.Continuity ? display : null;
        var hasMatch = AutoMatchEnabled && live is not null && matchedFrame is { IsFresh: true } matched
            && matched.Continuity == live.Continuity && SameCameraGeometry(matched, live)
            && (batchRun is not null || AutomaticMatchUnavailable(update!) is null);
        DetectedCircle? target = null;
        var running = batchRun is not null;
        if (!running && hasMatch && pickupRanks is not null)
        {
            foreach (var (circle, rank) in pickupRanks)
                if (rank == 1) { target = circle; break; }
        }
        var cameraStatus = live is not null ? (SimulationSelected ? "시뮬레이션" : "실시간")
            : preview is not null ? CameraFeed.StickerPreviewStatus
            : update?.OperatorProblem == CameraFeed.CheckingStatus ? CameraFeed.CheckingStatus
            : update?.OperatorProblem is not null ? "영상 확인 필요" : cameraFeed is null ? "연결 대기" : "최신 영상 대기";
        int? remaining = !running && hasMatch ? detectedCircles.Count : null;
        int? pickable = !running && hasMatch ? pickupRanks?.Count : null;
        if (live is not null && running && monitorWorktable is { } scene
            && scene.Frame.Continuity == live.Continuity && SameCameraGeometry(scene.Frame, live))
        {
            remaining = scene.Objects.Count;
            pickable = scene.Pickable.Count;
            if (scene.Frame.IsFresh && activeSupplyTarget is { } active && scene.Objects.Any(d => SupplyVision.Near(d, active)))
                target = active;
        }
        MonitorPage.ShowCamera(live ?? preview, cameraStatus, remaining, pickable, target, running ? activeSupplyTarget : target,
            running ? activePriority : priorityGear is not null,
            !running && interpolationCheck is null && !playingInterpolation && priorityGear is not null);
        var blocker = running ? null : SupplyStartBlocker(state);
        var halted = state.Mode == MotorMode.Halted;
        var held = supplyHold is not null;
        var phase = held || stopping || halted ? "정지됨" : running
            ? supplyActivity == "대기 중" ? supplyPhase ?? supplyActivity : supplyActivity :
            state is { Mode: MotorMode.Waiting, Fresh: false } ? "모터 응답 확인 중" :
            MotionLocked(state) ? "이동 중" : HasConnection ? supplyResult ?? "대기 중" : "대기 중";
        var cylinder = motors.Cylinder;
        var sensorStatus = cylinder is null ? "미확인" : cylinder.Detected ? "감지" : "미감지";
        var cylinderStatus = cylinder?.Phase switch { null => "미확인", 1 => "밀어내는 중", 3 => "돌아오는 중",
            int value => CylinderPhase(value) };
        MonitorPage.ShowOperation(running ? continuousSupply : null, finishAfterGear,
            SingleSupplyButton.IsEnabled, StopButton.IsEnabled, phase, blocker, sensorStatus, cylinderStatus, SimulationSelected,
            halted, held, !manualMove && state.CanRecover && (!held || supplyHold!.HeldPulses is not null), CanContinueSupply(state));
    }
}
