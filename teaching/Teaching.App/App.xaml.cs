using System.IO;
using System.Windows;

namespace Teaching.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--check-layout", var report, ..])
        {
            try
            {
                Shutdown(LayoutCheck.Run(report, e.Args.Length > 2 ? e.Args[2] : null));
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(report, $"FAIL {ex}"); }
                catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
                Shutdown(1);
            }
            return;
        }
        if (e.Args is ["--check-workflow", var workflowReport])
        {
            DirectoryInfo? scratch = null;
            try
            {
                scratch = Directory.CreateTempSubdirectory("RobotArmTeaching-");
                var checkWindow = new MainWindow(layoutCheck: true, testPaths: new(scratch.FullName));
                var results = await checkWindow.CheckWorkflowAsync();
                File.WriteAllLines(workflowReport, results);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(workflowReport, $"FAIL {ex}"); }
                catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
                Shutdown(1);
            }
            finally
            {
                try
                {
                    if (scratch is not null)
                    {
                        foreach (var name in new[] { "recovery.json", "damaged.json" })
                            File.Delete(Path.Combine(scratch.FullName, name));
                        scratch.Delete();
                    }
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException) { }
            }
            return;
        }

        var window = new MainWindow(layoutCheck: false, preferSimulation: e.Args is ["--prefer-simulation"]);
        if (e.Args is ["--simulation"])
            window.SelectSimulationMode();
        MainWindow = window;
        MainWindow.Show();
    }
}
