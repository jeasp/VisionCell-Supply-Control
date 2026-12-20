using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Teaching.Core;

namespace Teaching.App;

internal static class RememberedConnection
{
    private const int MaxFileBytes = 4096;

    public static string Read(AppPaths paths, StationSettings station)
    {
        try
        {
            using var file = File.OpenRead(paths.ConnectionToken);
            if (file.Length is <= 0 or > MaxFileBytes)
                return "";
            var encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
            var clear = ProtectedData.Unprotect(encrypted, StationContext(station), DataProtectionScope.CurrentUser);
            try
            {
                var token = Encoding.UTF8.GetString(clear);
                return StationSettings.ValidToken(token) ? token : "";
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return "";
        }
    }

    public static void Write(AppPaths paths, StationSettings station, string token)
    {
        var temporary = Path.Combine(paths.Directory, $"connection-token-{Guid.NewGuid():N}.tmp");
        var clear = Encoding.UTF8.GetBytes(token);
        try
        {
            var encrypted = ProtectedData.Protect(clear, StationContext(station), DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(paths.Directory);
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, paths.ConnectionToken, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new TeachingException("SETTINGS", "장비에 연결했지만 토큰을 저장할 수 없습니다.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static byte[] StationContext(StationSettings station) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"RobotArmTeaching.VS2022\n{station.Host.ToUpperInvariant()}\n{station.ControlPort}\n{station.CameraPort}"));
}
