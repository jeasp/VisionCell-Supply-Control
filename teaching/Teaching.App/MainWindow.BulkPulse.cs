using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private static TaughtPose[] StoredPoses(TeachingProject source) =>
        source.Locations.SelectMany(g => g.Draft.Concat(g.Pickup).Concat(g.Transit).Concat(g.OwnDropoff ?? []))
            .Concat(source.Transit).Concat(source.Dropoff).Distinct().ToArray();

    private void BulkPulse_Click(object sender, RoutedEventArgs e)
    {
        if (AutoMatchEnabled || !CanEditProject(motors.Snapshot)) return;
        var source = project;
        var poses = StoredPoses(source);
        if (poses.Length == 0)
        {
            Feedback("변경할 자세가 없습니다.");
            return;
        }
        var transit = source.Locations.SelectMany(g => g.Transit).Concat(source.Transit).ToHashSet();
        var selected = SelectedPose;
        var edit = Dialogs.EditBulkPulse(this, poses, transit, selected?.Name, settings.Motion.Limits);
        if (edit is null || source != project || AutoMatchEnabled || !CanEditProject(motors.Snapshot)) return;
        foreach (var (pose, pulse) in edit.Changes)
            pose.PositionUs[edit.Axis] = pulse;
        MarkDirty();
        RefreshPoseList(selected);
        UpdateScreen();
        Feedback($"자세 {edit.Changes.Length}개의 M{edit.Axis + 1} 목표를 {edit.Description}. Ctrl+S로 저장하세요.");
    }
}

internal static partial class Dialogs
{
    internal sealed record BulkPulse((TaughtPose Pose, int Pulse)[] Changes, int Axis, string Description);

    internal static BulkPulse? EditBulkPulse(Window owner, TaughtPose[] poses, HashSet<TaughtPose> transit,
        string? selectedName, JointLimit[] limits)
    {
        var dialog = new Editor(owner, "모터 펄스 일괄 변경", 460);
        const int m3Axis = 2;
        var mode = new ComboBox { ItemsSource = new[] { "고정값으로 변경", "M3 상대 보정" }, SelectedIndex = 0 };
        var names = poses.Select(p => p.Name).Distinct().ToList();
        var scope = new ComboBox { ItemsSource = names.Prepend("모든 자세").ToArray(),
            SelectedIndex = names.IndexOf(selectedName ?? "") + 1 };
        var motor = new ComboBox { ItemsSource = new[] { "M1", "M2", "M3", "M4", "M5", "M6 · 집게" }, SelectedIndex = 5 };
        var old = new ComboBox();
        var target = new TextBox();
        var offset = new TextBox();
        var absoluteFields = new StackPanel();
        var relativeFields = new StackPanel();
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var available = Array.Empty<TaughtPose>();
        bool IsRelative() => mode.SelectedIndex == 1;
        bool ReadOffset(out int delta) => int.TryParse(offset.Text.Trim(), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out delta) && delta != 0;
        TaughtPose[] Matches() => available.Where(p => old.SelectedItem is int value
            ? p.PositionUs[motor.SelectedIndex] == value : old.SelectedIndex >= 0 && scope.SelectedIndex > 0).ToArray();
        void Preview()
        {
            if (IsRelative())
            {
                var m3Limit = limits[m3Axis];
                preview.Text = $"대상 {available.Length}개 자세 · M3 허용 {m3Limit.MinUs}~{m3Limit.MaxUs}µs";
                if (available.Length > 0 && ReadOffset(out var delta))
                {
                    long min = available.Min(p => p.PositionUs[m3Axis]);
                    long max = available.Max(p => p.PositionUs[m3Axis]);
                    preview.Text += $"\nM3 범위 {min}~{max} → {min + delta}~{max + delta}µs";
                    if (min + delta < m3Limit.MinUs || max + delta > m3Limit.MaxUs)
                        preview.Text += "\n허용 범위를 벗어나 적용할 수 없습니다.";
                }
                return;
            }
            var rows = Matches();
            var limit = limits[motor.SelectedIndex];
            preview.Text = $"대상 {rows.Length}개 자세 · 허용 {limit.MinUs}~{limit.MaxUs}µs\n" +
                string.Join(", ", rows.GroupBy(p => p.Name).Select(g => $"{g.Key} ({g.Count()})").Take(12));
        }
        void Refresh()
        {
            var axis = IsRelative() ? m3Axis : motor.SelectedIndex;
            available = poses.Where(p => (scope.SelectedIndex == 0 || p.Name == names[scope.SelectedIndex - 1])
                && (axis != 5 || !transit.Contains(p))).ToArray();
            absoluteFields.Visibility = IsRelative() ? Visibility.Collapsed : Visibility.Visible;
            relativeFields.Visibility = IsRelative() ? Visibility.Visible : Visibility.Collapsed;
            if (IsRelative())
            {
                Preview();
                return;
            }
            var values = available.Select(p => p.PositionUs[axis]).Distinct().Order().Cast<object>();
            old.ItemsSource = (scope.SelectedIndex > 0 ? values.Prepend("모든 기존값") : values).ToArray();
            old.SelectedIndex = scope.SelectedIndex > 0 ? 0 : -1;
            target.Clear();
            Preview();
        }
        dialog.Field("변경 방식", mode);
        dialog.Field("자세 이름", scope);
        Editor.Field(absoluteFields, "모터", motor);
        Editor.Field(absoluteFields, "기존 펄스 (µs)", old);
        Editor.Field(absoluteFields, "새 펄스 (µs)", target);
        Editor.Note(absoluteFields, "공통·개별 목록과 순서 기록을 포함합니다. 경유 중 M6은 집기 완료값을 유지합니다.");
        dialog.Add(absoluteFields);
        Editor.Field(relativeFields, "M3 보정량 (µs)", offset);
        Editor.Note(relativeFields, "각 자세의 현재 M3 값에 더합니다. 예: -20 또는 +20");
        dialog.Add(relativeFields);
        dialog.Add(preview);
        mode.SelectionChanged += (_, _) => Refresh();
        scope.SelectionChanged += (_, _) => Refresh();
        motor.SelectionChanged += (_, _) => Refresh();
        old.SelectionChanged += (_, _) => Preview();
        offset.TextChanged += (_, _) => Preview();
        Refresh();
        BulkPulse? result = null;
        dialog.Accept(() =>
        {
            if (IsRelative())
            {
                if (available.Length == 0) throw new TeachingException("INPUT", "보정할 자세를 선택하세요.");
                if (!ReadOffset(out var delta))
                    throw new TeachingException("INPUT", "M3 보정량을 0이 아닌 정수로 입력하세요. 예: -20 또는 +20");
                var limit = limits[m3Axis];
                var changes = available.Select(pose =>
                {
                    var current = pose.PositionUs[m3Axis];
                    var next = (long)current + delta;
                    if (next < limit.MinUs || next > limit.MaxUs)
                        throw new TeachingException("LIMIT", $"‘{pose.Name}’ M3 {current} → {next}µs가 허용 범위 {limit.MinUs}~{limit.MaxUs}µs를 벗어납니다.");
                    return (pose, (int)next);
                }).ToArray();
                result = new(changes, m3Axis, $"{delta:+0;-0}µs씩 보정했습니다");
                return;
            }
            var rows = Matches();
            if (rows.Length == 0) throw new TeachingException("INPUT", "변경할 자세와 기존 펄스를 선택하세요.");
            var axis = motor.SelectedIndex;
            var value = ParsePosePulse(target.Text, axis + 1, limits[axis]);
            result = new(rows.Select(pose => (pose, value)).ToArray(), axis, $"{value}µs로 변경했습니다");
        });
        return dialog.ShowDialog() == true ? result : null;
    }
}
