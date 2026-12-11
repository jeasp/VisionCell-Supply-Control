using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Teaching.App;

internal sealed record CamCalibration(int Version, string Source, string Setup, string Id, int Width, int Height, Point[] Stickers)
{
    internal const int CurrentVersion = 2;
    private sealed record LegacyResolution(int Width, int Height);

    private static string FilePath(AppPaths paths, string source, string setup)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(source + "\n" + setup));
        return Path.Combine(paths.Directory, "camera-calibration", Convert.ToHexString(key) + ".json");
    }

    private void Validate(string source, string setup)
    {
        if (Version != CurrentVersion || Source != source || Setup != setup || !Guid.TryParseExact(Id, "N", out _)
            || Width is < 1 or > 4096 || Height is < 1 or > 4096)
            throw new InvalidDataException("스티커 보정 파일의 형식 또는 설치 정보가 맞지 않습니다.");
        if (!CameraCalibrationVision.ValidMarkerLayout(Stickers, Width, Height))
            throw new InvalidDataException("A–D 스티커의 위치와 순서를 확인하세요.");
    }

    public static CamCalibration? Read(AppPaths paths, string source, string setup)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(FilePath(paths, source, setup)));
            var model = document.RootElement.Deserialize<CamCalibration>()
                ?? throw new InvalidDataException("스티커 보정 파일이 비어 있습니다.");
            // The saved A–D positions remain the homography targets for existing installations.
            if (model.Version == 1 && document.RootElement.TryGetProperty("Lens", out var lens)
                && lens.Deserialize<LegacyResolution>() is { } size)
                model = model with { Version = CurrentVersion, Width = size.Width, Height = size.Height };
            model.Validate(source, setup);
            return model;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(AppPaths paths)
    {
        Validate(Source, Setup);
        var path = FilePath(paths, Source, Setup);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
