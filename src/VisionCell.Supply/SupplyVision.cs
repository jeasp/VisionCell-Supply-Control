using System.Windows.Media;
using System.Windows.Media.Imaging;
using Teaching.Core;

namespace VisionCell.Supply;

internal sealed record PickupPriority(DetectedCircle Gear, string Epoch, long Continuity, int Width, int Height)
{
    internal PickupPriority(DetectedCircle gear, CameraFrame frame)
        : this(gear, frame.Epoch, frame.Continuity, frame.Image.PixelWidth, frame.Image.PixelHeight) { }

    internal bool SameCamera(CameraFrame frame) => Epoch == frame.Epoch && Continuity == frame.Continuity
        && Width == frame.Image.PixelWidth && Height == frame.Image.PixelHeight;

    internal bool Matches(DetectedCircle candidate) => SupplyVision.Near(Gear, candidate);
}

internal static class SupplyVision
{
    // 카메라 영상을 흑백 픽셀 배열로 복사
    internal static byte[] CopyGrayscalePixels(CameraFrame frame)
    {
        var gray = new FormatConvertedBitmap(frame.Image, PixelFormats.Gray8, null, 0);
        var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        return pixels;
    }

    // 스티커 자리를 검게 지워 기어로 잘못 잡지 않게 함
    internal static void MaskStickerPixels(byte[] pixels, int width, int height, IReadOnlyList<StickerRegion> regions)
    {
        foreach (var region in regions)
        {
            var top = Math.Max(0, (int)Math.Ceiling(region.Center.Y - region.Radius));
            var bottom = Math.Min(height - 1, (int)Math.Floor(region.Center.Y + region.Radius));
            for (var y = top; y <= bottom; y++)
            {
                var offset = y - region.Center.Y;
                var span = Math.Sqrt(Math.Max(0, region.Radius * region.Radius - offset * offset));
                var left = Math.Max(0, (int)Math.Ceiling(region.Center.X - span));
                var right = Math.Min(width - 1, (int)Math.Floor(region.Center.X + span));
                if (left <= right) Array.Clear(pixels, y * width + left, right - left + 1);
            }
        }
    }

    // CAM1 기어 9개 실측값은 채움률 0.61~0.64, 네 방향 폭의 최솟값/최댓값 0.95 이상이다. 아래 상수는 검출 허용 범위다.
    internal const double MinGearFill = 0.50, MaxGearFill = 0.75, MinGearAspect = 0.85;

    // 클릭한 위치의 기어가 집을 수 있는 기어인지 확인
    internal static DetectedCircle? GearAtPixel(CameraFrame frame, VisionOptions options, int x, int y,
        IReadOnlyList<DetectedCircle> objects, TeachingProject project, CameraProfile profile, GearPoint origin)
    {
        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        if (objects.Count == 0 || x < 0 || y < 0 || x >= width || y >= height) return null;
        var region = options.RegionFor(width, height);
        if (region.Width * region.Height > WhiteGearDetector.MaxRegionPixels) return null;
        var pixels = CopyGrayscalePixels(frame);
        MaskStickerPixels(pixels, width, height, frame.StickerRegions);
        var threshold = options.DetectWhiteGear ? options.WhiteThreshold : 190;
        var minArea = options.DetectWhiteGear ? options.MinWhiteArea : options.MinRadius * options.MinRadius;
        var maxArea = options.DetectWhiteGear ? options.MaxWhiteArea : region.Width * region.Height;
        if (minArea > maxArea) return null;
        var hit = options.DetectWhiteGear
            ? WhiteGearDetector.DetectAtPixel(pixels, width, height, region, threshold, minArea, maxArea, (x, y),
                MinGearFill, MaxGearFill, MinGearAspect)
            : WhiteGearDetector.DetectAtPixel(pixels, width, height, region, threshold, minArea, maxArea, (x, y));
        if (hit is not { } silhouette) return null;
        return NearestGearSelector.Select(project, profile, origin, objects, eligible: gear => Near(silhouette, gear))?.Detection;
    }

    // 두 검출 결과가 같은 기어인지 확인 (중심 거리 8px 이내, 반지름 비슷)
    internal static bool Near(DetectedCircle a, DetectedCircle b) =>
        NearestGearSelector.Distance(a.X, a.Y, b.X, b.Y) <= 64 && Math.Abs(a.Radius - b.Radius) <= Math.Max(4, a.Radius / 5);

    // 두 장면의 기어 구성이 같은지 확인
    internal static bool SameScene(IReadOnlyList<DetectedCircle> a, IReadOnlyList<DetectedCircle> b) =>
        a.Count == b.Count && a.All(x => b.Count(y => Near(x, y)) == 1) && b.All(y => a.Count(x => Near(x, y)) == 1);
}
