using System.Diagnostics;
using System.Globalization;

namespace Teaching.Core;

public sealed class SimulationHost : IAsyncDisposable
{
    private readonly Process process;
    public int ControlPort { get; }
    public int CameraPort { get; }

    private SimulationHost(Process process, int controlPort, int cameraPort)
    {
        this.process = process;
        ControlPort = controlPort;
        CameraPort = cameraPort;
    }

    public static async Task<SimulationHost> StartAsync(string baseDirectory, CancellationToken cancellationToken = default)
    {
        var (python, relay, firmware, image) = Locate(baseDirectory);
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = Path.GetDirectoryName(relay)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-u", relay, "--simulate", "--firmware", firmware,
            "--demo-frame", image, "--host", "127.0.0.1", "--control-port", "0", "--camera-port", "0" })
            info.ArgumentList.Add(argument);
        info.Environment.Remove("TEACHING_TOKEN");

        var process = new Process { StartInfo = info };
        var started = false;
        try
        {
            started = process.Start();
            if (!started) throw new InvalidOperationException();
            process.ErrorDataReceived += (_, _) => { }; // Drain diagnostics without retaining child output.
            process.BeginErrorReadLine();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(TimeSpan.FromSeconds(5));
            var line = await process.StandardOutput.ReadLineAsync(startup.Token).ConfigureAwait(false);
            if (line?.Split(',') is not ["LISTEN", var control, var camera]
                || !Port(control, out var controlPort) || !Port(camera, out var cameraPort))
                throw new InvalidDataException();
            _ = DrainOutputAsync(process.StandardOutput);
            return new(process, controlPort, cameraPort);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { if (started) await CloseProcessAsync(process).ConfigureAwait(false); }
            finally { process.Dispose(); }
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            throw new TeachingException("SIMULATION", "시뮬레이션을 시작할 수 없습니다. 빌드 결과의 simulation 폴더를 확인하세요.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseProcessAsync(process).ConfigureAwait(false); }
        finally { process.Dispose(); }
    }

    private static async Task CloseProcessAsync(Process child)
    {
        try
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (TimeoutException) { }
    }

    private static async Task DrainOutputAsync(StreamReader output)
    {
        try { while (await output.ReadLineAsync().ConfigureAwait(false) is not null) { } }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static bool Port(string value, out int port) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

    private static (string Python, string Relay, string Firmware, string Image) Locate(string baseDirectory)
    {
        var bundle = Path.Combine(baseDirectory, "simulation");
        var bundled = (Path.Combine(bundle, "python", "python.exe"), Path.Combine(bundle, "relay.py"),
            Path.Combine(bundle, "firmware-sim.exe"), Path.Combine(bundle, "workbench.jpg"));
        if (HasFiles(bundled)) return bundled;
        // Integration tests can pass the solution root directly.
        var runtime = Path.Combine(bundle, "windows-x64");
        var dev = (Path.Combine(runtime, "python", "python.exe"), Path.Combine(baseDirectory, "pi", "relay.py"),
            Path.Combine(runtime, "firmware-sim.exe"), Path.Combine(baseDirectory, "assets", "simulation.jpg"));
        if (HasFiles(dev)) return dev;
        throw new TeachingException("SIMULATION", "시뮬레이션 구성 파일이 없습니다. 소스 폴더 전체를 풀고 Teaching.App을 다시 빌드하세요.");
    }

    private static bool HasFiles((string Python, string Relay, string Firmware, string Image) paths) =>
        File.Exists(paths.Python) && File.Exists(paths.Relay) && File.Exists(paths.Firmware) && File.Exists(paths.Image);
}
