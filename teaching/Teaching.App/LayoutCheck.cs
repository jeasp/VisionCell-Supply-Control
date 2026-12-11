using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Teaching.App;

internal static class LayoutCheck
{
    private static readonly (int Width, int Height, double Scale)[] Viewports =
    [
        (1920, 1080, 1.0), (1920, 1080, 1.25),
        (1366, 768, 1.0), (1366, 768, 1.25),
    ];

    private static readonly string[] AlwaysVisible =
    [
        "ConnectionModeBox", "LinkStateText", "MotorStateText",
        "CameraCard", "VideoViewport", "TeachingGuideToggle", "FreezeButton", "DetectButton", "VisionSettingsButton", "AddGearButton",
        "AutoMatchBox", "SingleSupplyButton", "ContinuousSupplyButton", "SupplySettingsMenu", "SupplyHistoryButton", "SupplyStatusText", "CylinderBackButton",
        "MotorCard", "MotorRows", "StepModeButton", "HoldModeButton", "InitButton", "GripperOpenButton", "GripperCloseButton",
        "PoseCard", "PoseGrid", "PoseViewBox", "GearSelector", "EditGearButton",
        "EditPoseButton", "BulkTimingButton", "BulkPulseButton", "MotorOrderButton", "BulkMotorOrderButton",
        "SaveSequenceButton", "OverwriteButton", "MoveUpButton", "MoveDownButton", "DeletePoseButton",
        "RecordButton", "PoseNameBox", "ActionSummaryText", "TestPoseButton", "RunListButton", "RunCombinedButton", "StopButton",
    ];

    private static readonly string[] StepControls = ["OneStepButton", "FiveStepButton", "TenStepButton", "TwentyStepButton"];
    private static readonly string[] HoldControls = ["SlowSpeedButton", "NormalSpeedButton", "FastSpeedButton", "RecoverButton"];

    public static int Run(string report, string? imageDirectory)
    {
        var results = new List<string> { "WPF off-screen layout. Viewport reserves 52 DIPs for taskbar and window chrome." };
        var failed = false;
        foreach (var (width, height, scale) in Viewports)
        {
            var size = new Size(Math.Floor(width / scale) - 2, Math.Floor(height / scale) - 52);
            var label = $"{width}x{height} @{scale:P0}, {size.Width}x{size.Height} DIPs";
            var window = new MainWindow(layoutCheck: true);
            var root = (FrameworkElement)window.Content;
            var elements = AlwaysVisible.Concat(StepControls).Concat(HoldControls)
                .Concat(["ConnectButton", "DisconnectButton", "HardwareStateText", "RecordSharedButton", "CoordinateText", "AutoMatchSummary"])
                .ToDictionary(name => name, name => (FrameworkElement)window.FindName(name));
            ((RadioButton)elements["StepModeButton"]).IsChecked = true;
            window.Content = null;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();

            var faults = Inspect(root, size, elements, StepControls.Concat(["ConnectButton", "HardwareStateText", "CoordinateText"]));
            var camera = elements["VideoViewport"];
            var list = elements["PoseGrid"];
            if (camera.ActualWidth < 260 || camera.ActualHeight < 160)
                faults.Add("video viewport too small");
            if (list.ActualHeight < 52)
                faults.Add("list does not have room for a header and one complete row");
            if (imageDirectory is not null)
                Render(root, size, scale, imageDirectory, $"{width}x{height}-{scale * 100:0}.png");
            ((CheckBox)elements["AutoMatchBox"]).IsChecked = true;
            var matchSummary = (TextBlock)elements["AutoMatchSummary"];
            matchSummary.Text = "실행 대상 확인 · 테스트 위치\n매칭 성공 · 검출 (421, 125) · 저장 (420, 125) · 오차 1px";
            ((RadioButton)elements["HoldModeButton"]).IsChecked = true;
            ((ComboBox)elements["PoseViewBox"]).SelectedIndex = 2;
            elements["RecoverButton"].Visibility = Visibility.Visible;
            elements["ConnectButton"].Visibility = Visibility.Collapsed;
            elements["DisconnectButton"].Visibility = Visibility.Visible;
            ((TextBlock)elements["LinkStateText"]).Text = "실제 장비 연결됨";
            ((TextBlock)elements["HardwareStateText"]).Text = "Pi 연결 · Arduino 응답";
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            faults.AddRange(Inspect(root, size, elements, HoldControls.Concat(["DisconnectButton", "HardwareStateText", "AutoMatchSummary"])));
            ((ComboBox)elements["PoseViewBox"]).SelectedIndex = 4;
            elements["RecoverButton"].Visibility = Visibility.Visible;
            elements["ConnectButton"].Visibility = Visibility.Collapsed;
            elements["DisconnectButton"].Visibility = Visibility.Visible;
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            faults.AddRange(Inspect(root, size, elements, HoldControls.Concat(["DisconnectButton", "RecordSharedButton"])));
            if (camera.ActualHeight < 160)
                faults.Add("video viewport too small with matching details");
            if (Descendants(root).OfType<ScrollViewer>().Any(scroll => Ancestor<Control>(scroll) is null))
                faults.Add("workspace contains a top-level scroll viewer");
            if (imageDirectory is not null)
                Render(root, size, scale, imageDirectory, $"{width}x{height}-{scale * 100:0}-hold.png");
            var details = $"video {camera.ActualWidth:0}x{camera.ActualHeight:0}, list height {list.ActualHeight:0}";
            var tabs = (TabControl)window.FindName("WorkspaceTabs");
            tabs.SelectedIndex = 1;
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var monitor = (SupplyMonitor)window.FindName("MonitorPage");
            foreach (var name in new[] { "Back", "ContinuousAction", "SingleAction", "Halt", "Phase", "Coordinates",
                         "SensorStatus", "Remaining", "Completed", "HistoryToggle", "RecentSupply" })
                if (!Inside((FrameworkElement)monitor.FindName(name), root, new Rect(size)))
                    faults.Add("supply monitor clips " + name);
            if (imageDirectory is not null)
                Render(root, size, scale, imageDirectory, $"{width}x{height}-{scale * 100:0}-supply.png");
            ((Button)monitor.FindName("HistoryToggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            root.UpdateLayout();
            if (!Inside((DataGrid)monitor.FindName("HistoryTable"), root, new Rect(size)))
                faults.Add("expanded supply history clipped");
            results.Add(faults.Count == 0 ? $"PASS {label}: {details}" : $"FAIL {label}: {string.Join("; ", faults)}");
            failed |= faults.Count > 0;

            window.Close();
        }
        File.WriteAllLines(report, results);
        return failed ? 1 : 0;
    }

    private static List<string> Inspect(FrameworkElement root, Size size, IReadOnlyDictionary<string, FrameworkElement> elements,
        IEnumerable<string> modeControls)
    {
        var faults = new List<string>();
        foreach (var name in AlwaysVisible.Concat(modeControls))
        {
            if (!Inside(elements[name], root, new Rect(size)))
                faults.Add($"{name} clipped");
        }
        var motors = (ItemsControl)elements["MotorRows"];
        var buttons = Descendants(motors).OfType<Button>().ToArray();
        if (motors.Items.Count != 6 || buttons.Length != 18 || buttons.Count(button => button.Tag is "-1" or "1") != 12)
            faults.Add("six motor rows, six selection buttons and twelve jog buttons required");
        foreach (var button in buttons)
        {
            var row = Ancestor<ContentPresenter>(button);
            if (row is null || button.ActualHeight < 24 || !Inside(button, row, new Rect(row.RenderSize)))
                faults.Add("a motor button does not fit within its row");
            else if (button.Tag is not ("-1" or "1"))
            {
                var pulse = Descendants(row).OfType<TextBlock>().Single(block => Grid.GetColumn(block) == 1);
                var center = pulse.TranslatePoint(new Point(pulse.ActualWidth / 2, pulse.ActualHeight / 2), row);
                foreach (var point in new[] { center, new Point(center.X / 2, center.Y) })
                {
                    DependencyObject? hit = null;
                    // This visual tree is measured off-screen and has no visible presentation source.
                    VisualTreeHelper.HitTest(row,
                        visual => visual is UIElement { IsHitTestVisible: false }
                            ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
                        result =>
                        {
                            hit = result.VisualHit;
                            return HitTestResultBehavior.Stop;
                        },
                        new PointHitTestParameters(point));
                    if (!ReferenceEquals(hit, button) && (hit is null || !ReferenceEquals(Ancestor<Button>(hit), button)))
                    {
                        faults.Add($"{button.Content} cannot be selected across its label and pulse columns");
                        break;
                    }
                }
            }
        }
        var list = (DataGrid)elements["PoseGrid"];
        foreach (var column in list.Columns.Where(column => column.Header is string label && label.StartsWith('M')))
            if (column.ActualWidth < 52)
                faults.Add($"pose column {column.Header} too narrow ({column.ActualWidth:0} DIP)");
        foreach (var name in new[] { "RecordButton", "StopButton" })
        {
            var content = Descendants(elements[name]).OfType<TextBlock>().FirstOrDefault();
            if (content?.Foreground is not SolidColorBrush brush || brush.Color != Colors.White)
                faults.Add($"{name} label must be white on the colored fill");
        }
        return faults;
    }

    private static bool Inside(FrameworkElement target, Visual reference, Rect frame)
    {
        if (target.Visibility != Visibility.Visible || target.ActualWidth < 1 || target.ActualHeight < 1)
            return false;
        frame.Inflate(1.1, 1.1);
        var bounds = target.TransformToAncestor(reference).TransformBounds(new Rect(target.RenderSize));
        return frame.Contains(bounds);
    }

    private static T? Ancestor<T>(DependencyObject value) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(value); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is T result) return result;
        return null;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static void Render(FrameworkElement root, Size size, double scale, string directory, string filename)
    {
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, filename));
        encoder.Save(file);
    }
}
