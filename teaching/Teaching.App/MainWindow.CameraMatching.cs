using System.Diagnostics;
using System.Windows;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private CancellationTokenSource? matchDetection;
    private CameraFrame? lastMatchFrame;
    private CameraFrame? matchedFrame;
    private CameraProfile? matchProfile;
    private VisionOptions? matchOptions;
    private long matchContinuity;
    private long lastMatchStarted;
    private Guid? previousManualGear;
    private PoseView previousManualView;

    private bool AutoMatchEnabled => AutoMatchBox.IsChecked == true;

    private CameraProfile? CurrentCameraProfile
    {
        get
        {
            if (cameraFeed is not { } feed)
                return null;
            if (activeCalibration is { } calibration)
                return new(SimulationSelected ? "simulation" : feed.Source, "CAM1-H-" + calibration.Id);
            var setup = settings.Vision.CameraSetup.Trim();
            if (setup.Length == 0 && !SimulationSelected)
                return null;
            return SimulationSelected ? new("simulation", setup.Length == 0 ? "샘플" : setup) : new(feed.Source, setup);
        }
    }

    private CameraProfile? SelectedPointProfile => CameraSelectionIsUsable
        && cameraFeed?.Snapshot is { Problem: null, Frame.IsFresh: true } update
        && update.Continuity == cameraPointFrame?.Continuity
        ? CurrentCameraProfile : null;

    private GearLocation[] CameraLinkCandidates(CameraFrame frame, CameraProfile profile) => project.Locations.Where(gear =>
        gear.Point.Width == frame.Image.PixelWidth && gear.Point.Height == frame.Image.PixelHeight
        && (gear.CameraProfile is null ? activeCalibration is null : gear.CameraProfile.Setup == profile.Setup
            && gear.CameraProfile.Source != profile.Source && gear.CameraProfile.Source != "simulation"
            && profile.Source != "simulation")).ToArray();

    private void LinkSavedCameraProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditProject(motors.Snapshot) || interpolationCheck is not null)
            return;
        if (cameraFeed is not { } feed || feed.Snapshot is not { Problem: null, Frame: { IsFresh: true } frame })
        {
            Feedback("현재 카메라에 연결하고 실시간 영상이 나올 때 다시 시도하세요.", warning: true);
            return;
        }
        if (CurrentCameraProfile is not { } profile)
        {
            Feedback("검출 설정에서 카메라 설치 프로필을 입력하세요.", warning: true);
            return;
        }
        var reviewed = project;
        var candidates = CameraLinkCandidates(frame, profile);
        var count = candidates.Length;
        if (count == 0)
        {
            Feedback("현재 해상도에서 새로 연결할 미등록 좌표나 같은 설치 프로필의 이전 주소가 없습니다.", warning: true);
            return;
        }
        var answer = MessageBox.Show(this,
            $"저장 좌표 {count}개({frame.Image.PixelWidth}×{frame.Image.PixelHeight})에 ‘{profile.Setup}’ 카메라를 연결할까요?\n\n"
            + $"이전 주소 · {string.Join(" / ", candidates.Select(gear => gear.CameraProfile?.Source ?? "미등록").Distinct())}"
            + $"\n현재 주소 · {profile.Source}\n\n"
            + "모두 현재와 같은 카메라 위치·각도·렌즈 설정으로 티칭했다면 연결하세요."
            + "\n저장한 좌표와 모터 자세는 그대로 사용합니다.",
            "저장 좌표에 카메라 연결", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;
        var linked = ApplySavedCameraProfile(reviewed, feed, frame, profile);
        if (linked > 0)
            Feedback($"저장 좌표 {linked}개에 카메라를 연결했습니다. Ctrl+S로 저장하세요.");
        else
            Feedback("프로젝트나 카메라 상태가 바뀌었습니다. 확인 후 다시 연결하세요.", warning: true);
    }

    private int ApplySavedCameraProfile(TeachingProject reviewed, CameraFeed feed, CameraFrame frame, CameraProfile profile)
    {
        if (!ReferenceEquals(project, reviewed) || !ReferenceEquals(cameraFeed, feed) || CurrentCameraProfile != profile
            || !CanEditProject(motors.Snapshot) || interpolationCheck is not null
            || feed.Snapshot is not { Problem: null, Frame: { IsFresh: true } live }
            || frame.Continuity != live.Continuity || !SameCameraGeometry(frame, live))
            return 0;

        var pending = CameraLinkCandidates(live, profile);
        if (pending.Length == 0)
            return 0;
        foreach (var gear in pending)
            gear.CameraProfile = profile;
        MarkDirty();
        RefreshProject();
        return pending.Length;
    }

    private void AutoMatch_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        priorityGear = null;
        if (AutoMatchEnabled)
        {
            previousManualGear = SelectedGear?.Id;
            previousManualView = CurrentView;
            ClearCameraSelection();
            SetAutomaticGear(null, PoseView.Sequence);
        }
        else
        {
            InvalidateAutomaticMatch();
            ClearCircleChoices();
            SetAutomaticGear(project.Locations.Find(gear => gear.Id == previousManualGear), previousManualView);
            previousManualGear = null;
            AutoMatchSummary.Text = "수동 티칭";
            AutoMatchSummary.ToolTip = null;
            AutoMatchSummary.Foreground = Brush("MutedInk");
            DrawVideoOverlay();
        }
        UpdateScreen();
    }

    private void SetAutomaticGear(GearLocation? gear, PoseView? view = null)
    {
        if (view is null && ReferenceEquals(SelectedGear, gear))
            return;
        refreshingProject = true;
        try
        {
            if (view is { } value)
                PoseViewBox.SelectedIndex = (int)value;
            GearSelector.SelectedItem = gear;
        }
        finally { refreshingProject = false; }
        RefreshPoseList();
        UpdateCameraSelectionLabel();
    }

    private void InvalidateAutomaticMatch(string status = "최신 영상 검출 대기")
    {
        matchDetection?.Cancel();
        interpolationCheck?.Cancel();
        lastMatchFrame = matchedFrame = null;
        SetInterpolationPreview(null);
        if (!AutoMatchEnabled)
            return;
        SetAutomaticGear(null);
        ShowAutomaticMatch(status);
        if (detectedCircles.Count != 0)
        {
            ClearCircleChoices();
            DrawVideoOverlay();
        }
    }

    private string? AutomaticMatchUnavailable(CameraUpdate update)
    {
        if (closing || disconnecting || cameraFeed is null)
            return "카메라 연결 대기";
        if (update.OperatorProblem is { } problem)
            return problem == CameraFeed.CheckingStatus ? problem
                : problem.Contains("오래됨", StringComparison.Ordinal) ? "영상 오래됨" : "영상 확인 필요";
        if (update.Frame is null || update.Frame.Continuity != update.Continuity)
            return "최신 영상 대기";
        if (!update.Frame.IsFresh)
            return "영상 오래됨";
        if (CurrentCameraProfile is null)
            return "검출 설정에서 카메라 설치 프로필을 입력하세요.";
        if (fileBusy || MotionLocked(motors.Snapshot))
            return "현재 작업이 끝나면 매칭합니다.";
        return null;
    }

    private void UpdateAutomaticMatching(CameraUpdate update)
    {
        if (!AutoMatchEnabled || playingInterpolation || batchRun is not null)
            return;
        if (AutomaticMatchUnavailable(update) is { } problem)
        {
            InvalidateAutomaticMatch(problem);
            return;
        }

        var frame = update.Frame!;
        var profile = CurrentCameraProfile!;
        var options = settings.Vision;
        if (priorityGear is { } priority && (!priority.SameCamera(frame) || matchOptions != options || matchProfile != profile))
            priorityGear = null;
        if (matchOptions != options || matchProfile != profile || matchContinuity != update.Continuity
            || lastMatchFrame is { } last && !SameCameraGeometry(last, frame)
            || matchedFrame is { } previous && !previous.IsFresh)
            InvalidateAutomaticMatch();
        matchOptions = options;
        matchProfile = profile;
        matchContinuity = update.Continuity;

        if (detection is null && matchDetection is null && !ReferenceEquals(lastMatchFrame, frame)
            && Stopwatch.GetElapsedTime(lastMatchStarted) >= TimeSpan.FromMilliseconds(250))
            _ = DetectAutomaticMatchAsync(cameraFeed!, frame, update.Continuity, profile, options);
    }

    private async Task DetectAutomaticMatchAsync(CameraFeed feed, CameraFrame frame, long continuity,
        CameraProfile profile, VisionOptions options)
    {
        lastMatchStarted = Stopwatch.GetTimestamp();
        lastMatchFrame = frame;
        using var cancellation = new CancellationTokenSource();
        matchDetection = cancellation;
        bool IsCurrent()
        {
            var update = feed.Snapshot;
            return !cancellation.IsCancellationRequested && AutoMatchEnabled && ReferenceEquals(cameraFeed, feed)
                && options == settings.Vision && profile == CurrentCameraProfile && update.Continuity == continuity
                && AutomaticMatchUnavailable(update) is null && frame.IsFresh && SameCameraGeometry(frame, update.Frame!);
        }

        try
        {
            var circles = await Task.Run(() => Detect(frame, options, cancellation.Token), cancellation.Token);
            if (!IsCurrent())
                return;
            matchedFrame = frame;
            pickupRanks = null;
            detectedCircles = circles;
            UpdateAutomaticCircleOverlay(circles, options.DetectWhiteGear);
            if (InterpolationMode)
            {
                UpdateInterpolationPreview(profile, frame, circles);
                DrawVideoOverlay();
                return;
            }
            var match = CameraMatcher.Match(profile, frame.Image.PixelWidth, frame.Image.PixelHeight,
                options.MatchTolerancePixels, circles, project.Locations);
            SetAutomaticGear(match.Location);
            var coordinate = match.Detection is { } circle ? $"검출 ({circle.X}, {circle.Y})" : "";
            var message = match.State switch
            {
                CameraMatchState.Matched => "매칭 성공",
                CameraMatchState.NoDetection => "검출 없음",
                CameraMatchState.Incompatible => "동일 프로필·해상도에 등록된 위치 없음",
                CameraMatchState.Unregistered => "미등록 위치",
                CameraMatchState.AmbiguousPositions => "모호함 · 허용 범위 내 위치가 여러 개",
                _ => $"모호함 · 물체 {circles.Count}개",
            };
            if (coordinate.Length > 0)
                message += $" · {coordinate}";
            if (match.Location is { } gear)
                message += $" · 저장 ({gear.Point.X}, {gear.Point.Y}) · 오차 {match.ErrorPixels:0.##}px";
            ShowAutomaticMatch(message, match.Location);
            if (circles.Count > 1)
                AutoMatchSummary.ToolTip = $"{message}\n" + string.Join(" · ", circles.Select(c => $"({c.X}, {c.Y})"));
            DrawVideoOverlay();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is TeachingException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            if (IsCurrent())
                InvalidateAutomaticMatch(ex is TeachingException ? ex.Message : "물체 검출 오류 · 영상과 검출 설정을 확인하세요.");
        }
        finally
        {
            matchDetection = null;
        }
    }

    private void ShowAutomaticMatch(string status, GearLocation? gear = null)
        => SetMatchSummary(gear is null ? $"실행 대상 없음 · {status}" : $"실행 대상 확인 · {gear.Name} · {status}", gear is not null);

    private void SetMatchSummary(string text, bool hasTarget)
    {
        AutoMatchSummary.Text = text;
        AutoMatchSummary.ToolTip = text;
        AutoMatchSummary.Foreground = Brush(hasTarget ? "Teal" : "MutedInk");
    }

    private bool AllowManualTrial()
    {
        if (!AutoMatchEnabled)
            return true;
        Feedback("자세 시험은 자동 매칭을 끄고 수동 위치를 선택한 뒤 실행하세요.", warning: true);
        return false;
    }
}
