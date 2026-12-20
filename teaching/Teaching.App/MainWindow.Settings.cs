using System.Windows;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditProject(motors.Snapshot))
            return;
        var edit = Dialogs.EditStation(this, settings, token, HasConnection);
        if (edit is null)
            return;
        fileBusy = true;
        UpdateScreen();
        try
        {
            if (motors.Snapshot.Mode is MotorMode.Idle or MotorMode.Off or MotorMode.Halted)
            {
                await motors.UpdateSettingsAsync(edit.Settings.Motion);
                activeMotion = edit.Settings.Motion;
            }
            settings = edit.Settings;
            UpdateMotorDescriptions();
            token = edit.Token;
            StationSettings.Write(paths, settings);
            Feedback("연결 및 모터 설정을 적용했습니다.");
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
        finally
        {
            fileBusy = false;
            UpdateScreen();
        }
    }

    private void VisionSettings_Click(object sender, RoutedEventArgs e)
    {
        var image = shownCamera?.Image ?? latestCamera?.Image;
        var edit = Dialogs.EditVision(this, settings.Vision, image?.PixelWidth, image?.PixelHeight);
        if (edit is null)
            return;
        try
        {
            var profileChanged = edit.CameraSetup != settings.Vision.CameraSetup;
            settings = settings.WithVision(edit);
            if (profileChanged)
            {
                LoadCameraCalibration();
                latestCamera = null;
                ClearCameraSelection();
            }
            else
            {
                ClearCircleChoices();
                InvalidateAutomaticMatch();
            }
            DrawVideoOverlay();
            StationSettings.Write(paths, settings, requireInitialInRange: false);
            Feedback("검출 설정을 적용했습니다.");
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
        UpdateScreen();
    }

    private void Log_Click(object sender, RoutedEventArgs e) => Dialogs.ShowLog(this, motors.ExportLog);

    private void Help_Click(object sender, RoutedEventArgs e) => Dialogs.ShowHelp(this);
}
