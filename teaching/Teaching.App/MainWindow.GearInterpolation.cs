using System.Windows;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private const int TrialReviewTolerancePixels = 2;
    private InterpolatedGearPlan? interpolatedPlan;
    private CancellationTokenSource? interpolationCheck;
    private bool playingInterpolation;

    private bool InterpolationMode => AutoMatchEnabled && (settings.Vision.DetectWhiteGear || settings.Vision.InterpolateCircles);
    private bool CanReviewInterpolation => interpolatedPlan is not null && matchedFrame is { IsFresh: true }
        && interpolationCheck is null && !playingInterpolation;
    private bool CanCreateInterpolationDraft => InterpolationMode && CanReviewInterpolation
        && interpolatedPlan is { IsExact: false } plan && project.Locations.Count < 1000
        && plan.Pickup.Count + plan.Transit.Count + plan.Dropoff.Count <= 1000
        && matchProfile is not null && matchProfile == CurrentCameraProfile && matchedFrame is { } matched
        && cameraFeed?.Snapshot is { Problem: null, Frame: { IsFresh: true } live }
        && matched.Continuity == live.Continuity && SameCameraGeometry(matched, live);

    private void SetInterpolationPreview(InterpolatedGearPlan? plan, bool refresh = false)
    {
        var previous = interpolatedPlan;
        interpolatedPlan = plan;
        if (refresh || previous?.Point != plan?.Point || previous?.IsExact != plan?.IsExact)
            RefreshPoseList();
    }

    private void UpdateInterpolationPreview(CameraProfile profile, CameraFrame frame, IReadOnlyList<DetectedCircle> gears)
    {
        SetAutomaticGear(null);
        var origin = Cam1Origin(frame);
        var nearest = origin is null ? null : RankPickupOverlay(NearestGearSelector.InPickupOrder(project, profile, origin, gears), priorityGear);
        var targetLabel = nearest is null ? "집기 가능한 후보 없음" : "다음 공급 대상 1번";
        var supply = $"검출 {gears.Count}개 · {targetLabel}";
        if (NearestModeBox.IsChecked && origin is not null)
        {
            SetInterpolationPreview(nearest?.Plan);
            SetMatchSummary(nearest is null ? supply : $"{supply} · ({nearest.Detection.X}, {nearest.Detection.Y})", nearest is not null);
            return;
        }
        if (gears.Count != 1)
        {
            SetInterpolationPreview(null);
            var target = settings.Vision.DetectWhiteGear ? "흰색 기어" : "원";
            SetMatchSummary(gears.Count == 0 ? $"{target} 검출 없음" : $"{supply} · 단일 보간 미리보기 모호함", nearest is not null);
            return;
        }
        var point = GearPixel(frame, gears[0]);
        try
        {
            var plan = nearest?.Plan ?? GearInterpolator.Plan(project, profile, point);
            SetInterpolationPreview(plan);
            var references = string.Join(" · ", plan.References.Select(gear => gear.Name));
            AutoMatchSummary.Text = $"{supply} · {(plan.IsExact ? "저장 자세" : "보간 미리보기")} · 검출 ({point.X}, {point.Y})\n기준 · {references}";
            AutoMatchSummary.ToolTip = AutoMatchSummary.Text;
            AutoMatchSummary.Foreground = Brush("Teal");
        }
        catch (TeachingException ex)
        {
            SetInterpolationPreview(null);
            ShowAutomaticMatch($"검출 ({point.X}, {point.Y}) · {ex.Message}");
        }
    }

    private static GearPoint GearPixel(CameraFrame frame, DetectedCircle gear) =>
        new(gear.X, gear.Y, frame.Image.PixelWidth, frame.Image.PixelHeight);

    private void CreateInterpolationDraft()
    {
        if (!CanEditProject(motors.Snapshot) || !CanCreateInterpolationDraft
            || interpolatedPlan is not { } preview || matchProfile is not { } profile)
            return;

        var draft = preview.Pickup.Select(CopyPose).ToList();
        var grip = draft[^1].PositionUs[5];
        foreach (var source in preview.Transit)
        {
            var pose = CopyPose(source);
            pose.PositionUs[5] = grip;
            draft.Add(pose);
        }
        draft.AddRange(preview.Dropoff.Select(CopyPose));

        AutoMatchBox.IsChecked = false;
        var gear = AddGearLocation(preview.Point, profile, draft);
        Feedback($"{gear.Name}에 보간 자세 {draft.Count}개를 복사했습니다. 순서 기록에서 검토하고 수정한 뒤 저장하세요.");
    }

    private async Task ConfirmInterpolationTrialAsync()
    {
        if (!CanReviewInterpolation || interpolatedPlan is not { } preview)
            return;
        var state = motors.Snapshot;
        if (!state.CanMove || !CanEditProject(state))
            return;
        var camera = cameraFeed;
        var shown = matchedFrame!;
        if (camera?.Snapshot is not { Problem: null, Frame: { } live } || shown.Continuity != live.Continuity
            || !SameCameraGeometry(shown, live))
            return;
        var point = preview.Point;
        var confirmed = MessageBox.Show(this,
            $"검출 좌표 ({point.X}, {point.Y}) · {(preview.IsExact ? "저장 자세" : "계산한 집기 자세")}\n"
            + $"기준 위치 · {string.Join(" · ", preview.References.Select(gear => gear.Name))}\n\n"
            + "현재 시작 자세와 집기·경유·내려놓기 경로를 확인하세요. 확인을 누르면 최신 영상에서 위치를 재확인한 뒤 동작을 시험합니다.",
            "보간 시험 확인", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (confirmed != MessageBoxResult.OK)
            return;
        if (!ReferenceEquals(camera, cameraFeed) || camera.Snapshot is not { Problem: null, Frame: { } after }
            || shown.Continuity != after.Continuity || !SameCameraGeometry(shown, after))
        {
            Feedback("카메라 연결이나 영상 크기가 바뀌었습니다. 자세를 다시 확인하세요.", warning: true);
            return;
        }
        await ExecuteInterpolationTrialAsync(preview);
    }

    private async Task ExecuteInterpolationTrialAsync(InterpolatedGearPlan reviewed)
    {
        var state = motors.Snapshot;
        if (!InterpolationMode || interpolationCheck is not null || !CanEditProject(state)
            || !state.CanMove || state.PositionUs is not { } startUs || cameraFeed is not { } feed
            || CurrentCameraProfile is not { } profile)
            return;
        var before = feed.Snapshot;
        if (AutomaticMatchUnavailable(before) is not null || before.Frame is not { } frame)
        {
            Feedback("최신 카메라 영상을 기다린 뒤 다시 시험하세요.", warning: true);
            return;
        }

        var options = settings.Vision;
        var recordedProject = project;
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var check = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost);
        interpolationCheck = check;
        UpdateScreen();
        try
        {
            var gears = await Task.Run(() => Detect(frame, options, check.Token), check.Token);
            var selected = NearestModeBox.IsChecked && Cam1Origin(frame) is { } origin
                ? NearestGearSelector.Select(project, profile, origin, gears,
                    eligible: priorityGear is { } priority ? priority.Matches : null)?.Detection
                : gears.Count == 1 ? (DetectedCircle?)gears[0] : null;
            check.Token.ThrowIfCancellationRequested();
            var latest = feed.Snapshot;
            state = motors.Snapshot;
            if (!InterpolationMode || !ReferenceEquals(cameraFeed, feed) || !ReferenceEquals(project, recordedProject)
                || options != settings.Vision || profile != CurrentCameraProfile || latest.Continuity != before.Continuity
                || AutomaticMatchUnavailable(latest) is not null || !frame.IsFresh || !SameCameraGeometry(frame, latest.Frame!)
                || !CanEditProject(state) || !state.CanMove || state.PositionUs is not { } currentUs
                || !currentUs.SequenceEqual(startUs) || selected is null)
                throw new TeachingException("INPUT", "영상, 기어 후보 또는 모터 상태가 바뀌었습니다. 자세를 다시 확인하세요.");

            var point = GearPixel(frame, selected.Value);
            var dx = point.X - reviewed.Point.X;
            var dy = point.Y - reviewed.Point.Y;
            if (point.Width != reviewed.Point.Width || point.Height != reviewed.Point.Height
                || dx * dx + dy * dy > TrialReviewTolerancePixels * TrialReviewTolerancePixels)
                throw new TeachingException("INPUT", "기어 좌표가 바뀌었습니다. 최신 보간 자세를 확인하고 다시 시험하세요.");

            var plan = GearInterpolator.Plan(project, profile, point);
            if (plan.IsExact != reviewed.IsExact || !plan.References.Select(gear => gear.Id).SequenceEqual(reviewed.References.Select(gear => gear.Id)))
                throw new TeachingException("INPUT", "기준 위치가 바뀌었습니다. 최신 보간 자세를 확인하고 다시 시험하세요.");

            priorityGear = null;
            playingInterpolation = true;
            SetInterpolationPreview(plan, refresh: true);
            var path = new[] { (plan.Pickup, "보간 집기", false), (plan.Transit, "기준 경유", true), (plan.Dropoff, "기준 내려놓기", false) };
            var steps = path.SelectMany(section => PlaybackSteps(section.Item1, section.Item2, section.Item3)).ToArray();
            check.Token.ThrowIfCancellationRequested();
            if (CylinderTrialBox.IsChecked)
                await RunCylinderTrialAsync(steps.ToList());
            else
                await PlayAsync(steps, "보간 시험");
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            if (!stopping && !closing)
                Feedback("보간 시험 확인이 중단됐습니다. 영상과 장비를 확인하세요.", warning: true);
        }
        catch (Exception ex) when (ex is TeachingException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            Feedback(ex is TeachingException ? ex.Message : "최신 영상에서 기어를 다시 검출할 수 없습니다.", warning: true);
        }
        finally
        {
            interpolationCheck = null;
            playingInterpolation = false;
            InvalidateAutomaticMatch();
            UpdateScreen();
        }
    }
}
