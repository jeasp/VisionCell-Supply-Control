using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Teaching.Core;

namespace Teaching.App;

internal sealed record AppPaths(string Directory)
{
    public string Settings => Path.Combine(Directory, "settings.json");
    public string Recovery => Path.Combine(Directory, "recovery.json");
    public string ConnectionToken => Path.Combine(Directory, "connection-token.dat");
    public static AppPaths LayoutCheck { get; } = new("");

    public static AppPaths ForCurrentUser()
    {
        var testDirectory = Environment.GetEnvironmentVariable("TEACHING_DATA_DIR");
        return new(string.IsNullOrWhiteSpace(testDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobotArmTeaching.VS2022")
            : Path.GetFullPath(testDirectory));
    }
}

internal sealed record VisionOptions(int MinRadius = 38, int MaxRadius = 75, int RoiX = 0, int RoiY = 0,
    int RoiWidth = 0, int RoiHeight = 0, string CameraSetup = "", int MatchTolerancePixels = 10,
    bool DetectWhiteGear = false, int WhiteThreshold = 190, int MinWhiteArea = 300, int MaxWhiteArea = 50000,
    bool InterpolateCircles = false)
{
    public const int MaximumWhiteArea = 4 * 1024 * 1024;

    public PixelRegion RegionFor(int width, int height)
    {
        if (RoiWidth == 0 && RoiHeight == 0)
            return new(0, 0, width, height);
        if (RoiX > width - RoiWidth || RoiY > height - RoiHeight)
            throw new TeachingException("ROI", $"검출 영역이 {width}×{height} 영상 범위를 벗어났습니다. 검출 설정에서 영역을 줄이거나 전체 영상을 선택하세요.");
        return new(RoiX, RoiY, RoiWidth, RoiHeight);
    }

    public void Validate()
    {
        if (MinRadius is < 4 or > 2048 || MaxRadius < MinRadius || MaxRadius > 2048)
            throw new TeachingException("VISION", "반지름은 4~2048px이며 최대값이 최소값 이상이어야 합니다.");
        if (RoiX is < 0 or > 4095 || RoiY is < 0 or > 4095 || RoiWidth is < 0 or > 4096
            || RoiHeight is < 0 or > 4096 || (RoiWidth == 0) != (RoiHeight == 0))
            throw new TeachingException("VISION", "검출 영역의 크기와 위치를 확인하세요.");
        if (CameraSetup is null || CameraSetup.Length > 80 || CameraSetup.Any(char.IsControl)
            || MatchTolerancePixels is < 0 or > CameraMatcher.MaximumTolerancePixels)
            throw new TeachingException("VISION", "카메라 프로필 이름과 매칭 허용 오차(0~100px)를 확인하세요.");
        if (WhiteThreshold is < 1 or > 255 || MinWhiteArea < 1 || MaxWhiteArea < MinWhiteArea || MaxWhiteArea > MaximumWhiteArea)
            throw new TeachingException("VISION", "흰색 검출의 밝기와 면적 범위를 확인하세요.");
    }
}

internal sealed record MotorDescription(string Alias = "", string Increase = "", string Decrease = "");
internal sealed record GripperSettings(int OpenUs = 1050, int CloseUs = 1400);

internal sealed class StationSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Host { get; init; } = "raspberrypi.local";
    public int ControlPort { get; init; } = 8765;
    public int CameraPort { get; init; } = 8766;
    public MotionSettings Motion { get; init; } = MotionSettings.Default;
    public VisionOptions Vision { get; init; } = new();
    public GripperSettings Gripper { get; init; } = new();
    public MotorDescription[] Motors { get; init; } = Enumerable.Range(0, 6).Select(_ => new MotorDescription()).ToArray();
    [JsonIgnore] public bool NeedsInitialReview => Motion.Limits.Any(limit =>
        limit.InitialUs < limit.MinUs || limit.InitialUs > limit.MaxUs);

    public static bool ValidToken(string value) => value.Length is >= 16 and <= 64
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public void Validate(bool requireInitialInRange = true)
    {
        if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(char.IsWhiteSpace)
            || Uri.CheckHostName(Host) == UriHostNameType.Unknown
            || ControlPort is < 1 or > 65535 || CameraPort is < 1 or > 65535)
            throw new TeachingException("SETTINGS", "Pi 이름 또는 IP와 두 포트 번호(1~65535)를 확인하세요.");
        if (Motion is null || Motion.StepMs is < 100 or > 60000
            || Motion.InitMs is < 100 or > 60000 || Motion.Limits is not { Length: 6 }
            || Motion.Limits.Any(limit => limit is null || limit.MinUs < MotionSettings.MinPulseUs
                || limit.MaxUs > MotionSettings.MaxPulseUs || limit.MinUs > limit.MaxUs
                || limit.InitialUs is < MotionSettings.MinPulseUs or > MotionSettings.MaxPulseUs
                || limit.MaxUsPerSecond is < 1 or > MotionSettings.MaxSpeedUsPerSecond))
            throw new TeachingException("SETTINGS", "관절 펄스(544~2400µs), 속도(1~1000µs/s), 이동 시간(100~60000ms)을 확인하세요.");
        if (requireInitialInRange && NeedsInitialReview)
            throw new TeachingException("SETTINGS", "각 모터의 초기 펄스를 최소·최대 펄스 사이로 설정하세요.");
        if (Gripper is null || Gripper.OpenUs is < MotionSettings.MinPulseUs or > MotionSettings.MaxPulseUs
            || Gripper.CloseUs is < MotionSettings.MinPulseUs or > MotionSettings.MaxPulseUs)
            throw new TeachingException("SETTINGS", "집게 열기와 닫기 펄스는 544~2400µs로 설정하세요.");
        if (Vision is null)
            throw new TeachingException("SETTINGS", "검출 설정을 확인하세요.");
        Vision.Validate();
        if (Motors is not { Length: 6 } || Motors.Any(motor => motor is null ||
            new[] { motor.Alias, motor.Increase, motor.Decrease }.Any(value =>
                value is null || value.Length > 80 || value.Any(char.IsControl))))
            throw new TeachingException("SETTINGS", "모터 별칭과 방향 메모는 각각 한 줄 80자 이내로 입력하세요.");
    }

    public StationSettings WithVision(VisionOptions vision) => new()
    {
        Host = Host,
        ControlPort = ControlPort,
        CameraPort = CameraPort,
        Motion = Motion,
        Vision = vision,
        Gripper = Gripper,
        Motors = Motors,
    };

    public static StationSettings Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new();
            var info = new FileInfo(path);
            if (info.Length is 0 or > 65536)
                throw new JsonException();
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is TeachingException or IOException or UnauthorizedAccessException
            or JsonException or ArgumentOutOfRangeException)
        {
            throw new TeachingException("SETTINGS", "설정 파일을 읽을 수 없습니다. 기본값을 사용합니다. 연결 설정을 확인하세요.", ex);
        }
    }

    internal static StationSettings Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        StationSettings value;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Motion", out var motion)
            && motion.ValueKind == JsonValueKind.Object && motion.TryGetProperty("Speed", out _))
        {
            var old = root.Deserialize<LegacySettings>(Json) ?? throw new JsonException();
            if (old.Motion is not { Limits.Length: 6 })
                throw new JsonException();
            var speed = LegacyMotion.SpeedFromDegrees(old.Motion.Speed);
            var neutral = LegacyMotion.PulseFromTenths(900);
            var limits = old.Motion.Limits.Select(limit => limit is null ? throw new JsonException()
                : new JointLimit(LegacyMotion.PulseFromTenths(limit.Min), LegacyMotion.PulseFromTenths(limit.Max), neutral, speed)).ToArray();
            value = new StationSettings
            {
                Host = old.Host,
                ControlPort = old.ControlPort,
                CameraPort = old.CameraPort,
                Vision = old.Vision,
                Motion = new MotionSettings(limits, old.Motion.JogMs, old.Motion.InitMs),
            };
        }
        else
        {
            value = root.Deserialize<StationSettings>(Json) ?? throw new JsonException();
        }
        value.Validate(requireInitialInRange: false);
        return value;
    }

    public static void Write(AppPaths paths, StationSettings value, bool requireInitialInRange = true)
    {
        value.Validate(requireInitialInRange);
        var temporary = Path.Combine(paths.Directory, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(paths.Directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, paths.Settings, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TeachingException("SETTINGS", "설정 파일을 저장할 수 없습니다. 폴더의 쓰기 권한을 확인하세요.", ex);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record LegacySettings(string Host, int ControlPort, int CameraPort, LegacyMotionSettings Motion,
        VisionOptions Vision);

    private sealed record LegacyMotionSettings(int Speed, LegacyLimit[] Limits, int JogMs = 300, int InitMs = 1200);

    private sealed record LegacyLimit(int Min, int Max);
}
