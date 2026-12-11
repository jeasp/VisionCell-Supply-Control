using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Teaching.App;

public partial class CameraCalibrationWindow : Window
{
    private readonly Func<(CameraFeed? Feed, string Setup)> getCamera;
    private readonly Func<CamCalibration?> getActive;
    private readonly Action<CamCalibration> apply;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private StreamKey? stream;
    private Point[]? references;
    private GearMeasurement? baseline;
    private long attemptedSequence;
    private long generation;
    private bool processing, closed;
    private Analysis? shown;

    private sealed record StreamKey(CameraFeed Feed, string Setup, string Epoch, long Continuity, int Width, int Height);
    private sealed record Analysis(CameraFrame Frame, BitmapSource Preview, Point[] Stickers, Point? Gear, bool Aligned);
    private sealed record GearMeasurement(Point Center, Point[] Stickers, long Sequence);

    internal CameraCalibrationWindow(Func<(CameraFeed? Feed, string Setup)> getCamera,
        Func<CamCalibration?> getActive, Action<CamCalibration> apply)
    {
        this.getCamera = getCamera;
        this.getActive = getActive;
        this.apply = apply;
        InitializeComponent();
        timer.Tick += Refresh;
        Loaded += (_, _) => { timer.Start(); Refresh(this, EventArgs.Empty); };
        UpdateActions();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        generation++;
        timer.Stop();
        timer.Tick -= Refresh;
        shown = null;
        PreviewImage.Source = null;
        base.OnClosed(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // Compare against the raw feed at every point where a worker result or operator action is consumed.
    private CameraFrame? ObserveStream()
    {
        var (feed, setup) = getCamera();
        var update = feed?.RawSnapshot;
        var frame = update?.Frame;
        StreamKey? current = feed is not null && update?.Problem is null && frame is { IsFresh: true }
            && frame.Continuity == update!.Continuity
            ? new(feed, setup, frame.Epoch, frame.Continuity, frame.Image.PixelWidth, frame.Image.PixelHeight)
            : null;

        if (stream != current)
        {
            var interrupted = stream is not null;
            stream = current;
            ClearDraft();
            if (current is not null && getActive() is { Stickers.Length: 4 } active
                && active.Source == current.Feed.Source && active.Setup == current.Setup
                && active.Width == current.Width && active.Height == current.Height)
            {
                references = active.Stickers.ToArray();
                Feedback.Text = "저장된 스티커 기준점을 불러왔습니다. 이동 검증을 진행할 수 있습니다.";
            }
            if (interrupted)
                Feedback.Text = "카메라 연결 또는 영상 조건이 바뀌어 이동 측정을 초기화했습니다.";
        }
        if (current is null)
        {
            NoFeed.Text = feed is null ? "카메라 연결 대기\n주 화면에서 카메라를 연결하세요."
                : update?.OperatorProblem ?? "카메라에서 새 영상을 기다리고 있습니다.";
            NoFeed.Visibility = Visibility.Visible;
            SourceState.Text = feed is null ? "카메라 연결 대기" : "새 프레임 대기";
            return null;
        }
        SourceState.Text = $"연결됨  ·  {current.Width} × {current.Height} px";
        return frame;
    }

    private void ClearDraft()
    {
        references = null;
        ClearMeasurement();
        ChangePreviewMode();
    }

    private void ClearMeasurement()
    {
        baseline = null;
        Measurement.Text = "";
        Measurement.Visibility = Visibility.Collapsed;
    }

    private void ChangePreviewMode()
    {
        generation++;
        attemptedSequence = 0;
        shown = null;
        Markers.Children.Clear();
        PreviewImage.Source = null;
        PreviewTitle.Text = "실시간 원본 영상";
        Legend.Text = "";
    }

    private async void Refresh(object? sender, EventArgs e)
    {
        if (closed) return;
        var frame = ObserveStream();
        if (frame is not null && shown?.Frame.IsFresh != true)
        {
            shown = null;
            Markers.Children.Clear();
            ShowImage(frame.Image, "실시간 원본 영상");
            Legend.Text = "스티커 검출 중";
        }
        UpdateActions();
        if (frame is null || processing || frame.Sequence == attemptedSequence) return;
        var job = generation;
        var jobReferences = references;
        attemptedSequence = frame.Sequence;
        processing = true;
        try
        {
            var result = await Task.Run(() => Analyze(frame, jobReferences));
            if (closed || ObserveStream() is null || job != generation || !frame.IsFresh) return;
            shown = result;
            DrawPreview(result);
        }
        catch (Exception ex)
        {
            if (!closed && job == generation)
            {
                shown = null;
                Markers.Children.Clear();
                Feedback.Text = $"영상 처리 오류 · {ex.Message}";
            }
        }
        finally
        {
            processing = false;
            if (!closed) UpdateActions();
        }
    }

    private static Analysis Analyze(CameraFrame frame, Point[]? references)
    {
        if (references is null)
            return new(frame, frame.Image, CameraCalibrationVision.FindStickers(frame.Image), null, false);
        var aligned = CameraCalibrationVision.Align(frame.Image, references);
        return aligned is null ? new(frame, frame.Image, [], null, false)
            : new(frame, aligned.Image, aligned.ObservedStickerCenters,
                CameraCalibrationVision.FindGear(aligned.Image, aligned.StickerRegions), true);
    }

    private void ShowImage(BitmapSource image, string title)
    {
        SensorPlane.Width = image.PixelWidth;
        SensorPlane.Height = image.PixelHeight;
        PreviewImage.Source = image;
        NoFeed.Visibility = Visibility.Collapsed;
        PreviewTitle.Text = title;
    }

    private void UpdateActions()
    {
        var live = stream is not null;
        var view = shown?.Frame.IsFresh == true ? shown : null;
        var fourFound = view?.Stickers.Length == 4;
        SaveButton.IsEnabled = live && references is null && fourFound;
        ReregisterButton.IsEnabled = live && references is not null;
        BaselineButton.IsEnabled = live && references is not null && view?.Gear is not null;
        CompareButton.IsEnabled = BaselineButton.IsEnabled && baseline is not null && view!.Frame.Sequence > baseline.Sequence;

        StickerStatus.Text = !live ? "카메라 연결 대기"
            : references is not null ? (fourFound ? "기준점 저장됨 · 스티커 4개 검출" : "기준점 저장됨 · 스티커 검출 대기")
            : fourFound ? "4개 검출  ·  " + string.Join("  ", view!.Stickers.Select((p, i) => $"{(char)('A' + i)}({p.X:0}, {p.Y:0})"))
            : "A · B · C · D 스티커 4개 찾는 중";
        GearStatus.Text = references is null ? "기준점 저장 대기" : !fourFound ? "스티커 4개가 모두 보여야 위치를 검증할 수 있습니다."
            : view?.Gear is Point p ? $"흰색 기어 중심  ({p.X:0.0}, {p.Y:0.0}) px" : "흰색 기어 한 개를 찾는 중";
    }

    private Analysis? CurrentView()
    {
        var frame = ObserveStream();
        UpdateActions();
        return frame is not null && shown is { Frame.IsFresh: true } current ? current : null;
    }

    private void Reregister_Click(object sender, RoutedEventArgs e)
    {
        if (ObserveStream() is null || references is null) return;
        references = null;
        ClearMeasurement();
        ChangePreviewMode();
        Feedback.Text = "네 스티커 검출 중심을 다시 확인하고 저장하세요.";
        UpdateActions();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var view = CurrentView();
        if (view is null || !SaveButton.IsEnabled || stream is null) return;
        var profile = new CamCalibration(CamCalibration.CurrentVersion, stream.Feed.Source, stream.Setup,
            Guid.NewGuid().ToString("N"), stream.Width, stream.Height, view.Stickers.ToArray());
        try
        {
            apply(profile);
            references = profile.Stickers;
            ChangePreviewMode();
            Feedback.Text = "스티커 기준점 네 개를 저장했습니다. 고정한 흰색 기어의 이동 전 위치를 기록할 수 있습니다.";
        }
        catch (Exception ex)
        {
            Feedback.Text = $"보정 저장 실패 · {ex.Message}";
        }
        UpdateActions();
    }

    private void Baseline_Click(object sender, RoutedEventArgs e)
    {
        var view = CurrentView();
        if (view?.Gear is not Point gear || !BaselineButton.IsEnabled) return;
        baseline = new(gear, view.Stickers.ToArray(), view.Frame.Sequence);
        Measurement.Visibility = Visibility.Visible;
        Measurement.Text = $"이동 전  ({gear.X:0.0}, {gear.Y:0.0}) px";
        Feedback.Text = "기어와 스티커를 고정한 상태로 카메라만 조금 움직인 뒤 이동 후 측정을 누르세요.";
        DrawPreview(view);
        UpdateActions();
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        var view = CurrentView();
        if (view?.Gear is not Point gear || baseline is null || !CompareButton.IsEnabled) return;
        var delta = gear - baseline.Center;
        var stickerShift = view.Stickers.Zip(baseline.Stickers, (p, q) => (p - q).Length).Average();
        Measurement.Text = $"이동 전  ({baseline.Center.X:0.0}, {baseline.Center.Y:0.0}) px\n이동 후  ({gear.X:0.0}, {gear.Y:0.0}) px"
            + $"\n정렬 전 스티커 평균 이동  {stickerShift:0.00} px"
            + $"\nΔX {delta.X:+0.0;-0.0;0.0}   ΔY {delta.Y:+0.0;-0.0;0.0}   ·   기어 중심 이동 {delta.Length:0.00} px";
        Feedback.Text = "카메라 이동 전후의 보정된 기어 중심을 비교했습니다.";
    }
}
