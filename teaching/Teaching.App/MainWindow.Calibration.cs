using System.IO;
using System.Text.Json;
using System.Windows;

namespace Teaching.App;

public partial class MainWindow
{
    private CameraCalibrationWindow? calibrationWindow;
    private CamCalibration? activeCalibration;
    private string CalibrationSetup => settings.Vision.CameraSetup.Trim();

    private void CameraCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (calibrationWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new CameraCalibrationWindow(() => (cameraFeed, CalibrationSetup),
            () => activeCalibration, ApplyCameraCalibration) { Owner = this };
        calibrationWindow = window;
        window.Closed += (_, _) => calibrationWindow = null;
        window.Show();
    }

    private void LoadCameraCalibration()
    {
        activeCalibration = null;
        if (cameraFeed is not { } feed) return;
        try
        {
            activeCalibration = CamCalibration.Read(paths, feed.Source, CalibrationSetup);
            feed.ConfigureCalibration(activeCalibration);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            feed.ConfigureCalibration(null, "저장된 보정을 읽지 못했습니다. 카메라 보정 창에서 다시 등록하세요.");
        }
    }

    private void ApplyCameraCalibration(CamCalibration model)
    {
        if (!CanEditProject(motors.Snapshot) || interpolationCheck is not null || supplyHold is not null)
            throw new InvalidOperationException("진행 중인 동작 또는 공급 시험을 종료한 뒤 저장하세요.");
        if (cameraFeed is not { } feed || feed.Source != model.Source || CalibrationSetup != model.Setup
            || feed.RawSnapshot is not { Problem: null, Frame: { IsFresh: true } frame }
            || frame.Image.PixelWidth != model.Width || frame.Image.PixelHeight != model.Height)
            throw new InvalidOperationException("카메라 연결 또는 해상도가 바뀌었습니다. 현재 영상에서 다시 등록하세요.");
        model.Save(paths);
        feed.ConfigureCalibration(model);
        activeCalibration = model;
        latestCamera = null;
        ClearCameraSelection();
        UpdateScreen();
    }
}
