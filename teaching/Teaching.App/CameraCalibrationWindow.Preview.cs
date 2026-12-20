using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Teaching.App;

public partial class CameraCalibrationWindow
{
    private void DrawPreview(Analysis view)
    {
        var title = view.Aligned ? "작업면 정렬 영상" : "실시간 원본 영상";
        ShowImage(view.Preview, title);
        Markers.Children.Clear();
        var scale = Math.Min(SensorPlane.Width / 640, SensorPlane.Height / 480);
        if (view.Aligned)
        {
            Legend.Text = "녹색 원 · 현재 기어 중심     노란 십자 · 이동 전 중심";
            if (view.Gear is Point gear) AddDot(gear, 9 * scale, Brushes.Transparent, Brushes.Lime, 2.4 * scale);
            if (baseline is not null) AddCross(baseline.Center, Brushes.Gold, 8 * scale, 1.8 * scale);
            return;
        }
        Legend.Text = "하늘색 십자 · 권장 위치     주황색 원 · 실제 스티커 중심";
        for (var i = 0; i < 4; i++)
        {
            var point = CameraCalibrationVision.StickerGuidePoint(i, SensorPlane.Width, SensorPlane.Height);
            AddCross(point, Brushes.DeepSkyBlue, 10 * scale, 2 * scale);
            var label = new TextBlock
            {
                Text = ((char)('A' + i)).ToString(), FontSize = 15 * scale, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = Brushes.MidnightBlue, Padding = new Thickness(2 * scale, 0, 2 * scale, 0)
            };
            Canvas.SetLeft(label, point.X + 10 * scale);
            Canvas.SetTop(label, point.Y - 18 * scale);
            Markers.Children.Add(label);
        }
        foreach (var point in view.Stickers)
        {
            AddDot(point, 7 * scale, Brushes.Transparent, Brushes.White, 4 * scale);
            AddDot(point, 7 * scale, Brushes.Transparent, Brushes.OrangeRed, 2 * scale);
            AddDot(point, 1.7 * scale, Brushes.OrangeRed, Brushes.Transparent, 0);
        }
    }

    private void AddCross(Point point, Brush brush, double radius, double thickness)
    {
        Markers.Children.Add(new Line
        {
            X1 = point.X - radius, X2 = point.X + radius, Y1 = point.Y, Y2 = point.Y,
            Stroke = brush, StrokeThickness = thickness
        });
        Markers.Children.Add(new Line
        {
            X1 = point.X, X2 = point.X, Y1 = point.Y - radius, Y2 = point.Y + radius,
            Stroke = brush, StrokeThickness = thickness
        });
    }

    private void AddDot(Point point, double radius, Brush fill, Brush stroke, double thickness)
    {
        var dot = new Ellipse
        {
            Width = 2 * radius, Height = 2 * radius, Fill = fill, Stroke = stroke, StrokeThickness = thickness
        };
        Canvas.SetLeft(dot, point.X - radius);
        Canvas.SetTop(dot, point.Y - radius);
        Markers.Children.Add(dot);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var ownerHandle = new WindowInteropHelper(Owner ?? this).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(ownerHandle, 2), ref monitor))
        {
            var dpi = GetDpiForWindow(ownerHandle);
            var scale = dpi == 0 ? 1d : dpi / 96d;
            MaxWidth = (monitor.Work.Right - monitor.Work.Left) / scale;
            MaxHeight = (monitor.Work.Bottom - monitor.Work.Top) / scale;
        }
        else
        {
            MaxWidth = SystemParameters.WorkArea.Width;
            MaxHeight = SystemParameters.WorkArea.Height;
        }
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        var handle = new WindowInteropHelper(this).Handle;
        var ownerHandle = new WindowInteropHelper(Owner ?? this).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(ownerHandle, 2), ref monitor) || !GetWindowRect(handle, out var window)
            || !GetWindowRect(ownerHandle, out var owner)) return;
        var width = window.Right - window.Left;
        var height = window.Bottom - window.Top;
        var left = Math.Clamp((owner.Left + owner.Right - width) / 2,
            monitor.Work.Left, Math.Max(monitor.Work.Left, monitor.Work.Right - width));
        var top = Math.Clamp((owner.Top + owner.Bottom - height) / 2,
            monitor.Work.Top, Math.Max(monitor.Work.Top, monitor.Work.Bottom - height));
        SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr handle, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
