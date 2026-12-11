using System.Windows;
using System.Windows.Controls;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private void BulkMotorOrder_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;
        var source = project;
        var poses = StoredPoses(source);
        if (poses.Length == 0)
        {
            Feedback("모터 순서를 변경할 자세가 없습니다.");
            return;
        }

        var selected = SelectedPose;
        var transit = source.Transit.Concat(source.Locations.SelectMany(gear => gear.Transit)).ToHashSet();
        var scope = Dialogs.SelectBulkMotorOrderScope(this, poses, transit, selected);
        if (scope is null || project != source || AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;
        var template = selected is not null && scope.Targets.Contains(selected) ? selected : scope.Targets[0];
        var groups = Dialogs.EditMotorOrder(this, template, scope.Transit, bulkCount: scope.Targets.Length);
        if (groups is null || project != source || AutoMatchEnabled || !CanEditProject(motors.Snapshot))
            return;

        var orders = scope.Targets.Select(pose => groups.Select(group =>
        {
            var existing = pose.MotorGroups.FirstOrDefault(old =>
                old.Motors.Length == group.Motors.Length && group.Motors.All(old.Motors.Contains));
            return (existing ?? group) with { Motors = (int[])group.Motors.Clone() };
        }).ToList()).ToArray();

        for (var index = 0; index < scope.Targets.Length; index++)
            scope.Targets[index].MotorGroups = orders[index];
        MarkDirty();
        RefreshPoseList(selected);
        UpdateScreen();
        Feedback($"‘{scope.Name}’ {scope.Targets.Length}개 자세의 모터 순서를 변경했습니다. Ctrl+S로 저장하세요.");
    }
}

internal static partial class Dialogs
{
    internal sealed record BulkMotorOrderScope(string Name, bool Transit, TaughtPose[] Targets)
    {
        public override string ToString() => $"{Name} · {(Transit ? "경유" : "일반·순서 기록")} · {Targets.Length}개";
    }

    internal static BulkMotorOrderScope? SelectBulkMotorOrderScope(Window owner, TaughtPose[] poses,
        HashSet<TaughtPose> transit, TaughtPose? selected)
    {
        var scopes = poses.GroupBy(pose => (pose.Name, Transit: transit.Contains(pose)))
            .Select(group => new BulkMotorOrderScope(group.Key.Name, group.Key.Transit, group.ToArray())).ToArray();
        var choices = new ComboBox
        {
            ItemsSource = scopes,
            SelectedItem = scopes.FirstOrDefault(scope => selected is not null && scope.Targets.Contains(selected)) ?? scopes[0],
        };
        var dialog = new Editor(owner, "모터 순서 일괄 변경", 475);
        dialog.Field("자세 이름", choices);
        dialog.Note("선택한 이름의 모든 자세에 모터 그룹과 실행 순서를 적용합니다. 경유 자세는 별도로 선택합니다.");
        dialog.Accept(() => { }, "순서 설정");
        return dialog.ShowDialog() == true ? (BulkMotorOrderScope)choices.SelectedItem : null;
    }
}
