using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private async Task CheckDraggedMotorOrderAsync()
    {
        var initial = new[] { 1500, 1500, 1500, 1500, 1500, 1500 };
        var pose = new TaughtPose
        {
            Name = "드래그 검사", PositionUs = [1501, 1502, 1503, 1504, 1505, 1506], MoveMs = 901, WaitMs = 25,
        };
        await ManualMoveAsync(() => motors.MoveAsync(initial, 100), "drag test start");
        var before = CountSent("MOVE");
        pose.MotorGroups = Dialogs.CheckMotorOrderEditing(this, pose);
        Require(CountSent("MOVE") == before, "dragging and applying motor order must not send motion");
        var path = Path.Combine(paths.Directory, "dragged-motor-order.json");
        try
        {
            await ProjectStore.SaveAsync(path, new TeachingProject { Dropoff = [pose] });
            pose = (await ProjectStore.LoadAsync(path)).Dropoff.Single();
        }
        finally { File.Delete(path); }
        var result = await PlayAsync([new PlaybackStep(pose, "내려놓기", 1, Transit: false)], "dragged order");
        var targets = motors.ExportLog().Split('\n')
            .Where(line => line.Split(',', 5) is [_, "송신", _, "MOVE", _])
            .Skip(before).Select(line => line.Split("target_us=")[1].TrimEnd('\r', '"'));
        Require(result.Contains("완료", StringComparison.Ordinal) && targets.SequenceEqual(new[]
        {
            "1501/1500/1500/1500/1500/1500",
            "1501/1500/1500/1500/1500/1506",
            "1501/1500/1503/1500/1500/1506",
            "1501/1500/1503/1504/1500/1506",
            "1501/1500/1503/1504/1505/1506",
            "1501/1502/1503/1504/1505/1506",
        }), "the restored sequence must move each axis in the order set by drag and drop");
    }

    private async Task CheckMotorGroupPlaybackAsync()
    {
        var initial = new[] { 1500, 1500, 1500, 1500, 1500, 1470 };
        await ManualMoveAsync(() => motors.MoveAsync(initial, 100), "group test start");
        var saved = new TaughtPose
        {
            Name = "그룹 검사",
            PositionUs = [1510, 1520, 1530, 1540, 1500, 1600],
            MotorGroups = [new([2, 3], 350, 350), new([1], 220, 50), new([4], 310, 0)],
        };
        var path = Path.Combine(paths.Directory, "motor-group-check.json");
        TaughtPose pose;
        try
        {
            await ProjectStore.SaveAsync(path, new TeachingProject { Transit = [saved] });
            pose = (await ProjectStore.LoadAsync(path)).Transit.Single();
        }
        finally { File.Delete(path); }
        var step = new PlaybackStep(pose, "경유", 1, Transit: true);
        var before = CountSent("MOVE");
        var running = PlayAsync([step], "group sequence");
        await WaitForWorkflowStateAsync(() => playbackMessage?.Contains("그룹 1/3 M2·M3 대기 중", StringComparison.Ordinal) == true);
        Require(CountSent("MOVE") == before + 1 && motors.CapturePositionUs().SequenceEqual(
            new[] { 1500, 1520, 1530, 1500, 1500, 1470 }), "first group must hold the other motor outputs");
        await running;
        var log = motors.ExportLog().Split('\n').Select(line => line.TrimEnd('\r').Split(',', 5)).ToArray();
        var moves = log.Where(fields => fields is [_, "송신", _, "MOVE", _]).Skip(before).ToArray();
        Require(moves.Select(fields => fields[4].Trim('"')).SequenceEqual(new[]
        {
            "move_ms=350,target_us=1500/1520/1530/1500/1500/1470",
            "move_ms=220,target_us=1510/1520/1530/1500/1500/1470",
            "move_ms=310,target_us=1510/1520/1530/1540/1500/1470",
        }), "group order, requested timings, retained motors and M6");
        for (var index = 0; index < moves.Length - 1; index++)
        {
            var ack = log.Single(fields => fields is [_, "수신", _, "ACK", _] && fields[2] == moves[index][2]);
            var done = log.Single(fields => fields is [_, "수신", _, "DONE", "\"OK\""] && fields[2] == moves[index][2]);
            var delay = DateTimeOffset.Parse(moves[index + 1][0], CultureInfo.InvariantCulture)
                - DateTimeOffset.Parse(done[0], CultureInfo.InvariantCulture);
            var duration = DateTimeOffset.Parse(done[0], CultureInfo.InvariantCulture)
                - DateTimeOffset.Parse(ack[0], CultureInfo.InvariantCulture);
            Require(ack[4].Trim('"') == $"applied_ms={pose.MotorGroups[index].MoveMs}"
                && duration.TotalMilliseconds >= pose.MotorGroups[index].MoveMs - 20
                && delay.TotalMilliseconds >= pose.MotorGroups[index].WaitMs - 5,
                "the simulator must apply the move time, and the next group must wait for DONE and dwell");
        }
        Require(motors.CapturePositionUs().SequenceEqual(new[] { 1510, 1520, 1530, 1540, 1500, 1470 }), "group sequence final output");

        await ManualMoveAsync(() => motors.MoveAsync(initial, 100), "trial start");
        before = CountSent("MOVE");
        await PlayAsync([step], "selected group", pose.MotorGroups[1]);
        Require(CountSent("MOVE") == before + 1 && motors.CapturePositionUs().SequenceEqual(
            new[] { 1510, 1500, 1500, 1500, 1500, 1470 }), "single group test starts from current outputs and skips other groups");

        before = CountSent("MOVE");
        pose.PositionUs[4] = 1530;
        var preceding = new PlaybackStep(new TaughtPose { PositionUs = initial, MoveMs = 100 }, "집기", 1, Transit: false);
        var mismatch = await PlayAsync([preceding, step], "missing group");
        Require(CountSent("MOVE") == before && mismatch.Contains("M5", StringComparison.Ordinal),
            "missing changed motor in a later pose must block the route before its first move");
        pose.PositionUs[4] = 1500;
        var conflict = await PlayAsync([step], "conflicting group", new([6], 150, 0));
        Require(CountSent("MOVE") == before && conflict.Contains("M6", StringComparison.Ordinal), "transit conflict blocks a group trial");

        running = PlayAsync([step], "stop during group");
        await WaitForWorkflowStateAsync(() => motors.Snapshot.Mode == MotorMode.Moving);
        await StopMotionAsync();
        await running;
        Require(CountSent("MOVE") == before + 1 && motors.Snapshot.CanRecover, "STOP must prevent the remaining groups");
        await RecoverMotionAsync();

        await ManualMoveAsync(() => motors.MoveAsync(initial, 100), "link loss start");
        before = CountSent("MOVE");
        pose.MotorGroups[0] = pose.MotorGroups[0] with { WaitMs = 1800 };
        running = PlayAsync([step], "link loss during dwell");
        await WaitForWorkflowStateAsync(() => playbackMessage?.EndsWith("대기 중", StringComparison.Ordinal) == true);
        var previous = simulator!;
        simulator = null;
        await previous.DisposeAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Require(CountSent("MOVE") == before + 1 && motors.Snapshot.Mode == MotorMode.Fault, "loss of transport cancels remaining groups");
        await DisconnectDeviceAsync();
        connectionWork = ConnectDeviceAsync();
        await connectionWork;
        if (motors.Snapshot.CanRecover)
            await RecoverMotionAsync();
        await ManualMoveAsync(motors.InitializeAsync, "ready for connection checks");
        Require(motors.Snapshot.CanMove, "simulator must be ready after explicit recovery");
    }
}

internal static partial class Dialogs
{
    internal static List<MotorGroup> CheckMotorOrderEditing(Window owner, TaughtPose pose)
    {
        _ = new WindowInteropHelper(owner).EnsureHandle();
        var (dialog, readOrder) = CreateMotorOrderDialog(owner, pose, false, _ => Task.FromResult(""), () => Task.CompletedTask);
        var content = (FrameworkElement)dialog.Content;
        content.Measure(new Size(695, 500));
        content.Arrange(new Rect(0, 0, 695, 500));
        RequireOrder(readOrder(), [6, 2, 3, 1, 4, 5]);
        if (readOrder().Sum(group => group.MoveMs) != pose.MoveMs || readOrder().Sum(group => group.WaitMs) != pose.WaitMs)
            throw new InvalidOperationException("Default group times must preserve the total and place the wait at the end.");

        var handles = MotorHandles(content);
        if (handles.Length != 6 || handles[5].TranslatePoint(new Point(), handles[0]) is not { X: > 0, Y: 0 })
            throw new InvalidOperationException("All six motor buttons must be on one horizontal line.");
        var details = Descendants<Expander>(content).Single();
        if (details.IsExpanded)
            throw new InvalidOperationException("The detailed motor fields must be collapsed by default.");
        Drag(handles[3], handles[0].TranslatePoint(new Point(1, 0), handles[3]).X - handles[3].ActualWidth / 2);
        RequireOrder(readOrder(), [1, 6, 2, 3, 4, 5]);
        content.UpdateLayout();
        handles = MotorHandles(content);
        Drag(handles[2], handles[5].TranslatePoint(new Point(handles[5].ActualWidth - 1, 0), handles[2]).X - handles[2].ActualWidth / 2);
        var dragged = readOrder();
        RequireOrder(dragged, [1, 6, 3, 4, 5, 2]);

        content.UpdateLayout();
        handles = MotorHandles(content);
        Drag(handles[0], handles[4].TranslatePoint(new Point(1, 0), handles[0]).X - handles[0].ActualWidth / 2, canceled: true);
        RequireOrder(readOrder(), [1, 6, 3, 4, 5, 2]);
        if (pose.MotorGroups.Count != 0)
            throw new InvalidOperationException("The draft order changed the original pose before applying.");

        var mode = Descendants<CheckBox>(content).Single(check => Equals(check.Content, "지정한 순서로 이동"));
        mode.IsChecked = false;
        if (readOrder().Count != 0)
            throw new InvalidOperationException("Turning off ordered motion must restore simultaneous motion.");

        var (transit, readTransit) = CreateMotorOrderDialog(owner, pose, true, _ => Task.FromResult(""), () => Task.CompletedTask);
        RequireOrder(readTransit(), [2, 3, 1, 4, 5]);
        transit.Close();
        dialog.Close();

        var grouped = new TaughtPose { MotorGroups = [new([2, 3], 750, 100), new([1], 250, 30)] };
        var (groupDialog, readGrouped) = CreateMotorOrderDialog(owner, grouped, false, _ => Task.FromResult(""), () => Task.CompletedTask);
        var groupContent = (FrameworkElement)groupDialog.Content;
        groupContent.Measure(new Size(695, 500));
        groupContent.Arrange(new Rect(0, 0, 695, 500));
        var groupHandles = MotorHandles(groupContent);
        Drag(groupHandles[1], groupHandles[0].TranslatePoint(new Point(1, 0), groupHandles[1]).X - groupHandles[1].ActualWidth / 2);
        var groupOrder = readGrouped();
        if (groupOrder.Count != 2 || !groupOrder[0].Motors.SequenceEqual([1])
            || !groupOrder[1].Motors.SequenceEqual([2, 3]) || groupOrder[1].MoveMs != 750 || groupOrder[1].WaitMs != 100)
            throw new InvalidOperationException("A paired group and its timings must travel together.");
        groupDialog.Close();
        return dragged;
    }

    private static Thumb[] MotorHandles(DependencyObject content) => Descendants<Thumb>(content)
        .Where(handle => System.Windows.Automation.AutomationProperties.GetName(handle).StartsWith("순서 끌기", StringComparison.Ordinal))
        .ToArray();

    private static void RequireOrder(List<MotorGroup> groups, int[] expected)
    {
        if (!groups.Select(group => group.Motors.Single()).SequenceEqual(expected))
            throw new InvalidOperationException("Unexpected motor order in the editor.");
    }

    private static void Drag(Thumb handle, double distance, bool canceled = false)
    {
        handle.RaiseEvent(new DragStartedEventArgs(handle.ActualWidth / 2, handle.ActualHeight / 2) { RoutedEvent = Thumb.DragStartedEvent });
        handle.RaiseEvent(new DragDeltaEventArgs(distance, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        handle.RaiseEvent(new DragCompletedEventArgs(distance, 0, canceled) { RoutedEvent = Thumb.DragCompletedEvent });
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
