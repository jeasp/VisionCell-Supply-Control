using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow : Window
{
    private readonly MotorSession motors = new();
    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly MotorRow[] joints = Enumerable.Range(1, 6).Select(number => new MotorRow(number)).ToArray();
    private readonly AppPaths paths;
    private readonly bool layoutCheck;
    private readonly bool preferSimulation;
    private StationSettings settings = new();
    private MotionSettings activeMotion = MotionSettings.Default;
    private string token = "";
    private SimulationHost? simulator;
    private CancellationTokenSource? connectionCancellation;
    private CancellationTokenSource? playback;
    private Task connectionWork = Task.CompletedTask;
    private Task disconnectWork = Task.CompletedTask;
    private bool connecting;
    private bool disconnecting;
    private bool manualMove;
    private bool stopping;
    private bool closing;
    private bool allowClose;
    private bool ready;
    private bool fileBusy;
    private string? playbackMessage;
    private string? disconnectWarning;

    public MainWindow() : this(false) { }

    internal void SelectSimulationMode() => ConnectionModeBox.SelectedIndex = 1;

    internal MainWindow(bool layoutCheck, AppPaths? testPaths = null, bool preferSimulation = false)
    {
        this.layoutCheck = layoutCheck;
        this.preferSimulation = preferSimulation;
        paths = layoutCheck ? testPaths ?? AppPaths.LayoutCheck : AppPaths.ForCurrentUser();
        InitializeComponent();
        MonitorPage.GearClicked += SelectPriorityGear;
        MonitorPage.CancelPriorityRequested += CancelPriority;
        MonitorPage.SingleRequested += async (_, _) => { if (MonitoringSupply && batchRun is null) await StartSupplyAsync(false); };
        MonitorPage.ContinuousRequested += MonitorContinuousRequested;
        MonitorPage.BackRequested += (_, _) => WorkspaceTabs.SelectedIndex = 0;
        MonitorPage.StopRequested += Stop_Click;
        MonitorPage.RecoverRequested += Recover_Click;
        MonitorPage.ResumeRequested += ResumeSupply_Click;
        MotorRows.ItemsSource = joints;
        statusTimer.Tick += (_, _) => UpdateScreen();
        jogTimer.Tick += (_, _) => { PollJogInput(); ObserveCylinderBack(); };
        ready = true;
        RefreshProject();
        UpdateScreen();
    }

    private bool SimulationSelected => ConnectionModeBox.SelectedIndex == 1;
    private bool HasConnection => cameraFeed is not null || connecting || disconnecting
        || motors.Snapshot.Mode is not (MotorMode.Offline or MotorMode.Fault);
    private bool MotionLocked(MotorSnapshot state) => connecting || disconnecting || manualMove || stopping || manualCylinderRun is not null
        || playback is not null || heldJog is not null || jogInput.KeyboardPending || cylinderBackPress is not null
        || state.Mode is MotorMode.Moving or MotorMode.Jogging or MotorMode.Waiting or MotorMode.Stopping;
    private bool CanEditProject(MotorSnapshot state, bool allowBatch = false) =>
        !closing && !fileBusy && !MotionLocked(state) && (batchRun is null || allowBatch);

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (layoutCheck)
            return;
        LoadStationSettings();
        UpdateMotorDescriptions();
        recoveryTimer.Tick += RecoveryTimer_Tick;
        statusTimer.Start();
        StartJogInput();
        if (RecoveryCandidates().Length > 0)
            Feedback("자동 복구 파일이 있습니다. 파일 메뉴에서 열 수 있습니다.");
        UpdateScreen();
    }

    private void LoadStationSettings()
    {
        token = "";
        try
        {
            settings = StationSettings.Read(paths.Settings);
            token = RememberedConnection.Read(paths, settings);
            if (settings.NeedsInitialReview)
                Feedback("이전 제한에 맞는 초기 펄스를 연결 설정에서 확인하세요.", warning: true);
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
        if (preferSimulation)
            ConnectionModeBox.SelectedIndex = token.Length == 0 ? 1 : 0;
    }

    private void UpdateScreen()
    {
        if (!ready)
            return;
        UpdateCamera();
        var state = motors.Snapshot;
        var link = motors.ConnectionStatus;
        var connected = link.Relay && link.Arduino && link.Configured && state.Fresh && !disconnecting;
        var connectionStatus = disconnecting ? "연결 해제 중" : state.Mode == MotorMode.Fault ? "모터 연결 오류"
            : connecting ? "연결 중"
            : connected ? (SimulationSelected ? "시뮬레이터 연결됨" : "실제 장비 연결됨")
            : HasConnection ? "모터 응답 확인 중"
            : "연결 안 됨";
        LinkStateText.Text = connectionStatus;
        LinkStateText.Foreground = Brush(state.Mode == MotorMode.Fault ? "Red"
            : connected ? SimulationSelected ? "SimInk" : "Teal" : "MutedInk");
        LinkBadge.Background = Brush(connected ? SimulationSelected ? "SimFill" : "Selected" : "Subtle");
        HardwareStateText.Visibility = SimulationSelected ? Visibility.Collapsed : Visibility.Visible;
        var piState = link.Relay ? "연결" : link.Failure is "SERIAL" or "AUTH" or "BUSY" or "VERSION" ? "응답 확인" : "미확인";
        var arduinoState = link.Arduino && state.Fresh ? "응답" : link.Failure == "SERIAL" ? "USB 오류" : "미확인";
        HardwareStateText.Text = $"Pi {piState} · Arduino {arduinoState}";
        HardwareStateText.ToolTip = state.Mode == MotorMode.Fault ? state.Message : HardwareStateText.Text;

        ConnectButton.Visibility = !HasConnection || state.Mode == MotorMode.Fault
            ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Content = state.Mode == MotorMode.Fault ? "재연결" : "연결";
        ConnectButton.IsEnabled = !closing && !connecting && !disconnecting && !fileBusy;
        DisconnectButton.Visibility = HasConnection ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.IsEnabled = !closing && !disconnecting;
        ConnectionModeBox.IsEnabled = !closing && !HasConnection && !fileBusy;

        var canEdit = CanEditProject(state);
        CylinderBackButton.IsEnabled = cylinderBackPress is { IsCancellationRequested: false } || CanRetractCylinder(state);
        UpdateSupplyPanel(state, canEdit);
        var idle = canEdit && state.CanMove;
        var canTeach = canEdit && !AutoMatchEnabled;
        SettingsButton.IsEnabled = canEdit;
        HelpButton.IsEnabled = canEdit;
        LogButton.IsEnabled = canEdit;
        FileMenu.IsEnabled = canEdit;
        JogModeSelector.IsEnabled = !closing && (!MotionLocked(state)
            || (heldJog is not null || jogInput.KeyboardPending) && !stopping && !disconnecting);
        StepSelector.IsEnabled = !closing && !MotionLocked(state);
        SpeedSelector.IsEnabled = JogModeSelector.IsEnabled;
        InitButton.IsEnabled = canEdit && state.CanInitialize;
        InitButton.ToolTip = !InitButton.IsEnabled ? MotionUnavailableReason(state)
            : state.Mode == MotorMode.Off ? "M2~M6에 초기 펄스를 먼저 보내고 초기 자세 이동 시간 뒤 M1을 켭니다."
            : "M2~M6을 함께 초기 자세로 돌린 뒤 M1을 이동합니다.";
        var gripperLimit = activeMotion.Limits[5];
        foreach (var (button, target, action) in new[]
        {
            (GripperOpenButton, settings.Gripper.OpenUs, "열기"),
            (GripperCloseButton, settings.Gripper.CloseUs, "닫기"),
        })
        {
            var inRange = target >= gripperLimit.MinUs && target <= gripperLimit.MaxUs;
            button.IsEnabled = idle && inRange;
            button.ToolTip = !inRange ? $"집게 {action} {target}µs가 M6 허용 범위 밖입니다. 연결 설정의 집게 탭에서 수정하세요."
                : !idle ? MotionUnavailableReason(state)
                : $"M6을 {target}µs로 이동합니다. 연결 설정의 집게 탭에서 값을 바꿀 수 있습니다.";
        }
        StopButton.IsEnabled = !closing && !stopping && (state.CanStop || batchRun is not null);
        if (MonitoringSupply)
            RefreshSupplyMonitor(state);
        RecoverButton.Visibility = state.Mode == MotorMode.Halted ? Visibility.Visible : Visibility.Collapsed;
        RecoverButton.IsEnabled = (canEdit || supplyHold?.HeldPulses is not null && !manualMove) && state.CanRecover;
        for (var index = 0; index < joints.Length; index++)
        {
            var pulse = state.PositionUs is { Length: 6 } ? state.PositionUs[index].ToString(CultureInfo.InvariantCulture) : "—";
            var captureOwner = heldJog is { Ending: false, Button: not null } hold && hold.Axis == index;
            joints[index].Set(pulse, state.PositionUs is not null && !state.Fresh, canEdit && state.CanJog || captureOwner,
                index == selectedJoint);
        }

        var selected = joints[selectedJoint];
        var jogState = heldJog is { } active ? joints[active.Axis] : selected;
        var jogDirection = heldJog?.Direction > 0 ? "증가 중 ↑" : "감소 중 ↓";
        var limitReached = state is { CanJog: true, PositionUs.Length: 6 } &&
            (state.PositionUs[selectedJoint] == activeMotion.Limits[selectedJoint].MaxUs ||
                state.PositionUs[selectedJoint] == activeMotion.Limits[selectedJoint].MinUs);
        MotorHintText.Text = state.Mode switch
        {
            MotorMode.Halted => "정지 상태 · 정지 해제 후 조작",
            MotorMode.Off => "첫 출력 시 실제 자세는 알 수 없습니다.",
            MotorMode.Fault or MotorMode.Offline => $"M{selectedJoint + 1} 선택 · 연결 끊김",
            _ when heldJog is { Ending: true } => $"M{jogState.Index + 1} · 정지 응답 대기",
            MotorMode.Jogging when heldJog is not null => $"M{jogState.Index + 1} {jogDirection} · {jogState.Pulse} µs",
            _ when heldJog is not null => $"M{jogState.Index + 1} · 조그 시작 확인 중",
            _ when jogInput.KeyboardPending => $"M{selectedJoint + 1} · 방향키 입력 중",
            _ when MotionLocked(state) => "처리 중에는 추가 이동 입력을 받지 않습니다.",
            _ when state.PositionUs is not null && !state.Fresh => "이전 펄스 · 연결 상태를 확인하세요.",
            _ when limitReached => $"M{selectedJoint + 1} {(state.PositionUs![selectedJoint] == activeMotion.Limits[selectedJoint].MaxUs ? "최대" : "최소")} 제한 도달 · {selected.Pulse} µs",
            _ when HoldModeSelected && state.CanJog => $"M{selectedJoint + 1} 선택 · 대기 · 짧게 1µs",
            _ when state.CanJog => $"M{selectedJoint + 1} 선택 · 대기 · ↑/↓ 한 단계",
            _ => "장비에 명령한 펄스 폭입니다.",
        };
        MotorStateText.Text = playbackMessage ?? state.Message;
        MotorStateText.Foreground = Brush(state.Mode is MotorMode.Fault or MotorMode.Halted ? "Red" : "Ink");
        MotorStateText.ToolTip = MotorStateText.Text;

        AutoMatchBox.IsEnabled = canEdit;
        ListModePanel.IsEnabled = canTeach;
        GearSelector.IsEnabled = canTeach && project.Locations.Count > 0;
        EditGearButton.IsEnabled = canTeach && SelectedGear is not null;
        AddGearButton.Content = InterpolationMode ? "보간 자세로 새 위치 만들기" : "위치 추가";
        AddGearButton.IsEnabled = InterpolationMode ? canEdit && CanCreateInterpolationDraft
            : canTeach && CameraSelectionIsUsable && project.Locations.Count < 1000;
        AddGearButton.ToolTip = !InterpolationMode ? "선택한 원본 좌표를 새 집기 위치로 기록합니다."
            : interpolatedPlan?.IsExact == true ? "이 좌표는 이미 저장돼 있습니다. 수동 티칭에서 기존 위치를 편집하세요."
            : AddGearButton.IsEnabled ? "검출 좌표와 보간 자세를 새 위치의 수정 가능한 순서 기록으로 가져옵니다."
            : "새 위치의 보간 미리보기와 최신 영상이 필요합니다. 위치와 초안 자세는 최대 1000개입니다.";
        PoseGrid.IsEnabled = canTeach;
        var list = CurrentPoses;
        var selectedList = SelectedPoseList;
        var poseIndex = SelectedPose is { } pose ? selectedList?.IndexOf(pose) ?? -1 : -1;
        var selectedPose = poseIndex >= 0;
        var selectedRow = SelectedPoseRow;
        EditPoseButton.IsEnabled = MotorOrderButton.IsEnabled = canTeach && selectedRow is not null;
        BulkMotorOrderButton.IsEnabled = BulkPulseButton.IsEnabled = BulkTimingButton.IsEnabled =
            canTeach && (project.Locations.Count + project.Transit.Count + project.Dropoff.Count > 0);
        DeletePoseButton.IsEnabled = canTeach && selectedPose;
        SaveSequenceButton.IsEnabled = canEdit;
        OverwriteButton.IsEnabled = canTeach && state.CanRecord && selectedPose;
        MoveUpButton.IsEnabled = canTeach && selectedPose && poseIndex > 0;
        MoveDownButton.IsEnabled = canTeach && selectedPose && poseIndex < (selectedList?.Count ?? 0) - 1;
        MoveUpButton.ToolTip = MoveDownButton.ToolTip = selectedRow is null ? "순서를 바꿀 자세를 선택하세요."
            : $"{selectedRow.Section} 안에서 순서를 바꿉니다. 집기·경유·내려놓기 경계는 넘지 않습니다.";
        DeletePoseButton.ToolTip = selectedRow is null ? "삭제할 자세를 선택하세요." : $"{selectedRow.Section} · ‘{selectedRow.Pose.Name}’ 삭제";
        var recording = SharedView ? list : RecordPoses;
        RecordButton.IsEnabled = canTeach && state.CanRecord && recording is { Count: < 1000 };
        RecordSharedButton.Visibility = SharedView ? Visibility.Visible : Visibility.Collapsed;
        RecordSharedButton.IsEnabled = SharedView && canTeach && state.CanRecord && list is { Count: < 1000 };
        PoseNameBox.IsEnabled = canTeach && (recording is not null || SharedView);
        TestPoseButton.IsEnabled = idle && !AutoMatchEnabled && selectedRow is not null;
        RunListButton.IsEnabled = idle && !AutoMatchEnabled && list is { Count: > 0 };
        var completeRoute = SelectedGear is { Pickup.Count: > 0, Draft.Count: 0 } routeGear && project.DropoffFor(routeGear).Count > 0
            && project.TransitFor(routeGear).Count > 0;
        RunCombinedButton.Content = InterpolationMode ? "보간 시험" : "전체 시험";
        RunCombinedButton.IsEnabled = idle && (InterpolationMode ? CanReviewInterpolation : !AutoMatchEnabled && completeRoute);
        var blocked = MotionUnavailableReason(state);
        RecordButton.ToolTip = RecordButton.IsEnabled
            ? SharedView ? $"{CurrentListName}에 현재 명령 펄스 6개를 추가합니다." : "선택 위치의 순서 기록에 현재 명령 펄스 6개를 추가합니다."
            : recording is null ? NoPickupLocation : recording.Count >= 1000 ? "기록이 1000개에 도달했습니다." : blocked;
        OverwriteButton.ToolTip = OverwriteButton.IsEnabled ? $"{selectedRow!.Section} · ‘{SelectedPose!.Name}’의 펄스를 덮어씁니다."
            : selectedPose ? blocked : "덮어쓸 자세를 선택하세요.";
        TestPoseButton.ToolTip = selectedRow is null ? "시험할 자세를 선택하세요." : !idle ? blocked
            : selectedRow.Transit ? "시험 시작 시 확인한 현재 M6 명령값을 유지합니다." : "선택한 자세를 시험합니다.";
        RunListButton.ToolTip = list is not { Count: > 0 } ? "이 목록에 자세를 기록하세요." : !idle ? blocked
            : TransitSelected ? "시험 시작 시 확인한 현재 M6 명령값을 유지합니다." : "현재 목록을 순서대로 시험합니다.";
        RunCombinedButton.ToolTip = !idle ? blocked : SelectedGear is { Draft.Count: > 0 } ? "기록한 순서를 먼저 저장하세요."
            : !RunCombinedButton.IsEnabled ? "선택 위치의 집기, 경유, 내려놓기를 기록하세요." : "집기 → 경유 → 내려놓기 순서로 시험합니다.";
        if (AutoMatchEnabled)
            TestPoseButton.ToolTip = RunListButton.ToolTip = RunCombinedButton.ToolTip = "자세 시험은 수동 모드에서 사용할 수 있습니다.";
        if (InterpolationMode)
            RunCombinedButton.ToolTip = RunCombinedButton.IsEnabled ? "계산된 자세를 확인하고 최신 영상에서 기어 위치를 재확인해 시험합니다."
                : "유효한 기어 보간 결과와 최신 모터 상태가 필요합니다.";
        if (!layoutCheck)
            RecoveryMenuItem.IsEnabled = RecoveryCandidates().Length > 0;
    }

    private string MotionUnavailableReason(MotorSnapshot state) =>
        MotionLocked(state) ? "동작과 최신 상태 확인이 끝날 때까지 기다리세요."
        : state.Mode == MotorMode.Halted ? "출력을 확인한 뒤 정지 해제를 누르세요."
        : state.Mode == MotorMode.Off ? "초기 자세로 출력을 활성화하세요."
        : "최신 장비 명령 상태가 필요합니다.";

    private void ConnectionMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ready)
        {
            Feedback(SimulationSelected ? "시뮬레이션은 실제 장비 없이 실행됩니다." : "실제 장비 연결 정보를 설정하세요.");
            UpdateScreen();
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (connecting || disconnecting || closing)
            return;
        if (!SimulationSelected && !StationSettings.ValidToken(token))
        {
            Feedback("연결 설정에서 Pi의 연결 토큰을 입력하세요.", warning: true);
            return;
        }
        if (!SimulationSelected && settings.NeedsInitialReview)
        {
            Feedback("연결 설정에서 모터별 초기 펄스를 제한 안으로 지정하세요.", warning: true);
            return;
        }
        if (HasConnection && motors.Snapshot.Mode == MotorMode.Fault)
        {
            disconnectWork = DisconnectDeviceAsync();
            await disconnectWork;
        }
        if (HasConnection || closing)
            return;
        connectionWork = ConnectDeviceAsync();
        await connectionWork;
    }

    private async Task ConnectDeviceAsync()
    {
        using var cancellation = new CancellationTokenSource();
        connectionCancellation = cancellation;
        connecting = true;
        disconnectWarning = null;
        Feedback(SimulationSelected ? "로컬 시뮬레이션을 시작합니다." : "Pi와 Mega에 연결합니다.");
        UpdateScreen();
        try
        {
            var motion = settings.NeedsInitialReview && SimulationSelected ? MotionSettings.Default : settings.Motion;
            var host = settings.Host;
            var controlPort = settings.ControlPort;
            var cameraPort = settings.CameraPort;
            var connectionToken = token;
            if (SimulationSelected)
            {
                simulator ??= await SimulationHost.StartAsync(AppContext.BaseDirectory, cancellation.Token);
                host = "127.0.0.1";
                controlPort = simulator.ControlPort;
                cameraPort = simulator.CameraPort;
                connectionToken = "-";
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (cameraFeed is null)
                StartCamera(host, cameraPort, connectionToken);
            activeMotion = motion;
            await motors.ConnectAsync(host, controlPort, connectionToken, activeMotion, cancellation.Token);
            if (!cancellation.IsCancellationRequested)
            {
                Feedback(SimulationSelected ? "시뮬레이션 연결됨" : "실제 장비 연결됨");
                if (!SimulationSelected && StationSettings.ValidToken(connectionToken))
                    RememberedConnection.Write(paths, settings, connectionToken);
            }
        }
        catch (TeachingException ex) when (!cancellation.IsCancellationRequested)
        {
            Feedback(ex.Message, warning: true);
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested && ex is OperationCanceledException or TeachingException)
        {
        }
        finally
        {
            connectionCancellation = null;
            connecting = false;
            UpdateScreen();
        }
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        disconnectWork = DisconnectDeviceAsync();
        await disconnectWork;
    }

    private async Task DisconnectDeviceAsync()
    {
        if (disconnecting)
            return;
        disconnecting = true;
        supplyResult = null;
        ReleaseCylinderBack();
        manualCylinderRun?.Cancel();
        interpolationCheck?.Cancel();
        batchRun?.Cancel();
        EndHeldJog(sendEnd: false);
        playback?.Cancel();
        connectionCancellation?.Cancel();
        UpdateScreen();
        try
        {
            // Cancel an in-progress handshake and allow its startup task to release the simulator.
            await motors.DisconnectAsync();
            await connectionWork;
            StopCamera();
            if (simulator is not null)
            {
                await simulator.DisposeAsync();
                simulator = null;
            }
            var state = motors.Snapshot;
            if (state.Mode == MotorMode.Fault)
            {
                disconnectWarning = state.Message;
                Feedback(state.Message, warning: true);
            }
            else
            {
                Feedback("모터와 카메라 연결을 해제했습니다.");
            }
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
        finally
        {
            disconnecting = false;
            UpdateScreen();
        }
    }

    private async void Initialize_Click(object sender, RoutedEventArgs e)
    {
        var state = motors.Snapshot;
        if (!CanEditProject(state) || !state.CanInitialize)
            return;
        if (state.Mode == MotorMode.Off)
        {
            await ManualMoveAsync(motors.InitializeAsync, "초기 자세 명령 출력 완료");
            return;
        }

        await PlayAsync([InitialReturnStep()], "초기 자세 복귀");
    }

    private PlaybackStep InitialReturnStep()
    {
        var moveMs = activeMotion.InitMs;
        var pose = new TaughtPose
        {
            Name = "초기 자세",
            PositionUs = activeMotion.Limits.Select(limit => limit.InitialUs).ToArray(),
            MotorGroups = [new([2, 3, 4, 5, 6], moveMs, 0), new([1], moveMs, 0)],
        };
        return new PlaybackStep(pose, "초기 자세 복귀", 1, Transit: false);
    }

    private async void GripperOpen_Click(object sender, RoutedEventArgs e) =>
        await MoveGripperAsync(settings.Gripper.OpenUs, "열기");

    private async void GripperClose_Click(object sender, RoutedEventArgs e) =>
        await MoveGripperAsync(settings.Gripper.CloseUs, "닫기");

    private async Task MoveGripperAsync(int pulse, string action)
    {
        var state = motors.Snapshot;
        if (!CanEditProject(state) || !state.CanMove)
            return;
        var limit = activeMotion.Limits[5];
        if (pulse < limit.MinUs || pulse > limit.MaxUs)
        {
            Feedback("집게 목표가 M6 허용 범위 밖입니다. 연결 설정의 집게 탭을 확인하세요.", warning: true);
            return;
        }
        await ManualMoveAsync(() =>
        {
            var target = motors.CapturePositionUs();
            target[5] = pulse;
            return motors.MoveAsync(target, activeMotion.StepMs);
        }, $"집게 {action} 명령 출력 완료 · M6 {pulse}µs");
    }

    private async void Recover_Click(object sender, RoutedEventArgs e) => await RecoverMotionAsync();

    private async Task RecoverMotionAsync()
    {
        if (!motors.Snapshot.CanRecover)
            return;
        if (supplyHold is { } hold)
        {
            if (hold.HeldPulses is null || manualMove || batchRun is not { IsCancellationRequested: false }) return;
            manualMove = true;
            try
            {
                await motors.RecoverAsync();
                Feedback("정지 해제 완료 · 이어서 공급을 누르세요.");
            }
            catch (TeachingException ex) { Feedback(ex.Message, warning: true); }
            finally { manualMove = false; UpdateScreen(); }
            return;
        }
        EndHeldJog(sendEnd: false);
        await ManualMoveAsync(async () =>
        {
            await motors.RecoverAsync();
            if (supplyResult == "정지됨") supplyResult = null;
        }, "정지 해제 완료 · 출력 상태 유지");
    }

    private async Task ManualMoveAsync(Func<Task> operation, string success)
    {
        if (!CanEditProject(motors.Snapshot))
            return;
        // Step arrows still work after the focused motion control has been disabled and re-enabled.
        if (!HoldModeSelected && MotorCard.IsKeyboardFocusWithin)
            MotorCard.Focus();
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        manualMove = true;
        UpdateScreen();
        try
        {
            await operation();
            if (!stopping && !disconnecting)
                Feedback(success);
        }
        catch (TeachingException ex)
        {
            if (ex.Code != "STOPPED" && !stopping && !disconnecting)
                Feedback(ex.Message, warning: true);
        }
        finally
        {
            manualMove = false;
            UpdateScreen();
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopOrHoldSupplyAsync();

    private async Task StopMotionAsync()
    {
        ReleaseCylinderBack();
        manualCylinderRun?.Cancel();
        interpolationCheck?.Cancel();
        batchRun?.Cancel();
        if (stopping || closing)
            return;
        var canStop = motors.Snapshot.CanStop;
        EndHeldJog(sendEnd: !canStop);
        if (!canStop)
            return;
        stopping = true;
        playbackMessage = "정지 및 후속 상태 확인 중";
        playback?.Cancel();
        UpdateScreen();
        try
        {
            await motors.StopAsync();
            Feedback("정지 확인 · 출력을 유지합니다. 조작하려면 정지 해제를 누르세요.");
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
        finally
        {
            stopping = false;
            playbackMessage = null;
            UpdateScreen();
        }
    }

    private async void TestPose_Click(object sender, RoutedEventArgs e)
    {
        if (AllowManualTrial() && SelectedPoseRow is { } row)
            await PlayAsync([new PlaybackStep(row.Pose, CurrentListName, row.Number, row.Transit)], "선택 자세 시험");
    }

    private async void RunList_Click(object sender, RoutedEventArgs e)
    {
        if (AllowManualTrial() && CurrentPoses is { Count: > 0 } poses)
            await PlayAsync(PlaybackSteps(poses, CurrentListName, TransitSelected).ToArray(), CurrentListName);
    }

    private async void RunCombined_Click(object sender, RoutedEventArgs e)
    {
        if (InterpolationMode)
        {
            await ConfirmInterpolationTrialAsync();
            return;
        }
        if (AllowManualTrial() && SelectedGear is { Pickup.Count: > 0, Draft.Count: 0 } gear && project.DropoffFor(gear).Count > 0 && project.TransitFor(gear).Count > 0)
            await PlayAsync(CombinedSteps(gear), "전체 시험");
    }

    private PlaybackStep[] CombinedSteps(GearLocation gear) =>
        [.. PlaybackSteps(gear.Pickup, $"집기 · {gear.Name}"),
         .. PlaybackSteps(project.TransitFor(gear), TransitListName(gear), transit: true),
         .. PlaybackSteps(project.DropoffFor(gear), DropoffListName(gear))];

    private sealed record PlaybackStep(TaughtPose Pose, string ListName, int Number, bool Transit, string? SupplyActivity = null);

    private static IEnumerable<PlaybackStep> PlaybackSteps(IReadOnlyList<TaughtPose> poses, string name, bool transit = false) =>
        poses.Select((pose, index) => new PlaybackStep(pose, name, index + 1, transit));

    private Task<string> PlayAsync(IReadOnlyList<PlaybackStep> steps, string name, MotorGroup? trialGroup = null) =>
        PlaySequenceAsync(steps, name, trialGroup, null);

    private async Task<string> PlaySequenceAsync(IReadOnlyList<PlaybackStep> steps, string name, MotorGroup? trialGroup,
        Func<PlaybackStep, CancellationToken, Task>? afterStep, CancellationToken externalToken = default, bool allowBatch = false)
    {
        if (allowBatch) await WaitForSupplyResumeAsync(externalToken);
        var state = motors.Snapshot;
        if (!CanEditProject(state, allowBatch) || !state.CanMove)
        {
            var reason = MotionUnavailableReason(state);
            Feedback(reason, warning: true);
            return reason;
        }
        try
        {
            ValidatePlayback(steps, motors.CapturePositionUs(), trialGroup);
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
            return ex.Message;
        }

        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost, externalToken);
        playback = cancellation;
        var cancellationToken = cancellation.Token;
        int? transitGrip = null;
        var movedM5AtMiddle = false;
        PoseRow? runningRow = null;
        UpdateScreen();
        try
        {
            foreach (var step in steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (allowBatch)
                {
                    await WaitForSupplyResumeAsync(cancellationToken);
                    if (step.SupplyActivity is { } activity) supplyActivity = activity;
                }
                var pose = step.Pose;
                var startUs = motors.CapturePositionUs();
                var skipRedundantM5 = movedM5AtMiddle && !step.Transit && trialGroup is null
                    && string.Concat(pose.Name.Where(c => !char.IsWhiteSpace(c))) == "내려놓을위치";
                movedM5AtMiddle = step.Transit && startUs[4] != pose.PositionUs[4]
                    && string.Concat(pose.Name.Where(c => !char.IsWhiteSpace(c))) == "중간위치";
                if (step.Transit) transitGrip ??= startUs[5];
                if (runningRow is not null) runningRow.Running = false;
                runningRow = PoseGrid.Items.OfType<PoseRow>().FirstOrDefault(row => ReferenceEquals(row.Pose, pose));
                if (runningRow is not null)
                {
                    runningRow.Running = true;
                    PoseGrid.ScrollIntoView(runningRow);
                }
                var label = $"{step.ListName} / {step.Number}번째 · {pose.Name}";
                var groups = trialGroup is null ? pose.MotorGroups : [trialGroup];
                if (groups.Count == 0)
                {
                    var target = (int[])pose.PositionUs.Clone();
                    if (step.Transit)
                    {
                        if (startUs[5] != transitGrip)
                            throw new TeachingException("STATE", "경유 중 M6 명령값이 변경됐습니다. 현재 출력을 확인하세요.");
                        target[5] = startUs[5];
                    }
                    await MoveAndWaitAsync(target, pose.MoveMs, pose.WaitMs, label, cancellationToken);
                    if (afterStep is not null) await afterStep(step, cancellationToken);
                    continue;
                }

                if (trialGroup is null)
                    MotorGroup.ValidateCoverage(groups, pose, step.Transit, startUs);
                for (var index = 0; index < groups.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var group = groups[index];
                    var target = motors.CapturePositionUs();
                    if (skipRedundantM5 && index == 0 && groups.Count > 1 && group.Motors is [5]
                        && group.WaitMs == 0 && target[4] == pose.PositionUs[4])
                        continue;
                    foreach (var motor in group.Motors)
                        target[motor - 1] = pose.PositionUs[motor - 1];
                    if (step.Transit && target[5] != transitGrip)
                        throw new TeachingException("STATE", "경유 중 M6 명령값이 변경됐습니다. 현재 출력을 확인하세요.");
                    var groupLabel = trialGroup is null ? $"{label} · 그룹 {index + 1}/{groups.Count}" : label;
                    await MoveAndWaitAsync(target, group.MoveMs, group.WaitMs,
                        $"{groupLabel} {MotorGroup.FormatMotors(group.Motors)}", cancellationToken);
                }
                if (afterStep is not null) await afterStep(step, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = $"{name} 완료 · 명령 출력 기준";
            Feedback(result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "시험을 중단했습니다. 연결과 현재 명령 출력을 확인하세요.";
        }
        catch (TeachingException ex)
        {
            if (ex.Code != "STOPPED" && !cancellationToken.IsCancellationRequested)
                Feedback(ex.Message, warning: true);
            return ex.Message;
        }
        finally
        {
            if (runningRow is not null) runningRow.Running = false;
            playback = null;
            if (!stopping)
                playbackMessage = null;
            UpdateScreen();
        }
    }

    private void ValidatePlayback(IReadOnlyList<PlaybackStep> steps, int[] startUs, MotorGroup? trialGroup)
    {
        foreach (var step in steps)
        {
            var pose = step.Pose;
            var groups = trialGroup is null ? pose.MotorGroups : [trialGroup];
            MotorGroup.ValidateOrder(groups, pose.Name, step.Transit);
            if (trialGroup is null)
                MotorGroup.ValidateCoverage(groups, pose, step.Transit, startUs);
            var axes = trialGroup?.Motors ?? Enumerable.Range(1, step.Transit ? 5 : 6).ToArray();
            foreach (var motor in axes)
            {
                var limit = activeMotion.Limits[motor - 1];
                if (pose.PositionUs[motor - 1] < limit.MinUs || pose.PositionUs[motor - 1] > limit.MaxUs)
                    throw new TeachingException("LIMIT", $"{step.ListName} / {step.Number}번째 ‘{pose.Name}’의 M{motor}이 펄스 제한 밖입니다.");
            }
            if (trialGroup is null)
            {
                var endUs = (int[])pose.PositionUs.Clone();
                if (step.Transit) endUs[5] = startUs[5];
                startUs = endUs;
            }
        }
    }

    private async Task MoveAndWaitAsync(int[] target, int moveMs, int waitMs, string label, CancellationToken cancellationToken)
    {
        playbackMessage = $"{label} 이동 중";
        UpdateScreen();
        while (true)
        {
            await WaitForSupplyResumeAsync(cancellationToken);
            var generation = supplyResumeGeneration;
            try { await motors.MoveAsync(target, moveMs, cancellationToken); break; }
            catch (TeachingException ex) when (ex.Code == "STOPPED" && !cancellationToken.IsCancellationRequested
                && (supplyHold is not null || generation != supplyResumeGeneration))
            {
                // Resume only this interrupted absolute target. Completed groups stay completed.
                await WaitForSupplyResumeAsync(cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (waitMs > 0)
        {
            playbackMessage = $"{label} 대기 중";
            UpdateScreen();
            await Task.Delay(waitMs, cancellationToken);
        }
        await WaitForSupplyResumeAsync(cancellationToken);
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (batchRun is not null || motors.Snapshot.CanStop || heldJog is not null || jogInput.KeyboardPending))
        {
            e.Handled = true;
            if (!e.IsRepeat)
                await StopOrHoldSupplyAsync();
        }
        else if (HandleJogKeyDown(e))
        {
            e.Handled = true;
        }
        else if (StepKeysAreEligible && e.Key is Key.Up or Key.Down)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                await MoveJointStepAsync(selectedJoint, e.Key == Key.Up ? 1 : -1);
        }
        else if (SuppressRepeatedStepKey(e.Key, e.IsRepeat, e.OriginalSource))
        {
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && CanEditProject(motors.Snapshot))
        {
            switch (e.Key)
            {
                case Key.O:
                    e.Handled = true;
                    await OpenProjectAsync(backup: false);
                    break;
                case Key.S:
                    e.Handled = true;
                    await SaveProjectAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                    break;
            }
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (layoutCheck || allowClose)
            return;
        e.Cancel = true;
        if (closing)
            return;
        ReleaseCylinderBack();
        EndHeldJog(sendEnd: false);
        if (fileBusy)
        {
            Feedback("파일 작업이 끝나면 창을 닫으세요.", warning: true);
            return;
        }

        closing = true;
        UpdateScreen();
        // Return from WPF's current Closing event before calling Close after teardown.
        await Dispatcher.Yield(DispatcherPriority.Normal);
        if (disconnecting)
            await disconnectWork;
        else if (HasConnection)
            await DisconnectDeviceAsync();
        if (disconnectWarning is { } warning)
            MessageBox.Show(this, warning, "모터 상태 확인", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!await ConfirmDiscardAsync())
        {
            closing = false;
            UpdateScreen();
            return;
        }
        recoveryTimer.Stop();
        await recoveryWrite;
        ClearOwnedRecovery();
        statusTimer.Stop();
        StopJogInput();
        await motors.DisposeAsync();
        allowClose = true;
        Close();
        Application.Current.Shutdown();
    }

    private void Feedback(string message, bool warning = false)
    {
        FeedbackText.Text = message;
        FeedbackText.ToolTip = message;
        FeedbackText.Foreground = Brush(warning ? "Red" : "MutedInk");
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    private void UpdateMotorDescriptions()
    {
        for (var axis = 0; axis < joints.Length; axis++)
            joints[axis].Describe(settings.Motors[axis]);
    }

    private sealed class MotorRow(int number) : INotifyPropertyChanged
    {
        private MotorDescription description = new();
        public int Index => number - 1;
        public string Label => description.Alias.Length > 0 ? $"M{number} · {description.Alias}"
            : number == 6 ? "M6 · 집게" : $"M{number}";
        public string SelectName => $"{Label} 선택";
        public string MinusName => $"{Label} 펄스 감소" + (description.Decrease.Length == 0 ? "" : $" · {description.Decrease}");
        public string PlusName => $"{Label} 펄스 증가" + (description.Increase.Length == 0 ? "" : $" · {description.Increase}");
        public string Pulse { get; private set; } = "—";
        public bool CanJog { get; private set; }
        public bool Selected { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Describe(MotorDescription value)
        {
            description = value;
            foreach (var name in new[] { nameof(Label), nameof(SelectName), nameof(MinusName), nameof(PlusName) })
                PropertyChanged?.Invoke(this, new(name));
        }

        public void Set(string pulse, bool stale, bool canJog, bool selected)
        {
            var label = stale ? pulse + " · 이전" : pulse;
            if (Pulse != label)
            {
                Pulse = label;
                PropertyChanged?.Invoke(this, new(nameof(Pulse)));
            }
            if (CanJog != canJog)
            {
                CanJog = canJog;
                PropertyChanged?.Invoke(this, new(nameof(CanJog)));
            }
            if (Selected != selected)
            {
                Selected = selected;
                PropertyChanged?.Invoke(this, new(nameof(Selected)));
            }
        }
    }
}
