using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private readonly DispatcherTimer recoveryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private TeachingProject project = new();
    private string? projectPath;
    private bool dirty;
    private bool refreshingProject;
    private bool ownsRecovery;
    private readonly string recoveryName = $"recovery-{Guid.NewGuid():N}.json";
    private string RecoveryPath => Path.Combine(paths.Directory, recoveryName);
    private bool editingPosePulse;
    private Task recoveryWrite = Task.CompletedTask;

    private enum PoseView { Sequence, Pickup, Transit, Dropoff, SharedDropoff, SharedTransit }
    private PoseView CurrentView => (PoseView)PoseViewBox.SelectedIndex;
    private bool SequenceSelected => CurrentView == PoseView.Sequence;
    private bool TransitSelected => CurrentView is PoseView.Transit or PoseView.SharedTransit;
    private bool SharedView => CurrentView is PoseView.SharedDropoff or PoseView.SharedTransit;
    private GearLocation? SelectedGear => GearSelector.SelectedItem as GearLocation;
    private List<TaughtPose>? CurrentPoses => CurrentView switch
    {
        PoseView.Sequence => SelectedGear?.Draft,
        PoseView.Transit => project.TransitFor(SelectedGear),
        PoseView.Dropoff => project.DropoffFor(SelectedGear),
        PoseView.SharedDropoff => project.Dropoff,
        PoseView.SharedTransit => project.Transit,
        _ => SelectedGear?.Pickup,
    };
    private List<TaughtPose>? RecordPoses => SelectedGear?.Draft;
    private string CurrentListName => CurrentView switch
    {
        PoseView.Sequence => $"순서 · {SelectedGear?.Name}",
        PoseView.Transit => TransitListName(SelectedGear),
        PoseView.Dropoff => DropoffListName(SelectedGear),
        PoseView.SharedDropoff => "공통 내려놓기",
        PoseView.SharedTransit => "중간 경유 · 공통",
        _ => $"집기 · {SelectedGear?.Name}",
    };
    private static string TransitListName(GearLocation? gear) =>
        gear is { UseOwnTransit: true } ? $"중간 경유 · {gear.Name}" : "중간 경유 · 공통";
    private static string DropoffListName(GearLocation? gear) =>
        gear is { OwnDropoff: not null } ? $"내려놓기 · {gear.Name}" : "공통 내려놓기";
    private const string NoPickupLocation = "카메라에서 중심을 선택하고 위치를 추가하세요";
    private bool ShowingSavedSequence => SequenceSelected && SelectedGear is { Draft.Count: 0 } gear
        && (gear.Pickup.Count > 0 || project.TransitFor(gear).Count > 0 || project.DropoffFor(gear).Count > 0);
    private PoseRow? SelectedPoseRow => PoseGrid.SelectedItem as PoseRow;
    private TaughtPose? SelectedPose => SelectedPoseRow?.Pose;
    private List<TaughtPose>? SelectedPoseList => SelectedPoseRow?.Source;

    private void RefreshProject(Guid? gearId = null, TaughtPose? pose = null)
    {
        teachingGuideLayout = null;
        if (AutoMatchEnabled)
            InvalidateAutomaticMatch();
        refreshingProject = true;
        try
        {
            var id = gearId ?? SelectedGear?.Id;
            GearSelector.ItemsSource = project.Locations.ToArray();
            GearSelector.SelectedItem = AutoMatchEnabled ? null : project.Locations.Find(gear => gear.Id == id);
            if (!AutoMatchEnabled && GearSelector.SelectedIndex == -1 && project.Locations.Count > 0)
                GearSelector.SelectedIndex = 0;
            RefreshPoseList(pose);
        }
        finally
        {
            refreshingProject = false;
        }
        UpdateProjectTitle();
        UpdateCameraSelectionLabel();
        UpdateScreen();
    }

    private void RefreshPoseList(TaughtPose? selectedPose = null)
    {
        var list = CurrentPoses;
        var rowList = new List<PoseRow>();
        void AddRows(List<TaughtPose> source, bool transit, string section)
        {
            foreach (var pose in source)
                rowList.Add(new PoseRow(pose, rowList.Count + 1, transit, source, section));
        }
        if (InterpolationMode && interpolatedPlan is { } plan)
        {
            void AddPreview(IReadOnlyList<TaughtPose> poses, bool transit, string section)
            {
                foreach (var pose in poses)
                    rowList.Add(new PoseRow(pose, rowList.Count + 1, transit, section: section));
            }
            AddPreview(plan.Pickup, false, plan.IsExact ? "저장 집기" : "보간 집기");
            AddPreview(plan.Transit, true, "기준 경유");
            AddPreview(plan.Dropoff, false, "기준 내려놓기");
        }
        else if (ShowingSavedSequence && SelectedGear is { } savedGear)
        {
            AddRows(savedGear.Pickup, false, $"집기 · {savedGear.Name}");
            AddRows(project.TransitFor(savedGear), true, TransitListName(savedGear));
            AddRows(project.DropoffFor(savedGear), false, DropoffListName(savedGear));
        }
        else if (list is not null)
            AddRows(list, TransitSelected, CurrentListName);
        var rows = rowList.ToArray();
        PoseGrid.ItemsSource = rows;
        PoseGrid.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Pose, selectedPose));
        if (PoseGrid.SelectedItem is { } item)
            PoseGrid.ScrollIntoView(item);
        EmptyPoseText.Text = InterpolationMode ? "계산할 기어 위치와 기준 자세를 확인하세요."
            : AutoMatchEnabled && SelectedGear is null ? "매칭된 위치가 없습니다."
            : list is null
            ? NoPickupLocation
            : SequenceSelected && SelectedGear is { Pickup.Count: > 0 }
                ? "새 자세를 기록하거나 저장된 동작을 전체 시험하세요."
                : "조절을 마치면 현재 자세를 기록하세요.";
        EmptyPoseText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var recordTarget = InterpolationMode ? $"{(settings.Vision.DetectWhiteGear ? "흰색 기어" : "원 검출")} · 집기 자세 미리보기"
            : AutoMatchEnabled ? "자동 매칭 · 자세 미리보기"
            : SharedView ? $"기록 대상 · {CurrentListName}" : SelectedGear is { } gear
            ? $"{(ShowingSavedSequence ? "저장한 순서" : "순서 기록")} · {gear.Name} · ({gear.Point.X}, {gear.Point.Y})"
            : NoPickupLocation;
        ActionSummaryText.Text = recordTarget;
        ActionSummaryText.ToolTip = recordTarget;
        PoseNameBox.ItemsSource = new[] { "잡기 직전", "M6 닫기", "들어 올리기", "중간 위치", "내려놓을 위치", "M6 열기" };
        PoseNameBox.Text = "";
    }

    private void ListMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || refreshingProject)
            return;
        RefreshPoseList();
        UpdateScreen();
    }

    private void GearSelector_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshingProject)
            return;
        ClearPointSelection();
        RefreshPoseList();
        UpdateCameraSelectionLabel();
        UpdateScreen();
    }

    private void PoseGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !refreshingProject)
            UpdateScreen();
    }

    private void AddGear_Click(object sender, RoutedEventArgs e)
    {
        if (InterpolationMode)
        {
            CreateInterpolationDraft();
            return;
        }
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || !CameraSelectionIsUsable || project.Locations.Count >= 1000)
            return;
        var gear = AddGearLocation(selectedCameraPoint!, SelectedPointProfile, []);
        Feedback($"{gear.Name} 위치를 추가했습니다. 이름은 위치 편집에서 바꿀 수 있습니다.");
    }

    private GearLocation AddGearLocation(GearPoint point, CameraProfile? profile, List<TaughtPose> draft)
    {
        var number = 1;
        var usedNames = project.Locations.Select(gear => gear.Name).ToHashSet(StringComparer.Ordinal);
        while (usedNames.Contains($"기어 {number}"))
            number++;
        var gear = new GearLocation { Name = $"기어 {number}", Point = point, CameraProfile = profile, Draft = draft };
        project.Locations.Add(gear);
        PoseViewBox.SelectedIndex = (int)PoseView.Sequence;
        MarkDirty();
        RefreshProject(gear.Id);
        return gear;
    }

    private void EditGear_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || SelectedGear is not { } gear)
            return;
        var pointProfile = SelectedPointProfile;
        var result = Dialogs.EditGear(this, gear, CameraSelectionIsUsable ? selectedCameraPoint : null, pointProfile);
        if (result is null)
            return;
        if (result.Delete)
        {
            ConfirmDeleteGear(gear);
            return;
        }

        if (result.UseCurrentPoint)
        {
            if (!CameraSelectionIsUsable || selectedCameraPoint != result.Point || SelectedPointProfile != pointProfile)
            {
                Feedback("카메라 영상이 바뀌었습니다. 현재 중심을 다시 선택하세요.", warning: true);
                return;
            }
            gear.Point = result.Point;
            gear.CameraProfile = pointProfile;
        }
        gear.Name = result.Name;
        gear.UseOwnTransit = result.UseOwnTransit;
        MarkDirty();
        RefreshProject(gear.Id, SelectedPose);
        Feedback("기어 위치를 수정했습니다.");
    }

    private void ConfirmDeleteGear(GearLocation gear)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || !project.Locations.Contains(gear)) return;
        if (MessageBox.Show(this, $"‘{gear.Name}’ ({gear.Point.X}, {gear.Point.Y})의 좌표와 이 위치에 기록한 로봇팔 자세를 삭제할까요?",
                "티칭점 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            DeleteGearLocation(gear);
    }

    private void DeleteGearLocation(GearLocation gear)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || !project.Locations.Remove(gear)) return;
        ClearPointSelection();
        MarkDirty();
        RefreshProject();
        Feedback($"‘{gear.Name}’ 위치와 전용 자세를 삭제했습니다. 파일에 반영하려면 저장하세요.");
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (SharedView)
        {
            RecordShared_Click(sender, e);
            return;
        }
        if (RecordPoses is not { Count: < 1000 } draft)
            return;
        var pose = RecordPose(draft);
        if (pose is null)
            return;
        PoseViewBox.SelectedIndex = (int)PoseView.Sequence;
        RefreshPoseList(pose);
        UpdateScreen();
    }

    private TaughtPose? RecordPose(List<TaughtPose> list)
    {
        var state = motors.Snapshot;
        if (AutoMatchEnabled || !CanEditProject(state) || !state.CanRecord || list.Count >= 1000)
            return null;
        try
        {
            var name = string.IsNullOrWhiteSpace(PoseNameBox.Text) ? $"자세 {list.Count + 1}" : Dialogs.Name(PoseNameBox.Text);
            var pose = new TaughtPose { Name = name, PositionUs = motors.CapturePositionUs() };
            list.Add(pose);
            MarkDirty();
            Feedback("최신 명령 펄스로 현재 자세를 기록했습니다.");
            return pose;
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
            return null;
        }
    }

    private void RecordShared_Click(object sender, RoutedEventArgs e)
    {
        if (SharedView && CurrentPoses is { } list && RecordPose(list) is { } pose)
        {
            RefreshPoseList(pose);
            UpdateScreen();
        }
    }

    private void Overwrite_Click(object sender, RoutedEventArgs e)
    {
        var state = motors.Snapshot;
        if (!CanEditProject(state) || !state.CanRecord || SelectedPose is not { } pose)
            return;
        if (MessageBox.Show(this, $"‘{pose.Name}’의 펄스를 현재 장비 명령 펄스로 바꿀까요?", "자세 덮어쓰기",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        OverwritePose(pose);
    }

    private void OverwritePose(TaughtPose pose)
    {
        var state = motors.Snapshot;
        if (!CanEditProject(state) || !state.CanRecord || SelectedPoseList?.Contains(pose) != true)
            return;
        try
        {
            pose.PositionUs = motors.CapturePositionUs();
            MarkDirty();
            RefreshPoseList(pose);
            Feedback("선택 자세의 펄스를 바꿨습니다.");
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
    }

    private void EditPose_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || SelectedPoseRow is not { } row)
            return;
        EditPose(row);
    }

    private void EditPose(PoseRow row)
    {
        var edit = Dialogs.EditPose(this, row.Pose);
        if (edit is null)
            return;
        ApplyPoseEdit(row.Pose, edit);
    }

    private void ApplyPoseEdit(TaughtPose pose, Dialogs.PoseEdit edit)
    {
        pose.Name = edit.Name;
        pose.MoveMs = edit.MoveMs;
        pose.WaitMs = edit.WaitMs;
        MarkDirty();
        RefreshPoseList(pose);
        Feedback("자세 이름과 시간을 저장했습니다.");
    }

    private void PoseGrid_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || editingPosePulse || AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;

        var element = e.OriginalSource as DependencyObject;
        while (element is not (null or DataGridCell or DataGrid))
            element = element is Visual or Visual3D ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        if (element is not DataGridCell { DataContext: PoseRow row } cell || row.Source is null)
            return;
        var axis = PosePulseAxis(row, cell.Column);
        var timing = cell.Column is DataGridTextColumn { Binding: Binding { Path.Path: nameof(PoseRow.MoveMs) or nameof(PoseRow.WaitMs) } };
        if (axis is null && !timing)
            return;

        e.Handled = true;
        PoseGrid.SelectedItem = row;
        editingPosePulse = true;
        _ = Dispatcher.InvokeAsync(() => EditPoseCell(row, axis), DispatcherPriority.Background);
    }

    private void EditPoseCell(PoseRow row, int? axis)
    {
        try
        {
            if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || !PoseGrid.Items.Contains(row)
                || row.Source is null || !row.Source.Contains(row.Pose))
                return;

            if (axis is null)
            {
                if (row.Pose.MotorGroups.Count > 0)
                    EditMotorOrder(row);
                else
                    EditPose(row);
                return;
            }
            var value = Dialogs.EditPosePulse(this, row.Pose, axis.Value, settings.Motion.Limits[axis.Value]);
            if (value is int pulse)
                ApplyPosePulseEdit(row, axis.Value, pulse);
        }
        finally { editingPosePulse = false; }
    }

    private static int? PosePulseAxis(PoseRow row, DataGridColumn column)
    {
        if (column is not DataGridTextColumn { Binding: Binding { Path.Path: { Length: 2 } path } }
            || path[0] != 'M' || path[1] is < '1' or > '6' || row.Transit && path[1] == '6')
            return null;
        return path[1] - '1';
    }

    private void ApplyPosePulseEdit(PoseRow row, int axis, int pulse)
    {
        if (row.Pose.PositionUs[axis] == pulse)
            return;
        row.SetPulse(axis, pulse);
        MarkDirty();
        Feedback($"‘{row.Pose.Name}’ M{axis + 1} 목표를 {pulse}µs로 수정했습니다. 저장을 눌러 파일에 반영하세요.");
    }

    private void EditMotorOrder_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot) || SelectedPoseRow is not { } row)
            return;
        EditMotorOrder(row);
    }

    private void EditMotorOrder(PoseRow row)
    {
        var step = new PlaybackStep(row.Pose, row.Section, row.Number, row.Transit);
        var groups = Dialogs.EditMotorOrder(this, row.Pose, row.Transit,
            group => PlayAsync([step], "선택 그룹 시험", group), StopMotionAsync);
        if (groups is null)
            return;
        row.Pose.MotorGroups = groups;
        MarkDirty();
        RefreshPoseList(row.Pose);
        UpdateScreen();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => ReorderPose(-1);

    private void MoveDown_Click(object sender, RoutedEventArgs e) => ReorderPose(1);

    private void ReorderPose(int direction)
    {
        if (!CanEditProject(motors.Snapshot) || SelectedPose is not { } pose || SelectedPoseList is not { } list)
            return;
        var index = list.IndexOf(pose);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= list.Count)
            return;
        list.RemoveAt(index);
        list.Insert(target, pose);
        MarkDirty();
        RefreshPoseList(pose);
        Feedback("자세 순서를 변경했습니다.");
    }

    private void DeletePose_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditProject(motors.Snapshot) || SelectedPose is not { } pose || SelectedPoseList is not { } list)
            return;
        if (MessageBox.Show(this, $"{SelectedPoseRow!.Section}\n‘{pose.Name}’ 자세를 삭제할까요?", "자세 삭제", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        DeleteSelectedPose();
    }

    private void DeleteSelectedPose()
    {
        if (!CanEditProject(motors.Snapshot) || SelectedPose is not { } pose || SelectedPoseList is not { } list)
            return;
        var index = list.IndexOf(pose);
        if (index < 0)
            return;
        list.RemoveAt(index);
        MarkDirty();
        RefreshPoseList(list.ElementAtOrDefault(Math.Min(index, list.Count - 1)));
        Feedback("자세를 삭제했습니다.");
    }

    private async void NewProject_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditProject(motors.Snapshot) || !await ConfirmDiscardAsync())
            return;
        await ReplaceProjectAsync(new TeachingProject(), null);
        Feedback("새 작업을 만들었습니다.");
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e) => await OpenProjectAsync(backup: false);

    private async void OpenBackup_Click(object sender, RoutedEventArgs e) => await OpenProjectAsync(backup: true);

    private async Task OpenProjectAsync(bool backup)
    {
        if (!CanEditProject(motors.Snapshot))
            return;
        var dialog = new OpenFileDialog
        {
            Filter = backup ? "티칭 백업 (*.bak)|*.bak|모든 파일 (*.*)|*.*"
                : "티칭 파일 (*.json)|*.json|모든 파일 (*.*)|*.*",
            Title = backup ? "티칭 백업 열기" : "티칭 파일 열기",
        };
        if (dialog.ShowDialog(this) == true)
            await LoadProjectAsync(dialog.FileName, openAsCopy: backup);
    }

    private async void RecoverProject_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditProject(motors.Snapshot))
            return;
        var candidates = RecoveryCandidates();
        if (candidates.Length == 0)
            return;
        var source = candidates[0];
        if (candidates.Length > 1)
        {
            var dialog = new OpenFileDialog
            {
                InitialDirectory = Path.GetFullPath(paths.Directory),
                FileName = Path.GetFileName(source),
                Filter = "자동 복구 (recovery*.json)|recovery*.json",
                Title = "자동 복구본 선택 · 수정 시간을 확인하세요",
            };
            if (dialog.ShowDialog(this) != true)
                return;
            source = dialog.FileName;
        }
        await LoadProjectAsync(source, openAsCopy: true);
    }

    private bool IsRecoveryPath(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(paths.Recovery));
        if (!string.Equals(Path.GetDirectoryName(full), directory, StringComparison.OrdinalIgnoreCase))
            return false;
        var name = Path.GetFileName(full);
        return name.Equals("recovery.json", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("recovery-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(name[9..^5], "N", out _);
    }

    private string[] RecoveryCandidates()
    {
        try
        {
            return Directory.Exists(paths.Directory)
                ? Directory.EnumerateFiles(paths.Directory, "recovery*.json")
                    .Where(IsRecoveryPath).OrderByDescending(File.GetLastWriteTimeUtc).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback("자동 복구 목록을 읽을 수 없습니다. 폴더 권한을 확인하세요.", warning: true);
            return [];
        }
    }

    private async Task LoadProjectAsync(string path, bool openAsCopy)
    {
        var isRecovery = IsRecoveryPath(path);
        openAsCopy |= isRecovery;
        TeachingProject loaded;
        fileBusy = true;
        UpdateScreen();
        try
        {
            // Validate first so a damaged file cannot trigger discarding the current project.
            loaded = await ProjectStore.LoadAsync(path);
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
            return;
        }
        finally
        {
            fileBusy = false;
            UpdateScreen();
        }
        if (!await ConfirmDiscardAsync())
            return;
        await ReplaceProjectAsync(loaded, openAsCopy ? null : path);
        if (openAsCopy)
        {
            MarkDirty();
            Feedback("복구 작업을 열었습니다. 저장할 파일 이름을 선택하세요.");
        }
        else
        {
            Feedback("티칭 파일을 열었습니다. 카메라 위치와 저장한 좌표를 확인하세요.");
        }
    }

    private async Task ReplaceProjectAsync(TeachingProject value, string? path)
    {
        fileBusy = true;
        UpdateScreen();
        try
        {
            recoveryTimer.Stop();
            await recoveryWrite;
            ClearOwnedRecovery();
            project = value;
            projectPath = path;
            dirty = false;
            ClearCameraSelection();
            PoseViewBox.SelectedIndex = (int)PoseView.Sequence;
            RefreshProject();
        }
        finally
        {
            fileBusy = false;
            UpdateScreen();
        }
    }

    private async void SaveProject_Click(object sender, RoutedEventArgs e) => await SaveProjectAsync(saveAs: false);

    private async void SaveProjectAs_Click(object sender, RoutedEventArgs e) => await SaveProjectAsync(saveAs: true);

    private async Task<bool> SaveProjectAsync(bool saveAs)
    {
        if (fileBusy)
            return false;
        var destination = projectPath;
        if (saveAs || destination is null)
        {
            var dialog = new SaveFileDialog
            {
                Filter = "티칭 파일 (*.json)|*.json",
                FileName = destination is null ? "티칭.json" : Path.GetFileName(destination),
                DefaultExt = ".json",
                AddExtension = true,
            };
            if (dialog.ShowDialog(this) != true)
                return false;
            destination = dialog.FileName;
        }
        if (IsRecoveryPath(destination))
        {
            Feedback("자동 복구 파일과 다른 위치에 저장하세요.", warning: true);
            return false;
        }

        fileBusy = true;
        UpdateScreen();
        recoveryTimer.Stop();
        try
        {
            await recoveryWrite;
            var pending = project.Locations.Where(gear => gear.Draft.Count >= 3).ToArray();
            var sequences = new List<GearLocation>(pending.Length);
            foreach (var gear in pending)
            {
                var sequence = Dialogs.SplitSequence(this, gear);
                if (sequence is null)
                    return false;
                sequences.Add(sequence);
            }
            await SavePreparedProjectAsync(destination, sequences);
            return true;
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
            if (closing)
                MessageBox.Show(this, ex.Message, "저장 실패", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            fileBusy = false;
            if (dirty)
                recoveryTimer.Start();
            UpdateScreen();
        }
    }

    private async Task SavePreparedProjectAsync(string destination, IReadOnlyList<GearLocation> sequences)
    {
        var selectedId = SelectedGear?.Id;
        var replacement = project;
        if (sequences.Count > 0)
        {
            var byId = sequences.ToDictionary(gear => gear.Id);
            replacement = new TeachingProject
            {
                Locations = project.Locations.Select(gear => byId.GetValueOrDefault(gear.Id, gear)).ToList(),
                Transit = project.Transit,
                Dropoff = project.Dropoff,
            };
        }
        await ProjectStore.SaveAsync(destination, replacement);
        project = replacement;
        projectPath = destination;
        dirty = false;
        ClearOwnedRecovery();
        if (sequences.Count > 0)
            RefreshProject(selectedId);
        else
            UpdateProjectTitle();
        Feedback(project.Locations.Any(gear => gear.Draft.Count > 0)
            ? "파일을 저장했습니다. 이어서 기록한 뒤 세 구간으로 나눌 수 있습니다."
            : sequences.Count > 0 ? "기록한 순서를 나눠 저장했습니다. 전체 시험으로 확인하세요."
            : "티칭 파일을 저장했습니다.");
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!dirty)
            return true;
        var answer = MessageBox.Show(this, "현재 작업의 변경 사항을 저장할까요?", "저장하지 않은 변경",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return answer == MessageBoxResult.No || answer == MessageBoxResult.Yes && await SaveProjectAsync(saveAs: false);
    }

    private void MarkDirty()
    {
        dirty = true;
        UpdateProjectTitle();
        recoveryTimer.Stop();
        recoveryTimer.Start();
    }

    private void UpdateProjectTitle()
    {
        var filename = projectPath is null ? "제목 없는 작업" : Path.GetFileName(projectPath);
        ProjectNameText.Text = dirty ? filename + "  •  저장 안 됨" : filename;
        ProjectNameText.ToolTip = projectPath ?? filename;
    }

    private async void RecoveryTimer_Tick(object? sender, EventArgs e)
    {
        recoveryTimer.Stop();
        if (!dirty)
            return;
        if (fileBusy || !recoveryWrite.IsCompleted)
        {
            recoveryTimer.Start();
            return;
        }
        recoveryWrite = WriteRecoveryAsync();
        await recoveryWrite;
    }

    private async Task WriteRecoveryAsync()
    {
        try
        {
            Directory.CreateDirectory(paths.Directory);
            await ProjectStore.SaveAsync(RecoveryPath, project, backup: false);
            ownsRecovery = true;
        }
        catch (Exception ex) when (ex is TeachingException or IOException or UnauthorizedAccessException)
        {
            Feedback("자동 복구 파일을 쓸 수 없습니다. 파일 메뉴에서 작업을 직접 저장하세요.", warning: true);
        }
    }

    private void ClearOwnedRecovery()
    {
        if (!ownsRecovery)
            return;
        try
        {
            File.Delete(RecoveryPath);
            File.Delete(RecoveryPath + ".camera.json");
            ownsRecovery = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Feedback("자동 복구 파일을 정리할 수 없습니다. 폴더 쓰기 권한을 확인하세요.", warning: true);
        }
    }

    // WPF uses row identity for selection. The running marker must not change that identity.
    private sealed class PoseRow(TaughtPose pose, int number, bool transit,
        List<TaughtPose>? source = null, string section = "") : System.ComponentModel.INotifyPropertyChanged
    {
        public TaughtPose Pose { get; } = pose;
        public int Number { get; } = number;
        public bool Transit { get; } = transit;
        public List<TaughtPose>? Source { get; } = source;
        public string Section { get; } = section;
        private bool running;
        public string Marker => running ? $"▶ {Number}" : Number.ToString();
        public bool Running
        {
            get => running;
            set
            {
                if (running == value) return;
                running = value;
                PropertyChanged?.Invoke(this, new(nameof(Marker)));
                PropertyChanged?.Invoke(this, new(nameof(Running)));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public void SetPulse(int axis, int value)
        {
            Pose.PositionUs[axis] = value;
            PropertyChanged?.Invoke(this, new($"M{axis + 1}"));
        }

        public string Name => Pose.Name;
        public string MotorOrder => Pose.MotorGroups.Count == 0 ? "동시 이동"
            : string.Join(" → ", Pose.MotorGroups.Select(group => MotorGroup.FormatMotors(group.Motors)));
        public int M1 => Pose.PositionUs[0];
        public int M2 => Pose.PositionUs[1];
        public int M3 => Pose.PositionUs[2];
        public int M4 => Pose.PositionUs[3];
        public int M5 => Pose.PositionUs[4];
        public string M6 => Transit ? "집기 완료값 유지" : Pose.PositionUs[5].ToString();
        public string MoveMs => Pose.MotorGroups.Count == 0 ? Pose.MoveMs.ToString() : "그룹별";
        public string WaitMs => Pose.MotorGroups.Count == 0 ? Pose.WaitMs.ToString() : "그룹별";
    }
}
