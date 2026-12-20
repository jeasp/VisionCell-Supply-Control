using System.Windows;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private sealed class SupplyHold(string reason, int? cylinderCycle)
    {
        public string Reason { get; } = reason;
        public int? CylinderCycle { get; } = cylinderCycle;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int[]? HeldPulses { get; set; }
    }

    private SupplyHold? supplyHold;
    private Action? checkSupplyCamera;
    private bool supplyCanPause;
    private int supplyResumeGeneration;
    private string supplyActivity = "대기 중";
    private string? supplyResult;

    private async Task StopOrHoldSupplyAsync()
    {
        if (batchRun is null || !supplyCanPause || supplyHold is not null)
        {
            await StopMotionAsync();
            return;
        }
        try { await HoldSupplyAsync("집게와 작업 경로를 확인하세요."); }
        catch (TeachingException ex)
        {
            batchRun?.Cancel();
            Feedback(ex.Message, warning: true);
        }
    }

    private async Task HoldSupplyAsync(string reason)
    {
        if (supplyHold is not null) return;
        var hold = new SupplyHold(reason, motors.Cylinder?.Cycle);
        supplyHold = hold;
        UpdateScreen();
        await motors.StopAsync();
        var state = motors.Snapshot;
        if (!state.Fresh || !state.CanRecover || state.PositionUs is null)
            throw new TeachingException("STATE", "정지 위치 응답을 확인할 수 없습니다.");
        hold.HeldPulses = (int[])state.PositionUs.Clone();
        UpdateScreen();
    }

    private async Task WaitForSupplyResumeAsync(CancellationToken token)
    {
        while (supplyHold is { } hold)
        {
            checkSupplyCamera?.Invoke();
            await Task.WhenAny(hold.Released.Task, Task.Delay(150, token));
            token.ThrowIfCancellationRequested();
        }
    }

    private bool CanContinueSupply(MotorSnapshot state) =>
        supplyHold is { HeldPulses: { } pulses, CylinderCycle: int cycle } && batchRun is { IsCancellationRequested: false } &&
        !manualMove && !stopping && !closing && !disconnecting && state.CanMove &&
        state.PositionUs is { } current && pulses.AsSpan().SequenceEqual(current) &&
        cameraFeed?.Snapshot is { Problem: null, Frame.IsFresh: true }
        && motors.Cylinder is { Phase: 0 or 4 } cylinder && cylinder.Cycle == cycle;

    private void ResumeSupply_Click(object? sender, RoutedEventArgs e)
    {
        if (supplyHold is not { } hold || !CanContinueSupply(motors.Snapshot)) return;
        try { checkSupplyCamera?.Invoke(); }
        catch (TeachingException ex)
        {
            batchRun?.Cancel();
            Feedback(ex.Message, warning: true);
            return;
        }
        supplyHold = null;
        supplyResumeGeneration++;
        hold.Released.TrySetResult();
        UpdateScreen();
    }
}
