using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private const int CircleOverlayJitterPixels = 2;
    private const int WhiteGearOverlayJitterPixels = 3;
    private CameraFeed? cameraFeed;
    private CameraFrame? shownCamera;
    private CameraFrame? frozenCamera;
    private CameraFrame? latestCamera;
    private CameraFrame? cameraPointFrame;
    private GearPoint? selectedCameraPoint;
    private IReadOnlyList<DetectedCircle> detectedCircles = [];
    private Dictionary<DetectedCircle, int>? pickupRanks;
    private DetectedCircle[]? automaticCircleOverlay;
    private CancellationTokenSource? detection;
    private bool cameraSourceChanged;
    private bool changingCircles;

    private NearestGear? RankPickupOverlay(IEnumerable<NearestGear> ordered, PickupPriority? preferred)
    {
        pickupRanks = [];
        NearestGear? first = null;
        if (preferred is not null)
            ordered = ordered.OrderByDescending(gear => preferred.Matches(gear.Detection));
        var rank = 1;
        foreach (var gear in ordered)
        {
            if (rank == 1)
            {
                if (preferred is null || preferred.Matches(gear.Detection)) first = gear;
                else rank = 2; // Leave the next-pick slot empty when the selected gear is missing.
            }
            pickupRanks.Add(gear.Detection, rank++);
        }
        return first;
    }
    private bool CameraSelectionIsUsable => selectedCameraPoint is not null && cameraPointFrame is not null
        && !cameraSourceChanged && cameraFeed?.Snapshot is { Problem: null, Frame: { IsFresh: true } live }
        && cameraPointFrame.Continuity == live.Continuity && SameCameraGeometry(cameraPointFrame, live);

    private void StartCamera(string host, int port, string cameraToken)
    {
        cameraFeed?.Dispose();
        ClearCameraSelection();
        latestCamera = null;
        cameraFeed = new CameraFeed(host, port, cameraToken);
        LoadCameraCalibration();
        UpdateCamera();
    }

    private void StopCamera()
    {
        cameraFeed?.Dispose();
        cameraFeed = null;
        activeCalibration = null;
        latestCamera = null;
        ClearCameraSelection();
        UpdateCamera();
    }

    private void UpdateCamera()
    {
        CameraTitle.Text = SimulationSelected ? "시뮬레이션 영상" : "카메라";
        CameraTitle.Foreground = Brush(SimulationSelected ? "SimInk" : "Ink");
        var update = cameraFeed?.Snapshot ?? CameraUpdate.Waiting;
        if (!cameraSourceChanged && latestCamera is { } previous
            && ((frozenCamera is not null && previous.Continuity != update.Continuity)
                || (update.Frame is { } candidate && !SameCameraGeometry(previous, candidate))))
        {
            cameraSourceChanged = true;
            detection?.Cancel();
            ClearCircleChoices();
        }
        if (update.Frame is { } incoming && incoming.Continuity == update.Continuity)
            latestCamera = incoming;
        var frame = frozenCamera ?? update.DisplayFrame;
        if (!ReferenceEquals(frame, shownCamera))
        {
            shownCamera = frame;
            CameraImage.Source = frame?.Image;
            DrawVideoOverlay();
        }

        FreezeButton.Content = frozenCamera is null ? "화면 고정" : "실시간";
        FreezeButton.IsEnabled = !AutoMatchEnabled && !closing && (frozenCamera is not null || frame is { PreviewOnly: false });
        DetectButton.IsEnabled = !AutoMatchEnabled && !closing && frame is { PreviewOnly: false } && detection is null
            && !(cameraSourceChanged && frozenCamera is not null);
        DetectButton.Content = detection is not null ? "검출 중" : settings.Vision.DetectWhiteGear ? "기어 검출" : "원 검출";
        DetectButton.ToolTip = settings.Vision.DetectWhiteGear ? "표시된 영상에서 밝은 기어의 중심을 찾습니다."
            : "고정 화면에서 반지름과 영역 설정에 맞는 원을 찾습니다.";
        VisionSettingsButton.IsEnabled = !closing && !fileBusy && !MotionLocked(motors.Snapshot) && detection is null;
        var problem = update.OperatorProblem;
        CameraStateText.Text = problem == CameraFeed.CheckingStatus ? CameraFeed.CheckingStatus
            : problem == CameraFeed.MarkersMissing ? CameraFeed.StickerPreviewStatus
            : problem is not null ? (frozenCamera is null ? "영상 확인 필요" : "이전 화면 · 영상 오류")
            : frozenCamera is not null
            ? cameraSourceChanged ? "이전 화면" : "화면 고정됨"
            : frame is not null ? SimulationSelected ? "샘플 영상" : "실시간"
            : cameraFeed is not null ? "영상 불러오는 중"
            : "연결 대기";
        CameraStateText.ToolTip = problem ?? CameraStateText.Text;
        CameraStateText.Foreground = Brush(problem is not null || cameraSourceChanged
            ? "Amber" : frame is not null ? "Teal" : "MutedInk");
        CameraPlaceholder.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        if (frame is null)
        {
            CameraPlaceholderTitle.Text = problem == CameraFeed.CheckingStatus ? CameraFeed.CheckingStatus
                : problem is not null ? "카메라 영상 확인 필요"
                : cameraFeed is not null ? "카메라 영상 불러오는 중" : "카메라 연결 대기";
            CameraPlaceholderDetail.Text = problem is null or CameraFeed.CheckingStatus
                ? (cameraFeed is null ? "상단의 연결 버튼으로 영상을 불러옵니다." : "Pi에서 최신 프레임을 기다립니다.")
                : problem;
        }
        UpdateCameraSelectionLabel();
        var dimensionsChanged = latestCamera is { } source && SelectedGear is { } gear
            && (gear.Point.Width != source.Image.PixelWidth || gear.Point.Height != source.Image.PixelHeight);
        CameraWarningText.Text = problem ?? (cameraSourceChanged ? "영상 변경 · 실시간 화면에서 중심을 다시 선택하세요."
            : dimensionsChanged ? "해상도 변경 · 저장 좌표를 확인하세요."
            : SelectedGear is not null ? "카메라 위치를 바꿨다면 저장 좌표를 다시 확인하세요." : "");
        CameraWarningText.ToolTip = CameraWarningText.Text;
        UpdateSavedGearGuide();
        UpdateTeachingGuide();
        UpdateAutomaticMatching(update);
    }

    private void UpdateCameraSelectionLabel()
    {
        var saved = SelectedGear?.Point;
        var point = selectedCameraPoint ?? saved;
        CoordinateText.Text = point is null ? "선택 안 됨"
            : $"({point.X}, {point.Y}) · {point.Width}×{point.Height}"
                + (selectedCameraPoint is null ? " 저장" : cameraSourceChanged ? " 이전" : "");
        CoordinateText.ToolTip = point is null ? "영상에 표시된 기어 중심을 직접 클릭하거나 검출한 후보를 선택하세요."
            : selectedCameraPoint is null ? "저장한 원본 이미지 좌표입니다. 현재 카메라 위치와 비교하세요."
            : "고정한 원본 이미지의 0부터 시작하는 픽셀 좌표입니다.";
        CoordinateText.Foreground = Brush(cameraSourceChanged ? "Amber"
            : selectedCameraPoint is not null ? "Teal" : "MutedInk");
    }

    private static bool SameCameraGeometry(CameraFrame left, CameraFrame right) => left.Epoch == right.Epoch
        && left.Image.PixelWidth == right.Image.PixelWidth && left.Image.PixelHeight == right.Image.PixelHeight;

    private void Freeze_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled)
            return;
        if (frozenCamera is null && shownCamera is { PreviewOnly: false } frame)
        {
            frozenCamera = frame;
            cameraSourceChanged = false;
        }
        else
        {
            ClearCameraSelection();
        }
        UpdateScreen();
        DrawVideoOverlay();
    }

    private async void Detect_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || shownCamera is not { PreviewOnly: false } frame || detection is not null || cameraSourceChanged && frozenCamera is not null)
            return;
        frozenCamera = frame;
        cameraSourceChanged = false;
        ClearCircleChoices();
        using var cancellation = new CancellationTokenSource();
        detection = cancellation;
        UpdateScreen();
        try
        {
            var options = settings.Vision;
            var circles = await Task.Run(() => Detect(frame, options, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(frozenCamera, frame) || cameraSourceChanged)
                return;
            detectedCircles = circles;
            changingCircles = true;
            CircleChoices.ItemsSource = detectedCircles.Select((circle, index) =>
                options.DetectWhiteGear ? $"기어 {index + 1}" : $"후보 {index + 1} · r {circle.Radius}").ToArray();
            CircleChoices.SelectedIndex = -1;
            CircleChoices.Visibility = detectedCircles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            changingCircles = false;
            DrawVideoOverlay();
            Feedback(detectedCircles.Count == 0
                ? "물체를 찾지 못했습니다. 중심을 직접 클릭하거나 검출 설정을 바꿔 보세요."
                : $"후보 {detectedCircles.Count}개 · 후보 목록에서 선택하거나 중심을 직접 클릭하세요.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is TeachingException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            Feedback(ex is TeachingException ? ex.Message : "물체를 검출할 수 없습니다. 영상과 검출 영역을 확인하세요.", warning: true);
        }
        finally
        {
            detection = null;
            UpdateScreen();
        }
    }

    private static IReadOnlyList<DetectedCircle> Detect(CameraFrame frame, VisionOptions options, CancellationToken stop)
    {
        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        var region = options.RegionFor(width, height);
        var pixels = SupplyVision.CopyGrayscalePixels(frame);
        if (options.DetectWhiteGear)
        {
            SupplyVision.MaskStickerPixels(pixels, width, height, frame.StickerRegions);
            return WhiteGearDetector.Detect(pixels, width, height, region, options.WhiteThreshold, options.MinWhiteArea, options.MaxWhiteArea, stop);
        }
        var circles = options.InterpolateCircles
            ? CircleDetector.DetectWithBrightOutline(pixels, width, height, region, options.MinRadius, options.MaxRadius, stop)
            : CircleDetector.Detect(pixels, width, height, region, options.MinRadius, options.MaxRadius, stop);
        return frame.StickerRegions.Length == 0 ? circles
            : circles.Where(circle => !frame.StickerRegions.Any(sticker => sticker.Contains(circle.X, circle.Y))).ToArray();
    }

    private void VideoViewport_Click(object sender, MouseButtonEventArgs e)
    {
        if (shownCamera is not { PreviewOnly: false } frame || cameraSourceChanged && frozenCamera is not null)
            return;
        var pointer = e.GetPosition(VideoViewport);
        var map = ImageFit.Within(VideoViewport.ActualWidth, VideoViewport.ActualHeight,
            frame.Image.PixelWidth, frame.Image.PixelHeight);
        if (!map.TryPixel(pointer.X, pointer.Y, out var x, out var y))
            return;
        if (AutoMatchEnabled)
        {
            SelectPriorityGear(frame, x, y);
            e.Handled = true;
            return;
        }
        if (BuildTeachingPointMenu(frame, map, pointer) is { } menu)
            menu.IsOpen = true;
        else
            SelectClickedCenter(frame, x, y);
        e.Handled = true;
    }

    private void SelectClickedCenter(CameraFrame frame, int x, int y)
    {
        changingCircles = true;
        CircleChoices.SelectedIndex = -1;
        changingCircles = false;
        SelectCameraPoint(frame, x, y);
    }

    private void CircleChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        var index = CircleChoices.SelectedIndex;
        if (AutoMatchEnabled || changingCircles || frozenCamera is not { } frame || index < 0 || index >= detectedCircles.Count || cameraSourceChanged)
            return;
        var circle = detectedCircles[index];
        SelectCameraPoint(frame, circle.X, circle.Y);
    }

    private void SelectCameraPoint(CameraFrame frame, int x, int y)
    {
        if (frame.PreviewOnly) return;
        cameraPointFrame = frozenCamera = frame;
        selectedCameraPoint = new GearPoint(x, y, frame.Image.PixelWidth, frame.Image.PixelHeight);
        cameraSourceChanged = false;
        UpdateScreen();
        DrawVideoOverlay();
    }

    private void ClearCameraSelection()
    {
        priorityGear = null;
        detection?.Cancel();
        InvalidateAutomaticMatch();
        frozenCamera = null;
        cameraSourceChanged = false;
        ClearCircleChoices();
        ClearPointSelection();
    }

    private void ClearPointSelection()
    {
        cameraPointFrame = null;
        selectedCameraPoint = null;
        changingCircles = true;
        CircleChoices.SelectedIndex = -1;
        changingCircles = false;
        DrawVideoOverlay();
    }

    private void ClearCircleChoices()
    {
        pickupRanks = null;
        detectedCircles = [];
        automaticCircleOverlay = null;
        changingCircles = true;
        CircleChoices.ItemsSource = null;
        CircleChoices.Visibility = Visibility.Collapsed;
        changingCircles = false;
    }

    private void UpdateAutomaticCircleOverlay(IReadOnlyList<DetectedCircle> circles, bool whiteGear)
    {
        if (circles.Count == 0 || (!whiteGear && circles.Count != 1))
        {
            automaticCircleOverlay = null;
            return;
        }

        var shown = circles.ToArray();
        if (automaticCircleOverlay is { } previous)
        {
            var jitter = whiteGear ? WhiteGearOverlayJitterPixels : CircleOverlayJitterPixels;
            var used = new bool[previous.Length];
            // Detection order can change even when the same gears stay in view.
            for (var index = 0; index < circles.Count; index++)
            {
                var current = circles[index];
                var closest = -1;
                long closestDistance = jitter * jitter + 1;
                for (var candidate = 0; candidate < previous.Length; candidate++)
                {
                    if (used[candidate]) continue;
                    var marker = previous[candidate];
                    var distance = NearestGearSelector.Distance(current.X, current.Y, marker.X, marker.Y);
                    if (distance >= closestDistance || (!whiteGear && Math.Abs(current.Radius - marker.Radius) > jitter))
                        continue;
                    closest = candidate;
                    closestDistance = distance;
                }
                if (closest < 0) continue;
                shown[index] = previous[closest];
                used[closest] = true;
            }
        }
        automaticCircleOverlay = shown;
    }

    private void VideoViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawVideoOverlay();
        UpdateSavedGearGuide();
        UpdateTeachingGuide();
    }

    private void DrawVideoOverlay()
    {
        VideoOverlay.Children.Clear();
        if (shownCamera is not { PreviewOnly: false } frame || VideoViewport.ActualWidth <= 0 || VideoViewport.ActualHeight <= 0)
            return;
        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        var fit = ImageFit.Within(VideoViewport.ActualWidth, VideoViewport.ActualHeight, width, height);
        if (NearestModeBox.IsChecked && Cam1Origin(frame) is { } origin)
        {
            var (ox, oy) = fit.ToView(origin.X, origin.Y);
            AddOverlay(new Ellipse { Width = 14, Height = 14, Stroke = Brushes.Orange, StrokeThickness = 3 }, ox - 7, oy - 7);
            AddOverlay(new TextBlock { Text = "로봇팔 기준", Foreground = Brushes.Orange }, ox + 9, oy);
        }
        if (frozenCamera is not null && settings.Vision.RoiWidth > 0 && settings.Vision.RoiHeight > 0)
        {
            try
            {
                var roi = settings.Vision.RegionFor(width, height);
                var left = fit.Left + roi.X * fit.Width / width;
                var top = fit.Top + roi.Y * fit.Height / height;
                AddOverlay(new Rectangle
                {
                    Width = roi.Width * fit.Width / width,
                    Height = roi.Height * fit.Height / height,
                    Stroke = Brushes.White,
                    StrokeThickness = 1.5,
                    StrokeDashArray = [4, 3],
                }, left, top);
            }
            catch (TeachingException)
            {
                // A saved region may be outside the next camera's image.
            }
        }
        var overlayCircles = !AutoMatchEnabled || matchedFrame is { } detected && SameCameraGeometry(detected, frame);
        var stabilized = AutoMatchEnabled ? automaticCircleOverlay : null;
        for (var index = 0; overlayCircles && index < detectedCircles.Count; index++)
        {
            var detection = detectedCircles[index];
            var circle = stabilized?[index] ?? detection;
            var (x, y) = fit.ToView(circle.X, circle.Y);
            var radius = fit.Width * circle.Radius / width;
            var stroke = index == CircleChoices.SelectedIndex ? Brushes.Aqua : Brushes.Gold;
            var label = (index + 1).ToString();
            if (AutoMatchEnabled && pickupRanks is not null)
            {
                label = pickupRanks.TryGetValue(detection, out var rank) ? rank.ToString() : "제외";
                stroke = rank == 1 ? Brushes.Aqua : rank > 1 ? Brushes.Gold : Brushes.LightGray;
            }
            if (settings.Vision.DetectWhiteGear)
            {
                AddOverlay(new Rectangle { Width = 18, Height = 1.5, Fill = stroke }, x - 9, y - 0.75);
                AddOverlay(new Rectangle { Width = 1.5, Height = 18, Fill = stroke }, x - 0.75, y - 9);
            }
            else
                AddOverlay(new Ellipse { Width = radius * 2, Height = radius * 2, Stroke = stroke, StrokeThickness = 1.7 },
                    x - radius, y - radius);
            AddOverlay(new Border
            {
                Background = Brush("Video"),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(3, 0, 3, 0),
                Child = new TextBlock { Text = label, Foreground = stroke, FontSize = 11 },
            }, x + 6, y - 15);
        }
        if (!cameraSourceChanged && ReferenceEquals(frame, cameraPointFrame) && selectedCameraPoint is { } point)
        {
            var (x, y) = fit.ToView(point.X, point.Y);
            AddOverlay(new Ellipse { Width = 12, Height = 12, Stroke = Brushes.Aqua, StrokeThickness = 2 }, x - 6, y - 6);
            AddOverlay(new Rectangle { Width = 22, Height = 1.5, Fill = Brushes.Aqua }, x - 11, y - 0.75);
            AddOverlay(new Rectangle { Width = 1.5, Height = 22, Fill = Brushes.Aqua }, x - 0.75, y - 11);
        }
    }

    private void AddOverlay(UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        VideoOverlay.Children.Add(element);
    }
}
