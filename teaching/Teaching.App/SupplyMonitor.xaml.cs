using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Teaching.Core;

namespace Teaching.App;

public partial class SupplyMonitor : UserControl
{
    private readonly SupplyTimeline hardware = new();
    private readonly SupplyTimeline simulator = new();
    private Task? historyLoad;
    private bool historyReady, historyPartial, showAll, showingSimulation;
    private SupplyTimeline? rendered;
    private int renderedCount = -1;

    public SupplyMonitor() => InitializeComponent();
    private CameraFrame? displayedFrame;
    internal event Action<CameraFrame, int, int>? GearClicked;

    private void SensorPlane_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (displayedFrame is not { IsFresh: true, PreviewOnly: false } frame) return;
        var point = e.GetPosition(SensorPlane);
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Image.PixelWidth || point.Y >= frame.Image.PixelHeight) return;
        GearClicked?.Invoke(frame, (int)point.X, (int)point.Y);
        e.Handled = true;
    }

    internal event Action? CancelPriorityRequested;
    private void CancelPriority_Click(object sender, RoutedEventArgs e) => CancelPriorityRequested?.Invoke();

    internal event RoutedEventHandler? SingleRequested;
    internal event RoutedEventHandler? ContinuousRequested;
    internal event RoutedEventHandler? BackRequested;
    internal event RoutedEventHandler? StopRequested;
    internal event RoutedEventHandler? RecoverRequested;
    internal event RoutedEventHandler? ResumeRequested;
    private void Recover_Click(object sender, RoutedEventArgs e) => RecoverRequested?.Invoke(this, e);
    private void Resume_Click(object sender, RoutedEventArgs e) => ResumeRequested?.Invoke(this, e);
    private void Single_Click(object sender, RoutedEventArgs e) => SingleRequested?.Invoke(this, e);
    private void Continuous_Click(object sender, RoutedEventArgs e) => ContinuousRequested?.Invoke(this, e);
    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, e);
    private void Halt_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, e);

    internal void ShowCamera(CameraFrame? frame, string status, int? remaining, int? pickable,
        DetectedCircle? target, DetectedCircle? coordinates, bool priorityTarget, bool canCancelPriority)
    {
        displayedFrame = frame;
        FeedImage.Source = frame?.Image;
        LiveLabel.Text = status;
        LiveDot.Fill = frame is null ? Brushes.SlateGray : frame.PreviewOnly ? Brushes.DarkOrange : Brushes.SeaGreen;
        NoFeed.Text = status == "연결 대기" ? "카메라 연결 대기" : status;
        NoFeed.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        Remaining.Text = remaining is not int n ? "—" : pickable is int available && available < n
            ? $"{n}개 중 {available}개 집기 가능" : $"{n}개";
        TargetLabel.Text = priorityTarget ? "우선 집기" : "다음 집기";
        CancelPriority.Visibility = canCancelPriority ? Visibility.Visible : Visibility.Collapsed;
        var hasPoint = frame is not null && coordinates.HasValue;
        AxisX.Text = hasPoint ? "X  " : "";
        ValueX.Text = hasPoint ? coordinates!.Value.X.ToString() : "—";
        AxisY.Text = hasPoint ? "     Y  " : "";
        ValueY.Text = hasPoint ? coordinates!.Value.Y.ToString() : "";
        PixelUnit.Text = hasPoint ? " px" : "";
        if (frame is not null)
        {
            SensorPlane.Width = frame.Image.PixelWidth;
            SensorPlane.Height = frame.Image.PixelHeight;
        }
        var mark = frame is not null && target.HasValue;
        TargetFrame.Visibility = TargetTag.Visibility = mark ? Visibility.Visible : Visibility.Collapsed;
        if (!mark || target is not { } circle) return;
        var radius = Math.Max(10, circle.Radius + 5);
        var left = Math.Max(0, circle.X - radius);
        var top = Math.Max(0, circle.Y - radius);
        TargetFrame.Width = Math.Max(1, Math.Min(SensorPlane.Width, circle.X + radius) - left);
        TargetFrame.Height = Math.Max(1, Math.Min(SensorPlane.Height, circle.Y + radius) - top);
        Canvas.SetLeft(TargetFrame, left);
        Canvas.SetTop(TargetFrame, top);
        Canvas.SetLeft(TargetTag, Math.Clamp(circle.X - 30, 0, Math.Max(0, SensorPlane.Width - 65)));
        Canvas.SetTop(TargetTag, top >= 24 ? top - 24 : top + 2);
    }

    internal void ShowOperation(bool? activeContinuous, bool finishing, bool canStart, bool canStop,
        string phase, string? blocker, string sensorStatus, string cylinderStatus, bool simulation,
        bool halted, bool held, bool canRecover, bool canResume)
    {
        var running = activeContinuous.HasValue;
        ContinuousAction.Content = activeContinuous == true ? (finishing ? "종료 예약됨" : "이번 기어까지만") : "연속 공급 시작";
        ContinuousAction.IsEnabled = running ? activeContinuous == true && !finishing : canStart;
        SingleAction.IsEnabled = !running && canStart;
        RecoveryActions.Visibility = held || halted ? Visibility.Visible : Visibility.Collapsed;
        SingleAction.Visibility = held || halted ? Visibility.Collapsed : Visibility.Visible;
        RecoverAction.IsEnabled = canRecover;
        ResumeAction.Visibility = held ? Visibility.Visible : Visibility.Collapsed;
        ResumeAction.IsEnabled = canResume;
        ContinuousAction.Visibility = held || halted ? Visibility.Collapsed : Visibility.Visible;
        Halt.IsEnabled = canStop;
        Halt.Content = held ? "공급 중단" : "정지";
        RunState.Text = held || halted ? "조작 필요" : activeContinuous switch { true => "자동 운전 중", false => "1회 공급 중", null => "운전 대기" };
        RunDot.Fill = held || halted ? Brushes.Firebrick : running ? Brushes.ForestGreen : Brushes.SlateGray;
        var noPickable = phase.Contains("집기 가능 0개", StringComparison.Ordinal);
        Phase.Text = noPickable ? "집기 가능한 기어 대기" : phase;
        Phase.ToolTip = phase;
        ActionHint.Text = phase switch
        {
            _ when halted && canRecover => "작업대를 확인한 뒤 정지 해제를 누르세요.",
            _ when held && canResume => "다시 진행하려면 이어서 공급을 누르세요.",
            _ when held || halted => "장비의 정지 상태와 응답을 확인하세요.",
            "투입구 감지 대기" => "기어가 감지되면 실린더가 자동으로 작동합니다.",
            "투입구가 비기를 기다리는 중" => "투입구가 비고 실린더가 대기 상태가 되면 출발합니다.",
            "다음 공급 허가 대기" => "다음 공급 허가를 받으면 기어를 집습니다.",
            "기어 대기 중" => "작업대에 기어가 감지되면 집을 대상을 확인합니다.",
            _ when noPickable => "집을 수 있는 기어가 감지되면 공급을 계속합니다.",
            "공급 대상 확인 중" or "다음 기어 확인 중" => "카메라에서 다음에 집을 기어를 확인합니다.",
            "선택한 기어 확인 필요" => "영상에서 집을 기어를 다시 선택하세요.",
            _ when finishing => "이번 기어 공급 후 종료합니다.",
            _ when !string.IsNullOrWhiteSpace(blocker) => blocker,
            "집는 중" when running => "기어를 들어 올린 뒤 투입구로 이동합니다.",
            "이동 중" when running => "투입구에 도착하면 기어를 내려놓습니다.",
            "내려놓는 중" when running => "기어를 놓은 뒤 초기 자세로 돌아갑니다.",
            "복귀 중" when running => "팔을 올린 뒤 투입구에 기어가 감지되면 실린더가 작동합니다.",
            "실린더 왕복 중" => "왕복이 끝나면 이번 공급을 완료합니다.",
            "대기 중" or "공급 완료" when canStart => "1회 공급 또는 연속 공급 시작을 누르세요.",
            _ => ""
        };
        ActionHint.Visibility = ActionHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SensorStatus.Text = sensorStatus;
        CylinderStatus.Text = cylinderStatus;
        showingSimulation = simulation;
        RenderHistory();
    }

    internal void ObserveReport(SupplyReport report)
    {
        (report.Profile.Source == "simulation" ? simulator : hardware).Add(report);
    }

    internal Task LoadHistoryAsync(string directory) =>
        historyLoad ??= ReadHistoryAsync(Path.Combine(directory, "supply-runs"));

    private async Task ReadHistoryAsync(string directory)
    {
        var result = await Task.Run(() =>
        {
            var reports = new List<SupplyReport>();
            var partial = false;
            try
            {
                if (Directory.Exists(directory))
                    foreach (var file in Directory.EnumerateFiles(directory, "attempt.json", SearchOption.AllDirectories))
                    {
                        try
                        {
                            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            var report = JsonSerializer.Deserialize<SupplyReport>(stream);
                            if (report?.Profile is not null && report.Gear > 0 && report.Attempt > 0)
                                reports.Add(report);
                            else partial = true;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                        { partial = true; }
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial = true; }
            return (reports, partial);
        });
        foreach (var report in result.reports) ObserveReport(report);
        historyReady = true;
        historyPartial = result.partial;
        rendered = null;
        RenderHistory();
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        showAll = !showAll;
        rendered = null;
        RenderHistory();
    }

    private void RenderHistory()
    {
        var timeline = showingSimulation ? simulator : hardware;
        if (ReferenceEquals(rendered, timeline) && renderedCount == timeline.Rows.Count) return;
        rendered = timeline;
        renderedCount = timeline.Rows.Count;
        HistoryDrawer.Visibility = showAll ? Visibility.Visible : Visibility.Collapsed;
        HistoryToggle.Content = showAll ? "기록 닫기  ×" : "전체 기록  ›";
        Completed.Text = historyReady ? $"{timeline.Completed}개" : "—";
        HistoryTable.ItemsSource = showAll ? timeline.Rows.ToList() : null;
        EmptyHistory.Text = historyReady ? "아직 공급 기록이 없습니다." : "공급 기록을 불러오는 중";
        EmptyHistory.Visibility = timeline.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var last = timeline.Rows.FirstOrDefault(e => e.Step == 2);
        var summary = last is null ? (timeline.Rows.Count == 0 ? EmptyHistory.Text : "첫 공급 결과 대기")
            : $"{last.Time.ToLocalTime():HH:mm:ss}  ·  {last.Result}  ·  {last.DurationText}";
        RecentSupply.Text = historyPartial ? summary + "  ·  일부 기록 읽기 오류" : summary;
        RecentSupply.ToolTip = RecentSupply.Text;
    }

    private sealed record Entry(DateTimeOffset Time, Guid Session, int Gear, int Attempt, int Step, string Mode, string Message, TimeSpan? Duration, string? Result)
    {
        public string TimeText => Time.ToLocalTime().ToString("MM-dd  HH:mm:ss");
        public string DurationText => Duration is { TotalSeconds: >= 0 } elapsed ? $"{elapsed.TotalSeconds:0.0}초" : "—";
    }

    private sealed class SupplyTimeline
    {
        public SortedSet<Entry> Rows { get; } = new(Comparer<Entry>.Create((a, b) =>
            (b.Time, b.Session, b.Gear, b.Attempt, b.Step).CompareTo((a.Time, a.Session, a.Gear, a.Attempt, a.Step))));
        public int Completed { get; private set; }

        public void Add(SupplyReport report)
        {
            var mode = report.Continuous switch { true => "연속", false => "1회", null => "—" };
            bool Insert(DateTimeOffset time, int step, string text, string? result = null) =>
                Rows.Add(new(time, report.Session, report.Gear, report.Attempt, step, mode, text,
                    step == 2 ? time - report.Started : null, result));
            Insert(report.Started, 0, report.Attempt > 1 ? $"기어 {report.Gear} · 재시도 {report.Attempt}회차"
                : report.Continuous == false ? "1회 공급 시작" : $"기어 {report.Gear} 공급 시작");
            if (report.CylinderStarted is { } cylinder)
                Insert(cylinder, 1, "투입구 감지 · 실린더 왕복 시작");
            if (report.Ended is not { } ended) return;
            if (report.Outcome == "투입 감지·왕복 시간 종료")
            {
                if (Insert(ended, 2, "공급 완료 · 초기 자세 복귀", "공급 완료")) Completed++;
            }
            else Insert(ended, 2, report.Detail ?? report.Outcome, report.Outcome switch
            {
                "미완료" or "중단" or "정지" => "공급 중단",
                "건너뜀" => "공급 건너뜀",
                _ => "공급 종료"
            });
        }
    }
}
