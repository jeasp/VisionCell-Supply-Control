using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private (ImageFit Fit, CameraProfile? Profile)? teachingGuideLayout;
    private (ImageFit Fit, GearPoint Point, string Name)? savedGearGuideLayout;

    private void TeachingGuide_Changed(object sender, RoutedEventArgs e) => UpdateTeachingGuide();

    private ContextMenu? BuildTeachingPointMenu(CameraFrame frame, ImageFit fit, Point pointer)
    {
        var openedProject = project;
        var feed = cameraFeed;
        var profile = CurrentCameraProfile;
        bool CanUseFrame() => TeachingGuideToggle.IsChecked == true && !AutoMatchEnabled
            && CanEditProject(motors.Snapshot) && ReferenceEquals(project, openedProject)
            && ReferenceEquals(cameraFeed, feed) && CurrentCameraProfile == profile
            && shownCamera is { PreviewOnly: false } current && current.Continuity == frame.Continuity && SameCameraGeometry(current, frame)
            && !(frozenCamera is not null && cameraSourceChanged);

        if (!CanUseFrame() || !fit.TryPixel(pointer.X, pointer.Y, out int x, out int y)) return null;
        const double hitRadius = 8; // WPF display units, independent of video resolution and zoom.
        var hits = project.Locations.Select((gear, index) => (gear, index, point: gear.Point))
            .Where(hit => hit.point.Width == fit.PixelWidth && hit.point.Height == fit.PixelHeight)
            .Select(hit =>
            {
                var center = fit.ToView(hit.point.X, hit.point.Y);
                return (hit.gear, hit.index, hit.point, distance: (new Point(center.X, center.Y) - pointer).LengthSquared);
            })
            .Where(hit => hit.distance <= hitRadius * hitRadius).OrderBy(hit => hit.distance).ToArray();
        if (hits.Length == 0) return null;

        var menu = new ContextMenu { PlacementTarget = VideoViewport,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        if (hits.Length == 1)
        {
            GearSelector.SelectedItem = hits[0].gear;
            ClearPointSelection();
            UpdateScreen();
        }
        foreach (var hit in hits)
        {
            var prefix = hits.Length > 1 ? $"목록 {hit.index + 1} · " : "";
            var item = new MenuItem { Header = $"{prefix}{hit.gear.Name} ({hit.point.X}, {hit.point.Y}) 삭제…", Tag = hit.gear };
            item.Click += (_, _) =>
            {
                if (!CanUseFrame() || !project.Locations.Contains(hit.gear) || hit.gear.Point != hit.point) return;
                GearSelector.SelectedItem = hit.gear;
                ConfirmDeleteGear(hit.gear);
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var selectCenter = new MenuItem { Header = "여기를 기어 중심으로 선택" };
        selectCenter.Click += (_, _) => { if (CanUseFrame()) SelectClickedCenter(frame, x, y); };
        menu.Items.Add(selectCenter);
        return menu;
    }

    private void UpdateSavedGearGuide()
    {
        if (!ready) return;
        var viewWidth = VideoViewport.ActualWidth;
        var viewHeight = VideoViewport.ActualHeight;
        if (AutoMatchEnabled || SelectedGear is not { Point: var point } gear
            || shownCamera is not { PreviewOnly: false } frame || (frozenCamera is not null && cameraSourceChanged)
            || viewWidth <= 0 || viewHeight <= 0
            || point.Width != frame.Image.PixelWidth || point.Height != frame.Image.PixelHeight
            || (gear.CameraProfile is { } profile ? profile != CurrentCameraProfile : activeCalibration is not null))
        {
            if (SavedGearGuideLayer.Children.Count > 0) SavedGearGuideLayer.Children.Clear();
            savedGearGuideLayout = null;
            return;
        }

        var fit = ImageFit.Within(viewWidth, viewHeight, point.Width, point.Height);
        if (savedGearGuideLayout == (fit, point, gear.Name)) return;
        savedGearGuideLayout = (fit, point, gear.Name);
        SavedGearGuideLayer.Children.Clear();

        var (x, y) = fit.ToView(point.X, point.Y);
        var marker = new Rectangle { Width = 26, Height = 26, RadiusX = 3, RadiusY = 3, Stroke = Brushes.Plum, StrokeThickness = 2.5 };
        Canvas.SetLeft(marker, x - marker.Width / 2);
        Canvas.SetTop(marker, y - marker.Height / 2);
        SavedGearGuideLayer.Children.Add(marker);
        var center = new Ellipse { Width = 4, Height = 4, Fill = Brushes.Plum };
        Canvas.SetLeft(center, x - center.Width / 2);
        Canvas.SetTop(center, y - center.Height / 2);
        SavedGearGuideLayer.Children.Add(center);

        var label = new Border
        {
            Background = Brush("Video"), CornerRadius = new CornerRadius(3), Padding = new Thickness(4, 1, 4, 1),
            MaxWidth = viewWidth,
            Child = new TextBlock
            {
                Text = $"저장 ({point.X}, {point.Y}) · {gear.Name}", Foreground = Brushes.Plum,
                FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
        label.Measure(new Size(viewWidth, double.PositiveInfinity));
        var right = x + 17;
        var left = right + label.DesiredSize.Width <= viewWidth ? right : x - 17 - label.DesiredSize.Width;
        Canvas.SetLeft(label, Math.Clamp(left, 0, Math.Max(0, viewWidth - label.DesiredSize.Width)));
        Canvas.SetTop(label, Math.Clamp(y - label.DesiredSize.Height / 2, 0, Math.Max(0, viewHeight - label.DesiredSize.Height)));
        SavedGearGuideLayer.Children.Add(label);
    }

    private void UpdateTeachingGuide()
    {
        if (!ready) return;
        if (TeachingGuideToggle.IsChecked != true || shownCamera is not { PreviewOnly: false } frame ||
            (frozenCamera is not null && cameraSourceChanged) || VideoViewport.ActualWidth <= 0 || VideoViewport.ActualHeight <= 0)
        {
            if (TeachingGuideLayer.Children.Count > 0) TeachingGuideLayer.Children.Clear();
            TeachingGuideKey.Visibility = Visibility.Collapsed;
            teachingGuideLayout = null;
            return;
        }

        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        var fit = ImageFit.Within(VideoViewport.ActualWidth, VideoViewport.ActualHeight, width, height);
        var profile = CurrentCameraProfile;
        if (teachingGuideLayout == (fit, profile)) return;
        teachingGuideLayout = (fit, profile);
        TeachingGuideLayer.Children.Clear();

        var registered = new GeometryGroup();
        var unverified = new GeometryGroup();
        int otherSize = 0;
        foreach (var location in project.Locations)
        {
            var point = location.Point;
            if (point.Width != width || point.Height != height) { otherSize++; continue; }
            var (x, y) = fit.ToView(point.X, point.Y);
            var group = profile is not null && location.CameraProfile == profile ? registered : unverified;
            group.Children.Add(new EllipseGeometry(new Point(x, y), 3.5, 3.5));
        }
        AddGuideDots(registered, Brushes.DarkSlateGray);
        AddGuideDots(unverified, Brushes.Gold);

        var supportsStickers = activeCalibration is not null || (long)width * 3 == (long)height * 4;
        if (supportsStickers) DrawStickerCenters(fit);
        var stickers = activeCalibration is not null ? "저장된 스티커 중심 A–D"
            : supportsStickers ? "스티커 중심 A–D" : "스티커 가이드 · 4:3 영상 필요";
        var legend = $"{stickers}  ·  저장 티칭점 {registered.Children.Count + unverified.Children.Count}개";
        if (unverified.Children.Count > 0) legend += $"  ·  노란 테두리 {unverified.Children.Count}개 (카메라 미일치·미등록)";
        if (otherSize > 0) legend += $"  ·  다른 해상도 {otherSize}개 제외";
        TeachingGuideLegend.Text = legend;
        TeachingGuideKey.Visibility = Visibility.Visible;
    }

    private void AddGuideDots(GeometryGroup dots, Brush outline)
    {
        if (dots.Children.Count == 0) return;
        dots.FillRule = FillRule.Nonzero;
        dots.Freeze();
        TeachingGuideLayer.Children.Add(new Path { Data = dots, Fill = Brushes.Aquamarine, Stroke = outline, StrokeThickness = 1.5 });
    }

    private void DrawStickerCenters(ImageFit fit)
    {
        var boundary = new Polygon { Stroke = Brushes.Salmon, StrokeThickness = 1, StrokeDashArray = [5, 4] };
        TeachingGuideLayer.Children.Add(boundary);
        for (var i = 0; i < 4; i++)
        {
            var name = ((char)('A' + i)).ToString();
            var center = activeCalibration?.Stickers[i] ?? CameraCalibrationVision.StickerGuidePoint(i, fit.PixelWidth, fit.PixelHeight);
            var (x, y) = fit.ToView(center.X, center.Y);
            boundary.Points.Add(new Point(x, y));
            AddGuideElement(new Ellipse
            {
                Tag = name, Width = 18, Height = 18, Stroke = Brushes.OrangeRed, StrokeThickness = 2.5,
            }, x - 9, y - 9);
            AddGuideElement(new Rectangle { Width = 12, Height = 1.5, Fill = Brushes.White }, x - 6, y - .75);
            AddGuideElement(new Rectangle { Width = 1.5, Height = 12, Fill = Brushes.White }, x - .75, y - 6);
            AddGuideElement(new TextBlock
            {
                Text = name, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                Background = Brush("Video"), Padding = new Thickness(2, 0, 2, 0),
            }, x + 10, y - 7);
        }
    }

    private void AddGuideElement(UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        TeachingGuideLayer.Children.Add(element);
    }
}
