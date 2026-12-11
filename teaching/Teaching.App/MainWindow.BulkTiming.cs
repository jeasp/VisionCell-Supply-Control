using System.Windows;
using System.Windows.Controls;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private void BulkTiming_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;
        var source = project;
        var poses = StoredPoses(source);
        if (poses.Length == 0)
        {
            Feedback("시간을 변경할 자세가 없습니다.");
            return;
        }
        var edit = Dialogs.EditBulkTiming(this, poses, SelectedPose?.Name);
        if (edit is null || project != source || AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;
        var selected = SelectedPose;
        foreach (var pose in edit.Targets)
        {
            if (edit.GroupIndex is int index)
            {
                var group = pose.MotorGroups[index];
                pose.MotorGroups[index] = group with
                {
                    MoveMs = edit.MoveMs ?? group.MoveMs,
                    WaitMs = edit.WaitMs ?? group.WaitMs,
                };
                continue;
            }
            if (edit.MoveMs is int move)
                pose.MoveMs = move;
            if (edit.WaitMs is int wait)
                pose.WaitMs = wait;
            for (var i = 0; i < pose.MotorGroups.Count; i++)
            {
                var group = pose.MotorGroups[i];
                pose.MotorGroups[i] = group with
                {
                    MoveMs = edit.MoveMs ?? group.MoveMs,
                    WaitMs = i == pose.MotorGroups.Count - 1 ? edit.WaitMs ?? group.WaitMs : group.WaitMs,
                };
            }
        }
        MarkDirty();
        RefreshPoseList(selected);
        UpdateScreen();
        Feedback($"자세 {edit.Targets.Length}개의 시간을 변경했습니다. 파일에 저장하려면 Ctrl+S를 누르세요.");
    }
}

internal static partial class Dialogs
{
    internal sealed record BulkTiming(TaughtPose[] Targets, int? MoveMs, int? WaitMs, int? GroupIndex);

    private sealed record TimingGroup(int Index, string Motors)
    {
        public override string ToString() => $"{Index + 1}번째 그룹 · {Motors}";
    }

    internal static BulkTiming? EditBulkTiming(Window owner, TaughtPose[] poses, string? selectedName)
    {
        var dialog = new Editor(owner, "시간 일괄 변경", 450);
        var names = poses.Select(p => p.Name).Distinct().ToList();
        var scope = new ComboBox { ItemsSource = names.Prepend("모든 자세").ToArray(),
            SelectedIndex = Math.Max(0, names.IndexOf(selectedName ?? "") + 1) };
        var move = new TextBox();
        var wait = new TextBox();
        var count = new TextBlock();
        var groups = new ComboBox();
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        TaughtPose[] NamedPoses() => scope.SelectedIndex == 0 ? poses
            : poses.Where(p => p.Name == names[scope.SelectedIndex - 1]).ToArray();
        TaughtPose[] Targets() => groups.SelectedItem is TimingGroup choice
            ? NamedPoses().Where(p => p.MotorGroups.Count > choice.Index &&
                MotorGroup.FormatMotors(p.MotorGroups[choice.Index].Motors) == choice.Motors).ToArray()
            : NamedPoses();
        void Preview()
        {
            count.Text = $"변경 대상 {Targets().Length}개 자세";
            hint.Text = groups.SelectedItem is TimingGroup
                ? "순번과 모터 구성이 일치하는 그룹에 적용합니다. 대기는 해당 그룹의 이동 직후에 적용됩니다."
                : "그룹이 있는 자세는 각 그룹의 이동 시간과 마지막 그룹의 대기 시간을 변경합니다.";
        }
        void RefreshGroups()
        {
            var choices = NamedPoses().SelectMany(p => p.MotorGroups.Select((g, i) =>
                new TimingGroup(i, MotorGroup.FormatMotors(g.Motors)))).Distinct()
                .OrderBy(g => g.Index).ThenBy(g => g.Motors);
            groups.ItemsSource = choices.Cast<object>().Prepend("자세 전체").ToArray();
            groups.SelectedIndex = 0;
        }
        dialog.Field("전체 위치에서", scope);
        dialog.Field("실행 그룹", groups);
        dialog.Add(count);
        dialog.Note("개별·공통 목록과 순서 기록에 적용합니다. 그대로 둘 시간은 비워 두세요.");
        dialog.Field("이동 시간 (ms)", move);
        dialog.Field("대기 시간 (ms)", wait);
        dialog.Add(hint);
        groups.SelectionChanged += (_, _) => Preview();
        scope.SelectionChanged += (_, _) => RefreshGroups();
        RefreshGroups();
        BulkTiming? result = null;
        dialog.Accept(() =>
        {
            int? moveMs = string.IsNullOrWhiteSpace(move.Text) ? null : Integer(move.Text, 100, 60000, "이동 시간");
            int? waitMs = string.IsNullOrWhiteSpace(wait.Text) ? null : Integer(wait.Text, 0, 60000, "대기 시간");
            if (moveMs is null && waitMs is null)
                throw new TeachingException("INPUT", "변경할 이동 시간이나 대기 시간을 입력하세요.");
            result = new(Targets(), moveMs, waitMs, (groups.SelectedItem as TimingGroup)?.Index);
        });
        return dialog.ShowDialog() == true ? result : null;
    }
}
