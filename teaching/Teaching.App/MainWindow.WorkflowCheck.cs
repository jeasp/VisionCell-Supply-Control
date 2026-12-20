using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    internal async Task<IReadOnlyList<string>> CheckWorkflowAsync()
    {
        var results = new List<string>();
        ExpectInputError(() => new VisionOptions(MinRadius: 3).Validate(), "radius below 4px");
        ExpectInputError(() => Dialogs.ParsePose(" ", "1200", "0"), "blank pose name");
        ExpectInputError(() => Dialogs.ParsePose("기어 접근", "99", "0"), "movement below 100ms");
        ExpectInputError(() => Dialogs.ParsePose("기어 접근", "1200", "-1"), "negative dwell");
        results.Add("PASS invalid radius, blank name, and invalid timing are rejected");
        JogInputCheck.Run();
        Require(FocusConsumesJog(new TextBox()) && FocusConsumesJog(new ComboBox())
            && FocusConsumesJog(new DataGrid()) && !FocusConsumesJog(new Button()),
            "editing controls must retain native keyboard focus");
        var stepButton = new Button { Tag = "1" };
        Require(SuppressRepeatedStepKey(Key.Enter, true, stepButton) && SuppressRepeatedStepKey(Key.Space, true, stepButton)
            && !SuppressRepeatedStepKey(Key.Enter, false, stepButton) && !SuppressRepeatedStepKey(Key.Enter, true, new TextBox()),
            "held Enter or Space on a step button must not auto-repeat");
        results.Add("PASS physical hold gate requires neutral, cancels simultaneous inputs, focus and capture loss, axis change and missed validation");
        CheckLegacySettings();
        results.Add("PASS prior station limits preserve verified 1500us and prompt review if a prior limit excludes it");

        try
        {
            Require(HoldModeSelected && SelectedJogSpeed == 20 && SpeedSelector.Visibility == Visibility.Visible
                && StepSelector.Visibility == Visibility.Collapsed,
                "a new window must open in continuous jog at 20us/s with the speed controls visible");
            recoveryTimer.Tick += RecoveryTimer_Tick;
            ConnectionModeBox.SelectedIndex = 1;
            connectionWork = ConnectDeviceAsync();
            await connectionWork;
            Require(motors.Snapshot.Mode == MotorMode.Off && CountSent("JSTART") == 0,
                "the default jog mode must connect with outputs off and no jog command");
            await WaitForWorkflowStateAsync(() => shownCamera is not null);
            Require(LinkStateText.Text == "시뮬레이터 연결됨" && Equals(LinkStateText.Foreground, Brush("SimInk"))
                && CameraTitle.Text == "시뮬레이션 영상" && !ConnectionModeBox.IsEnabled,
                "the connected simulator must be visibly identified and lock the mode selector");
            var frame = shownCamera!;
            var circles = await Task.Run(() => Detect(frame, settings.Vision, CancellationToken.None));
            Require(circles.Count == 3 && new[] { (148, 116), (421, 125), (275, 304) }.All(center =>
                circles.Any(circle => Math.Abs(circle.X - center.Item1) <= 5 && Math.Abs(circle.Y - center.Item2) <= 5)),
                "the sample JPEG must yield one outer circle per gear");
            SelectCameraPoint(frame, circles[0].X, circles[0].Y);
            AddGear_Click(this, new RoutedEventArgs());
            Require(SelectedGear?.Point == selectedCameraPoint, "gear selection must save the frozen source pixel and dimensions");
            Require(SequenceSelected, "new locations default to sequential recording");
            results.Add("PASS defaults to 20us/s hold mode, connects with outputs off, detects three gears and saves source coordinates");

            Require(CylinderBackButton.IsEnabled, "manual retraction is available with arm outputs off");
            await motors.EnableCylinderAsync();
            await WaitForWorkflowStateAsync(() => motors.Cylinder is { Phase: 0 });
            var retract = motors.StartCylinderRetraction();
            for (int i = 0; i < 12; i++) { retract.Renew(); await Task.Delay(20); }
            await retract.EndAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Require(await retract.Completion == JogOutcome.Released && motors.Snapshot.Mode == MotorMode.Off
                && CountSent("CYLBACK") == 1 && CountSent("CYLMAN") == 0 && CountSent("INIT") == 0,
                "releasing the cylinder must leave the arm off without a forward cycle");
            results.Add("PASS teaching cylinder retracts on its own command and releases without arm initialization or a forward stroke");

            await ManualMoveAsync(motors.InitializeAsync, "초기 자세");
            StepModeButton.IsChecked = true;
            PoseViewBox.SelectedIndex = (int)PoseView.Pickup;
            Require(StepSelector.Visibility == Visibility.Visible && SpeedSelector.Visibility == Visibility.Collapsed,
                "switching to step mode must show the step sizes");
            var first = RecordPose(CurrentPoses!)!;
            Require(first.PositionUs.All(pulse => pulse == 1500), "recorded initial pulses");
            var sentBeforeSteps = CountSent("MOVE");
            foreach (var (button, step) in new[] { (OneStepButton, 1), (FiveStepButton, 5), (TenStepButton, 10), (TwentyStepButton, 20) })
            {
                button.IsChecked = true;
                var before = motors.CapturePositionUs()[0];
                await MoveJointStepAsync(selectedJoint, 1);
                Require(motors.CapturePositionUs()[0] == before + step, $"a {step}us step must be exact");
            }
            Require(CountSent("MOVE") == sentBeforeSteps + 4, "each WPF step must send exactly one MOVE");
            var second = RecordPose(CurrentPoses!)!;
            Require(second.PositionUs[0] == 1536, "recorded stepped pulse");
            var edit = Dialogs.ParsePose("접근", "300", "2500");
            ApplyPoseEdit(second, edit);
            Require(second.Name == edit.Name && second.MoveMs == edit.MoveMs && second.WaitMs == edit.WaitMs,
                "the pose editor must commit all valid fields");
            ReorderPose(-1);
            Require(ReferenceEquals(CurrentPoses?[0], second) && ReferenceEquals(CurrentPoses?[1], first),
                "the up button must reorder the current list");
            results.Add("PASS 1/5/10/20us steps, record acknowledged output, edit name and timing, and reorder without sending motion");

            await CheckHeldJogAsync(results);

            var movesBefore = CountSent("MOVE");
            var stopsBefore = CountSent("STOP");
            var playbackWork = PlayAsync(PlaybackSteps(CurrentPoses!, CurrentListName).ToArray(), "목록 실행");
            await WaitForWorkflowStateAsync(() => playbackMessage?.EndsWith("대기 중", StringComparison.Ordinal) == true);
            Require(!RecordButton.IsEnabled && !EditPoseButton.IsEnabled && !MoveDownButton.IsEnabled && StopButton.IsEnabled,
                "record and edits must be locked during dwell while Stop remains available");
            Record_Click(this, new RoutedEventArgs());
            ReorderPose(1);
            Require(CurrentPoses is { Count: 2 } && ReferenceEquals(CurrentPoses[0], second),
                "direct record and reorder actions must be guarded during dwell");
            await StopMotionAsync();
            await playbackWork.WaitAsync(TimeSpan.FromSeconds(1));
            Require(CountSent("MOVE") == movesBefore + 1 && CountSent("STOP") == stopsBefore + 1
                && motors.Snapshot is { Mode: MotorMode.Halted, CanRecover: true, CanMove: false }
                && RecoverButton.Visibility == Visibility.Visible && RecoverButton.IsEnabled,
                "stop during dwell must prevent the second MOVE and confirm halt");
            var stopsAt = motors.Snapshot.PositionUs!;
            await RecoverMotionAsync();
            Require(motors.CapturePositionUs().SequenceEqual(stopsAt), "recovery must not change output");
            results.Add("PASS stop during dwell cancels the remaining sequence, blocks motion and requires explicit position-preserving recovery");

            var movesBeforeReconnect = CountSent("MOVE");
            var interruptedPlayback = PlayAsync(PlaybackSteps(CurrentPoses!, CurrentListName).ToArray(), "재접속 검사");
            await WaitForWorkflowStateAsync(() => playbackMessage?.EndsWith("대기 중", StringComparison.Ordinal) == true);
            await motors.DisconnectAsync();
            connectionWork = ConnectDeviceAsync();
            await connectionWork;
            Require(motors.Snapshot is { Mode: MotorMode.Idle, CanMove: true }, "reconnect must preserve enabled idle output");
            await interruptedPlayback.WaitAsync(TimeSpan.FromSeconds(6));
            Require(CountSent("MOVE") == movesBeforeReconnect + 1 && motors.CapturePositionUs()[0] == 1536,
                "reconnecting the motor link must not resume a sequence from dwell");
            results.Add("PASS reconnect during dwell retains output and cannot resume the old sequence");

            await WaitForWorkflowStateAsync(() => ownsRecovery && recoveryWrite.IsCompleted && !recoveryTimer.IsEnabled);
            var saved = await ProjectStore.LoadAsync(RecoveryPath);
            Require(saved.Locations[0].Pickup[0].WaitMs == 2500, "recovery must preserve the latest edit and order");
            // A freshly opened app sees the autosave on disk but does not own it.
            ownsRecovery = false;
            dirty = false;
            project = new();
            RefreshProject();
            await LoadProjectAsync(RecoveryPath, openAsCopy: true);
            Require(projectPath is null && dirty && project.Locations[0].Pickup[0].WaitMs == 2500,
                "opening the recovery file must restore it as an unsaved copy");
            var restored = project;
            var damaged = Path.Combine(paths.Directory, "damaged.json");
            await File.WriteAllTextAsync(damaged, "{broken");
            await LoadProjectAsync(damaged, openAsCopy: false);
            Require(ReferenceEquals(project, restored) && dirty, "a damaged file must leave the current work in place");
            await CheckTransitAsync();
            await CheckSequenceRecordingAsync();
            await CheckDraggedMotorOrderAsync();
            await CheckMotorGroupPlaybackAsync();
            await CheckConnectionModesAsync();
            results.Add("PASS autosave, single-list recording, save-time split, five-step playback, shared routes, M6 hold and mode switch");
            results.Add("PASS edit name and timing from the combined saved sequence and restore the edit after reopening");
            results.Add("PASS edit one stored motor pulse within its limits, preserve transit M6, and replay the saved edit");
            results.Add("PASS default motor order, drag in both directions, canceled drag, transit M6, and playback after save/reopen");
            results.Add("PASS motor groups, timing and output retention, one-group trial, mismatch, STOP and link loss");
            CheckRememberedConnection();
            results.Add("PASS remembered token is encrypted, bound to the saved station, and restored for the next app launch");
            return results;
        }
        finally
        {
            recoveryTimer.Stop();
            await recoveryWrite;
            await DisconnectDeviceAsync();
            await motors.DisposeAsync();
            Close();
        }
    }

    private void CheckRememberedConnection()
    {
        const string sampleToken = "fixture-token-012345";
        var station = new StationSettings { Host = "192.0.2.25", ControlPort = 8780, CameraPort = 8781 };
        try
        {
            StationSettings.Write(paths, station);
            Require(RememberedConnection.Read(paths, station) == "", "a new station must have no saved token");
            RememberedConnection.Write(paths, station, sampleToken);
            Require(File.ReadAllBytes(paths.ConnectionToken).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(sampleToken)) < 0,
                "the remembered file must not contain the plaintext token");
            Require(RememberedConnection.Read(paths, new StationSettings { Host = "192.0.2.26", ControlPort = 8780, CameraPort = 8781 }) == "",
                "a token for another station must not be restored");

            var reopened = new MainWindow(layoutCheck: true, testPaths: paths, preferSimulation: true);
            try
            {
                reopened.LoadStationSettings();
                Require(reopened.token == sampleToken && !reopened.SimulationSelected
                    && reopened.settings.Host == station.Host && reopened.settings.ControlPort == 8780
                    && reopened.settings.CameraPort == 8781 && !reopened.HasConnection,
                    "app startup must restore the station and token while waiting for Connect");
                File.WriteAllBytes(paths.ConnectionToken, [1, 2, 3]);
                reopened.LoadStationSettings();
                Require(reopened.token == "" && reopened.SimulationSelected, "unreadable token must not prevent startup");
            }
            finally { reopened.Close(); }
        }
        finally
        {
            File.Delete(paths.Settings);
            File.Delete(paths.ConnectionToken);
        }
    }

    private async Task CheckTransitAsync()
    {
        var gear = SelectedGear!;
        var pickup = gear.Pickup.ToArray();
        gear.Pickup.Clear();
        gear.Pickup.Add(new TaughtPose { Name = "들어 올리기", PositionUs = [1536, 1500, 1560, 1500, 1500, 1475], MoveMs = 100 });
        PoseViewBox.SelectedIndex = (int)PoseView.SharedDropoff;
        GearSelector.SelectedIndex = -1;
        Require(RecordButton.IsEnabled && RecordSharedButton.IsEnabled && CurrentPoses == project.Dropoff
            && ActionSummaryText.Text.Contains("공통 내려놓기"),
            "shared dropoff is the visible recording target even without a selected gear");
        PoseNameBox.Text = "집게 열기";
        RecordShared_Click(this, new RoutedEventArgs());
        var drop = SelectedPose!;
        Require(drop.Name == "집게 열기" && drop.PositionUs.SequenceEqual(motors.CapturePositionUs()),
            "named dropoff captures current output");
        await ManualMoveAsync(() => motors.StepAsync(3, 5), "M4");
        OverwritePose(drop);
        Require(drop.Name == "집게 열기" && drop.PositionUs[3] == 1505 && project.Dropoff.Count == 1,
            "overwrite replaces only pulses of the selected pose");
        ApplyPoseEdit(drop, Dialogs.ParsePose("열기", "100", "0"));
        PoseViewBox.SelectedIndex = (int)PoseView.Pickup;
        Require(!RecordButton.IsEnabled && ActionSummaryText.Text == NoPickupLocation, "pickup without a location is blocked");
        GearSelector.SelectedItem = gear;
        PoseViewBox.SelectedIndex = (int)PoseView.Transit;
        PoseNameBox.Text = "경유 1";
        var common = RecordPose(CurrentPoses!)!;
        RefreshPoseList(common);
        Require(((PoseRow)PoseGrid.SelectedItem).M6 == "집기 완료값 유지", "transit grid must identify preserved M6");
        ApplyPoseEdit(common, Dialogs.ParsePose("경유 확인", "100", "250"));
        gear.UseOwnTransit = true;
        RefreshPoseList();
        UpdateScreen();
        Require(CurrentPoses!.Count == 0 && ActionSummaryText.Text.Contains(gear.Name), "per-location transit is separate");
        Require(!RunCombinedButton.IsEnabled, "full test must not skip an empty selected route");
        PoseNameBox.Text = "전용 경유";
        RecordPose(CurrentPoses!);
        Require(CombinedSteps(gear).Select(step => step.Pose.Name).SequenceEqual(new[] { "들어 올리기", "전용 경유", "열기" }),
            "combined execution must select the location route when enabled");
        gear.UseOwnTransit = false;
        var commonSecond = new TaughtPose { Name = "경유 2", PositionUs = [1536, 1500, 1560, 1510, 1500, 1570], MoveMs = 100 };
        project.Transit.Add(commonSecond);
        RefreshPoseList(commonSecond);
        ReorderPose(-1);
        Require(project.Transit[0] == commonSecond, "transit order is editable");
        ReorderPose(1);
        RefreshPoseList(common);
        Require(CombinedSteps(gear).Select(step => step.Pose.Name).SequenceEqual(new[] { "들어 올리기", "경유 확인", "경유 2", "열기" }),
            "combined execution must retain the ordered common route");

        var startGrip = motors.CapturePositionUs()[5];
        await PlayAsync(PlaybackSteps([commonSecond], CurrentListName, transit: true).ToArray(), "경유 시험");
        Require(motors.CapturePositionUs()[5] == startGrip, "standalone transit uses the confirmed starting M6");

        common.WaitMs = 1800;
        var combined = PlayAsync(CombinedSteps(gear), "전체 시험");
        await WaitForWorkflowStateAsync(() => playbackMessage?.Contains("경유 확인 대기 중", StringComparison.Ordinal) == true);
        Require(motors.Snapshot.PositionUs?[5] == 1475 && !RecordButton.IsEnabled
            && PoseGrid.Items.OfType<PoseRow>().Single(row => row.Running).Pose == common,
            "transit must preserve the confirmed pickup grip, mark the running row and lock recording");
        var sent = CountSent("MOVE");
        await StopMotionAsync();
        await combined;
        await RecoverMotionAsync();
        Require(CountSent("MOVE") == sent && motors.CapturePositionUs()[5] == 1475
            && !PoseGrid.Items.OfType<PoseRow>().Any(row => row.Running), "stop in transit must prevent further steps and recovery cannot move");

        common.WaitMs = 0;
        var previousMoves = CountSent("MOVE");
        await PlayAsync(CombinedSteps(gear), "전체 시험");
        var targets = motors.ExportLog().Split('\n').Where(line => line.Split(',', 5) is [_, "송신", _, "MOVE", _])
            .Skip(previousMoves).Select(line => line.Split("target_us=")[1].TrimEnd('\r', '"').Split('/').Last()).ToArray();
        Require(targets.SequenceEqual(new[] { "1475", "1475", "1475", drop.PositionUs[5].ToString() })
            && motors.CapturePositionUs().SequenceEqual(drop.PositionUs),
            "all four steps must finish in order at the dropoff output");
        gear.Pickup.AddRange(pickup);
        var path = Path.Combine(paths.Directory, "transit-check.json");
        try
        {
            await ProjectStore.SaveAsync(path, project);
            var loaded = await ProjectStore.LoadAsync(path);
            Require(loaded.Transit.Select(pose => pose.Name).SequenceEqual(new[] { "경유 확인", "경유 2" })
                && loaded.Transit[1].PositionUs[5] == 1570 && loaded.Locations[0].Transit.Single().Name == "전용 경유"
                && loaded.Dropoff.Single().Name == "열기"
                && !loaded.Locations[0].UseOwnTransit, "save/reopen preserves both transit routes, pose names and mode");
        }
        finally { File.Delete(path); }
    }

    private async Task CheckSequenceRecordingAsync()
    {
        PoseViewBox.SelectedIndex = (int)PoseView.Sequence;
        var gear = SelectedGear!;
        var previousPickup = gear.Pickup.ToArray();
        var sharedDropoff = project.Dropoff.ToArray();
        var sharedTransit = project.Transit.ToArray();
        var other = new GearLocation { Name = "다른 위치", Point = gear.Point with { X = gear.Point.X + 1 } };
        project.Locations.Add(other);
        RefreshProject(gear.Id);
        var names = new[] { "잡기 직전", "M6 닫기", "중간 위치", "내려놓을 위치", "M6 열기" };
        int[][] targets =
        [
            [1520, 1490, 1500, 1500, 1500, 1500],
            [1520, 1490, 1500, 1500, 1500, 1460],
            [1500, 1520, 1505, 1500, 1500, 1460],
            [1490, 1500, 1490, 1510, 1500, 1460],
            [1490, 1500, 1490, 1510, 1500, 1500],
        ];
        var movesBefore = CountSent("MOVE");
        var path = Path.Combine(paths.Directory, "sequence-check.json");
        try
        {
            for (var index = 0; index < names.Length; index++)
            {
                await ManualMoveAsync(() => motors.MoveAsync(targets[index], 100), names[index]);
                if (index == 0)
                    PoseViewBox.SelectedIndex = (int)PoseView.Pickup;
                PoseNameBox.Text = names[index];
                Record_Click(this, new RoutedEventArgs());
                Require(SequenceSelected && SelectedPose?.Name == names[index], "record always appends to the single sequence");
                ApplyPoseEdit(SelectedPose!, new Dialogs.PoseEdit(names[index], 100, 0));
                if (index == 0)
                {
                    projectPath = path;
                    Require(await SaveProjectAsync(saveAs: false), "partial sequence can be saved without splitting");
                    var partial = await ProjectStore.LoadAsync(path);
                    Require(partial.Locations[0].Draft.Single().Name == names[0], "partial save retains the draft");
                }
            }
            Require(gear.Draft.Select(pose => pose.Name).SequenceEqual(names) && gear.Pickup.SequenceEqual(previousPickup)
                && !RunCombinedButton.IsEnabled, "uncommitted sequence must preserve the prior route and block full trial");
            CheckPoseRowSelection(gear.Draft[0]);
            await WriteRecoveryAsync();
            var recovery = await ProjectStore.LoadAsync(RecoveryPath);
            Require(recovery.Locations[0].Draft.Select(pose => pose.Name).SequenceEqual(names), "autosave preserves draft order");
            ExpectInputError(() => gear.WithSavedSequence(2, 2), "split requires a transit step");
            var prepared = gear.WithSavedSequence(2, 3);
            Require(gear.Draft.Count == 5 && gear.Pickup.SequenceEqual(previousPickup), "preparing save is non-mutating");
            await SavePreparedProjectAsync(path, [prepared]);
            await LoadProjectAsync(path, openAsCopy: false);
            Require(CountSent("MOVE") == movesBefore + names.Length, "splitting, saving and loading send no motion");
            var reopened = SelectedGear!;
            Require(reopened.Id == gear.Id && reopened.Draft.Count == 0
                && ShowingSavedSequence && PoseGrid.Items.Count == names.Length
                && project.Transit.Select(pose => pose.Name).SequenceEqual(sharedTransit.Select(pose => pose.Name))
                && project.Dropoff.Select(pose => pose.Name).SequenceEqual(sharedDropoff.Select(pose => pose.Name))
                && project.Locations[1].Id == other.Id && project.Locations[1].OwnDropoff is null,
                "save/reopen must preserve shared lists and unrelated location");
            Require(CombinedSteps(reopened).Select(step => step.Pose.Name).SequenceEqual(names)
                && reopened.Pickup.Count == 2 && reopened.Transit.Count == 1 && reopened.OwnDropoff?.Count == 2,
                "saved boundaries and order");
            var editWindow = new MainWindow(layoutCheck: true, testPaths: paths);
            try
            {
                await editWindow.LoadProjectAsync(path, openAsCopy: false);
                var pickup = editWindow.SelectedGear!.Pickup[0];
                editWindow.CheckPoseRowSelection(pickup, savedSequence: true);
                Require(editWindow.EditPoseButton.IsEnabled && ReferenceEquals(editWindow.SelectedPoseRow?.Pose, pickup),
                "the selected saved-sequence row must allow editing its name and timing");
                Require(editWindow.DeletePoseButton.IsEnabled && !editWindow.MoveUpButton.IsEnabled
                    && editWindow.MoveDownButton.IsEnabled
                    && ReferenceEquals(editWindow.SelectedPoseList, editWindow.SelectedGear.Pickup),
                    "the saved first pickup allows deletion and reordering inside its original section only");
                editWindow.CheckPoseRowSelection(editWindow.SelectedGear.Pickup[^1], savedSequence: true);
                Require(editWindow.MoveUpButton.IsEnabled && !editWindow.MoveDownButton.IsEnabled,
                    "the last pickup cannot move across the transit boundary");
                editWindow.CheckPoseRowSelection(pickup, savedSequence: true);
                editWindow.ApplyPoseEdit(pickup, new Dialogs.PoseEdit("집기 접근", 200, 25));
                Require(ReferenceEquals(editWindow.SelectedPoseRow?.Pose, pickup) && editWindow.EditPoseButton.IsEnabled,
                    "editing must retain the selected row in the saved sequence");
                var pickupRow = editWindow.SelectedPoseRow!;
                var transitRow = editWindow.PoseGrid.Items.OfType<PoseRow>().Single(row => row.Transit);
                var selectionHash = pickupRow.GetHashCode();
                pickupRow.Running = true;
                try
                {
                    Require(pickupRow.GetHashCode() == selectionHash,
                        "marking the selected pose as running must not change its WPF selection key");
                }
                finally { pickupRow.Running = false; }
                Require(PosePulseAxis(pickupRow, editWindow.PoseGrid.Columns[4]) == 1
                    && PosePulseAxis(pickupRow, editWindow.PoseGrid.Columns[1]) is null
                    && PosePulseAxis(transitRow, editWindow.PoseGrid.Columns[8]) is null,
                    "pulse columns must identify the clicked motor and preserve the transit gripper");
                var limit = new JointLimit(1100, 1900, 1500, 200);
                ExpectInputError(() => Dialogs.ParsePosePulse("1901", 2, limit), "above the configured motor limit");
                ExpectInputError(() => Dialogs.ParsePosePulse("1099", 2, limit), "below the configured motor limit");
                ExpectInputError(() => Dialogs.ParsePosePulse("1485.5", 2, limit), "fractional pulses");
                var items = editWindow.PoseGrid.ItemsSource;
                string? changedColumn = null;
                pickupRow.PropertyChanged += (_, args) => changedColumn = args.PropertyName;
                editWindow.ApplyPosePulseEdit(pickupRow, 1, Dialogs.ParsePosePulse("1485", 2, limit));
                Require(ReferenceEquals(editWindow.PoseGrid.ItemsSource, items) && ReferenceEquals(editWindow.SelectedPoseRow, pickupRow)
                    && changedColumn == nameof(PoseRow.M2) && pickupRow.M2 == 1485 && editWindow.CountSent("MOVE") == 0,
                    "pulse edit must update the selected cell without replacing the grid items or sending a MOVE");
                Require(await editWindow.SaveProjectAsync(saveAs: false), "the edited saved sequence must save without another split");
            }
            finally { editWindow.Close(); }
            await LoadProjectAsync(path, openAsCopy: false);
            var edited = SelectedGear!.Pickup[0];
            targets[0][1] = 1485;
            Require(edited is { Name: "집기 접근", MoveMs: 200, WaitMs: 25 }
                && edited.PositionUs.SequenceEqual(targets[0])
                && CombinedSteps(SelectedGear!).Select(step => step.Pose.Name).SequenceEqual(
                    ["집기 접근", "M6 닫기", "중간 위치", "내려놓을 위치", "M6 열기"])
                && CountSent("MOVE") == movesBefore + names.Length,
                "edits must persist on the original pose without altering other pulses or commanding motion");
            var before = CountSent("MOVE");
            RunCombined_Click(this, new RoutedEventArgs());
            await WaitForWorkflowStateAsync(() => playback is null);
            var moves = motors.ExportLog().Split('\n').Where(line => line.Split(',', 5) is [_, "송신", _, "MOVE", _])
                .Skip(before).Select(line => line.Split("target_us=")[1].TrimEnd('\r', '"'));
            Require(moves.SequenceEqual(targets.Select(vector => string.Join('/', vector))), "replayed five saved commands in order");

            var transit = SelectedGear!.Transit[0];
            RefreshPoseList(transit);
            Require(ShowingSavedSequence && ReferenceEquals(SelectedPoseRow?.Pose, transit) && TestPoseButton.IsEnabled,
                "the selected transit row in the saved sequence must allow a single-pose trial");
            var gripBeforeTrial = motors.CapturePositionUs()[5];
            Require(gripBeforeTrial != transit.PositionUs[5], "the transit test must distinguish current M6 from recorded M6");
            before = CountSent("MOVE");
            TestPose_Click(this, new RoutedEventArgs());
            await WaitForWorkflowStateAsync(() => playback is null);
            var expectedTransit = transit.PositionUs[..5].Append(gripBeforeTrial);
            Require(CountSent("MOVE") == before + 1 && motors.CapturePositionUs().SequenceEqual(expectedTransit),
                "the saved-sequence single-pose trial must move only to the selected transit pose and retain M6");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    private void CheckPoseRowSelection(TaughtPose expected, bool savedSequence = false)
    {
        var size = new Size(1200, 700);
        WorkspaceRoot.Measure(size);
        WorkspaceRoot.Arrange(new Rect(size));
        var targetRow = PoseGrid.Items.OfType<PoseRow>().Single(item => ReferenceEquals(item.Pose, expected));
        PoseGrid.ScrollIntoView(targetRow, PoseGrid.Columns[1]);
        WorkspaceRoot.UpdateLayout();

        var row = (DataGridRow)PoseGrid.ItemContainerGenerator.ContainerFromItem(targetRow);
        var name = (TextBlock)PoseGrid.Columns[1].GetCellContent(row);
        var cell = VisualTreeHelper.GetParent(name);
        while (cell is not DataGridCell)
            cell = VisualTreeHelper.GetParent(cell);
        var poseCell = (DataGridCell)cell;
        var point = poseCell.TranslatePoint(new Point(poseCell.ActualWidth - 3, poseCell.ActualHeight / 2), PoseGrid);
        var hit = VisualTreeHelper.HitTest(PoseGrid, point)?.VisualHit;
        while (hit is not null && hit is not DataGridCell)
            hit = VisualTreeHelper.GetParent(hit);

        Require(ReferenceEquals(hit, poseCell), $"blank padding in an unselected pose cell must receive the click ({hit?.GetType().Name ?? "no hit"})");
        poseCell.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.MouseDownEvent });
        Require(ReferenceEquals(savedSequence ? SelectedPoseRow?.Pose : SelectedPose, expected),
            "clicking an earlier pose must select it for editing");
    }

    private async Task CheckConnectionModesAsync()
    {
        HoldModeButton.IsChecked = true;
        var focusJog = await StartWorkflowKeyboardJogAsync();
        Window_Deactivated(this, EventArgs.Empty);
        await focusJog.WaitAsync(TimeSpan.FromSeconds(2));
        Require(heldJog is null && motors.Snapshot.CanJog, "window deactivation must end the jog normally");
        var jogStarts = CountSent("JSTART");
        _ = ObserveJogInput(new(Up: true), true, false);
        PressKeyboardJog(1, true, new(Up: true));
        Require(CountSent("JSTART") == jogStarts, "reactivation with a held key cannot restart the jog");

        var jog = await StartWorkflowKeyboardJogAsync();
        Require(!ConnectionModeBox.IsEnabled, "active jog must lock the mode");
        await DisconnectDeviceAsync();
        await jog.WaitAsync(TimeSpan.FromSeconds(2));
        Require(ConnectionModeBox.IsEnabled && heldJog is null, "disconnect ends the jog before mode switching");
        await using var fixture = await SimulationHost.StartAsync(AppContext.BaseDirectory);
        ConnectionModeBox.SelectedIndex = 0;
        var motion = MotionSettings.Default;
        motion.Limits[0] = motion.Limits[0] with { InitialUs = 1517 };
        settings = new StationSettings { Host = "127.0.0.1", ControlPort = fixture.ControlPort,
            CameraPort = fixture.CameraPort, Motion = motion };
        token = "-";
        var startsBeforeConnect = CountSent("JSTART");
        connectionWork = ConnectDeviceAsync();
        await connectionWork;
        Require(LinkStateText.Text == "실제 장비 연결됨" && Equals(LinkStateText.Foreground, Brush("Teal"))
            && HardwareStateText.Text.Contains("Arduino 응답") && CameraTitle.Text == "카메라",
            "hardware-mode UI must use separate relay, Arduino and camera states (loopback fixture)");
        Require(motors.Snapshot is { Mode: MotorMode.Halted, PositionUs: null, CanRecover: true }
            && !RecordButton.IsEnabled && heldJog is null && CountSent("JSTART") == startsBeforeConnect,
            "switching after an interrupted jog must preserve the stop requirement with outputs off");
        await RecoverMotionAsync();
        Require(motors.Snapshot is { Mode: MotorMode.Off, PositionUs: null } && CountSent("JSTART") == startsBeforeConnect,
            "clearing stop in the new mode must leave outputs off and not resume the old jog");
        await ManualMoveAsync(motors.InitializeAsync, "초기 자세");
        Require(motors.CapturePositionUs()[0] == 1517, "initialize must use configured per-axis pulses");
        var savedSettings = Path.Combine(paths.Directory, "settings.json");
        try
        {
            settings.Motors[0] = new MotorDescription("베이스", "오른쪽", "왼쪽");
            StationSettings.Write(paths, settings);
            var loaded = StationSettings.Read(savedSettings);
            Require(loaded.Motors[0] == settings.Motors[0] && loaded.Motion.Limits[0].InitialUs == 1517,
                "motor aliases, notes and initial pulses must survive a settings round trip");
        }
        finally { File.Delete(savedSettings); }
        await motors.DisconnectAsync();
        UpdateScreen();
        Require(LinkStateText.Text != "실제 장비 연결됨" && !RecordButton.IsEnabled,
            "camera feed alone cannot mark hardware connected or permit recording");
        await DisconnectDeviceAsync();
    }

    private async Task<Task> StartWorkflowKeyboardJogAsync(int direction = 1)
    {
        var pressed = direction > 0 ? new JogButtons(Up: true) : new JogButtons(Down: true);
        var starts = CountSent("JSTART");
        var moves = CountSent("MOVE");
        var expiredPresses = 0;
        var largestGapMs = 0L;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                _ = ObserveJogInput(default, true, false);
                var lastObservation = Environment.TickCount64;
                PressKeyboardJog(direction, false, pressed);
                Require(jogInput.KeyboardPending, "a fresh workflow press must arm the keyboard hold");
                while (jogInput.KeyboardPending)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var observedAt = Environment.TickCount64;
                    var gapMs = observedAt - lastObservation;
                    largestGapMs = Math.Max(largestGapMs, gapMs);
                    var jog = ObserveJogInput(pressed, true, false);
                    if (heldJog is { Ending: false })
                        return jog;
                    if (!jogInput.KeyboardPending)
                    {
                        // Task.Delay is not a physical input lease. A scheduling stall must
                        // cancel the old press; only a sampled neutral and a new press may retry.
                        Require(gapMs >= 100 && jogInput.NeedsRelease && heldJog is null
                            && CountSent("JSTART") == starts && CountSent("MOVE") == moves,
                            $"keyboard hold ended without starting or expiring (observation gap {gapMs}ms)");
                        expiredPresses++;
                        break;
                    }
                    lastObservation = observedAt;
                    await Task.Delay(25, timeout.Token);
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            EndHeldJog(sendEnd: true);
            throw new TimeoutException($"Workflow keyboard observations could not start a fresh hold within 2s "
                + $"({expiredPresses} expired presses, largest observation gap {largestGapMs}ms).");
        }
    }

    private async Task CheckHeldJogAsync(List<string> results)
    {
        HoldModeButton.IsChecked = true;
        var configured = MotionSettings.Default;
        configured.Limits[2] = configured.Limits[2] with { MaxUs = 1560, MaxUsPerSecond = 60 };
        await motors.UpdateSettingsAsync(configured);
        activeMotion = configured;
        var starts = CountSent("JSTART");
        SelectJoint(2);
        Require(joints[2].Selected && CountSent("JSTART") == starts, "axis selection never starts motion");
        await CheckKeyboardTapAsync();
        var moves = CountSent("MOVE");
        var ends = CountSent("JEND");

        _ = ObserveJogInput(default, true, false);
        var pressed = new JogButtons(Up: true);
        PressKeyboardJog(1, false, pressed);
        Task run = Task.CompletedTask;
        var first = Environment.TickCount64;
        int? duringUs = null;
        while (Environment.TickCount64 - first < 900)
        {
            var observation = ObserveJogInput(pressed, true, false);
            if (!observation.IsCompleted)
                run = observation;
            if (Environment.TickCount64 - first >= 600)
                duringUs ??= motors.Snapshot.PositionUs?[2];
            await Task.Delay(25);
        }
        var releasedAt = Environment.TickCount64;
        var releasedAtUtc = DateTimeOffset.UtcNow;
        await ReleaseKeyboardJogAsync(1, default, eligible: true);
        await run.WaitAsync(TimeSpan.FromSeconds(2));
        var releaseConfirmedMs = Environment.TickCount64 - releasedAt;
        var after = motors.CapturePositionUs();
        Require(duringUs is > 1500 && after[2] > duringUs && after[2] < 1560
            && after.Where((_, axis) => axis != 2).SequenceEqual(new[] { 1536, 1500, 1500, 1500, 1500 })
            && CountSent("MOVE") == moves && CountSent("JSTART") == starts + 1 && CountSent("JEND") == ends + 1,
            "sustained hold must keep moving only the selected joint with a single start and end");
        var pingsAfterRelease = CountSent("PING");
        await WaitForWorkflowStateAsync(() => CountSent("PING") >= pingsAfterRelease + 2 && motors.Snapshot.CanRecord);
        Require(motors.CapturePositionUs().SequenceEqual(after) && CountSent("JSTART") == starts + 1,
            "later state replies must keep the release position without starting another jog");
        Require(motors.ExportLog().Contains("axis=3,direction=+,speed_us_per_s=20", StringComparison.Ordinal),
            "the default hold must request the slow speed");
        var log = motors.ExportLog().Split('\n');
        var sentAtRelease = log.Last(line => line.Split(',', 5) is [_, "송신", _, "JEND", _]);
        var firmwareReply = log.Last(line => line.TrimEnd().Split(',', 5) is [_, "수신", _, "DONE", "\"RELEASED\""]);
        var releaseSentMs = (DateTimeOffset.Parse(sentAtRelease.Split(',')[0]) - releasedAtUtc).TotalMilliseconds;
        var releaseReplyMs = (DateTimeOffset.Parse(firmwareReply.Split(',')[0]) - releasedAtUtc).TotalMilliseconds;
        results.Add($"PASS each arrow tap changes 1us; sustained hold at 20us/s moved M3 from 1500 through {duringUs} to {after[2]}us with one JSTART and held the release output; release-to-JEND {releaseSentMs:0.0}ms, release-to-firmware-reply {releaseReplyMs:0.0}ms, release-to-fresh-idle {releaseConfirmedMs}ms");

        FastSpeedButton.IsChecked = true;
        _ = ObserveJogInput(default, true, false);
        PressKeyboardJog(1, false, pressed);
        Task limitRun = Task.CompletedTask;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            while (jogInput.KeyboardPending || heldJog is not null)
            {
                var observation = ObserveJogInput(pressed, true, false);
                if (!observation.IsCompleted)
                    limitRun = observation;
                await Task.Delay(25, timeout.Token);
            }
        }
        await limitRun;
        Require(motors.CapturePositionUs()[2] == 1560 && FeedbackText.Text.Contains("제한", StringComparison.Ordinal)
            && jogInput.NeedsRelease, "limit must stop at the exact pulse and require a new press");
        Require(motors.ExportLog().Contains("axis=3,direction=+,speed_us_per_s=60", StringComparison.Ordinal),
            "fast speed must be clamped to the joint limit");
        results.Add("PASS fast hold respects the axis speed cap, reaches the exact pulse limit and displays a limit message");

        SelectJoint(1);
        var stoppedJog = await StartWorkflowKeyboardJogAsync(-1);
        await StopMotionAsync();
        await stoppedJog.WaitAsync(TimeSpan.FromSeconds(1));
        Require(motors.Snapshot is { Mode: MotorMode.Halted, CanRecover: true }, "STOP must interrupt an active or pending jog");
        await RecoverMotionAsync();
        HoldModeButton.IsChecked = false;
        StepModeButton.IsChecked = true;
        results.Add("PASS emergency STOP interrupts a pending held input and explicit recovery restores idle");
    }

    private async Task CheckKeyboardTapAsync()
    {
        var initial = motors.CapturePositionUs();
        var starts = CountSent("JSTART");
        var moves = CountSent("MOVE");
        var up = new JogButtons(Up: true);
        _ = ObserveJogInput(default, true, false);
        PressKeyboardJog(1, false, up);
        var pressedAt = Environment.TickCount64;
        while (Environment.TickCount64 - pressedAt < 150)
        {
            _ = ObserveJogInput(up, true, false);
            PressKeyboardJog(1, true, up);
            await Task.Delay(20);
        }
        Require(CountSent("MOVE") == moves && CountSent("JSTART") == starts,
            "a short press must wait for key-up before moving");
        await ReleaseKeyboardJogAsync(1, default, eligible: true);
        var output = motors.CapturePositionUs();
        Require(output[selectedJoint] == initial[selectedJoint] + 1
            && output.Where((_, axis) => axis != selectedJoint).SequenceEqual(initial.Where((_, axis) => axis != selectedJoint)),
            $"one short Up press should add 1us but added {output[selectedJoint] - initial[selectedJoint]}us");
        _ = ObserveJogInput(default, true, false);
        PressKeyboardJog(-1, false, default);
        await ReleaseKeyboardJogAsync(-1, default, eligible: true);
        Require(motors.CapturePositionUs().SequenceEqual(initial) && CountSent("MOVE") == moves + 2 && CountSent("JSTART") == starts,
            "a quick Down must subtract 1us with one MOVE even if physical release precedes event processing");
    }

    private static void CheckLegacySettings()
    {
        var oldJoint = """{"Min":0,"Max":1800}""";
        var limits = string.Join(',', Enumerable.Repeat(oldJoint, 6));
        var text = $$$"""
            {"Host":"relay.local","ControlPort":9050,"CameraPort":9051,"Motion":{"Speed":36,
            "Limits":[{{{limits}}}],"JogMs":510,"InitMs":1300},"Vision":{}}
            """;
        var previous = StationSettings.Parse(text);
        Require(previous.Host == "relay.local" && previous.ControlPort == 9050 && previous.CameraPort == 9051
            && previous.Motion.StepMs == 510 && previous.Motion.InitMs == 1300
            && previous.Motion.Limits.All(limit => limit == new JointLimit(1000, 2000, 1500, 200))
            && !previous.NeedsInitialReview, "existing valid legacy limits and timings must survive");
        var review = StationSettings.Parse(text.Replace(oldJoint, """{"Min":1200,"Max":1800}""", StringComparison.Ordinal));
        Require(review.NeedsInitialReview && review.Motion.Limits.All(limit => limit.InitialUs == 1500),
            "a range excluding the verified default must preserve the default until explicitly corrected");
        ExpectInputError(() => review.Validate(), "legacy initial pulse outside the active limit");
    }

    private async Task WaitForWorkflowStateAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition())
        {
            UpdateScreen();
            await Task.Delay(30, timeout.Token);
        }
        UpdateScreen();
    }

    private int CountSent(string command) => motors.ExportLog().Split('\n').Count(line =>
        line.Split(',', 5) is [_, "송신", _, var kind, _] && kind == command);

    private static void ExpectInputError(Action action, string label)
    {
        try { action(); }
        catch (TeachingException) { return; }
        throw new InvalidOperationException($"Accepted invalid input: {label}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
