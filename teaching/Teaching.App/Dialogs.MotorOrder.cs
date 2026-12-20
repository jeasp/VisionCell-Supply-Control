using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Teaching.Core;

namespace Teaching.App;

internal static partial class Dialogs
{
    public static List<MotorGroup>? EditMotorOrder(Window owner, TaughtPose pose, bool transit,
        Func<MotorGroup, Task<string>>? trial = null, Func<Task>? stop = null, int? bulkCount = null)
    {
        var (dialog, readOrder) = CreateMotorOrderDialog(owner, pose, transit, trial, stop, bulkCount);
        List<MotorGroup>? result = null;
        dialog.Accept(() => result = readOrder());
        dialog.ShowDialog();
        return result;
    }

    private static (Editor Dialog, Func<List<MotorGroup>> ReadOrder) CreateMotorOrderDialog(
        Window owner, TaughtPose pose, bool transit, Func<MotorGroup, Task<string>>? trial,
        Func<Task>? stop, int? bulkCount = null)
    {
        var title = bulkCount is null ? $"모터 실행 순서 · {pose.Name}" : $"모터 순서 일괄 변경 · {pose.Name}";
        var dialog = new Editor(owner, title, 695);
        dialog.Note(bulkCount is int count
            ? $"{count}개 자세에 적용합니다. 모터 버튼을 좌우로 끌어 순서를 바꾸세요."
            : "모터 버튼을 좌우로 끌어 이 자세의 실행 순서를 바꾸세요.");
        if (bulkCount is not null)
            dialog.Note("목표 펄스와 같은 모터 구성의 그룹 시간은 유지합니다. 새 그룹에는 아래에서 설정한 시간을 적용합니다.");
        if (transit)
            dialog.Note("경유 자세에서는 M6이 집기 완료값을 유지합니다.");

        var useOrder = new CheckBox { Content = "지정한 순서로 이동",
            IsChecked = bulkCount is null || pose.MotorGroups.Count > 0, Margin = new Thickness(0, 4, 0, 3) };
        var motorStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 13),
        };
        var rows = new StackPanel();
        var toolbar = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
        var detailBody = new StackPanel();
        var details = new Expander { Header = "그룹·시간 상세 설정", Content = detailBody };
        dialog.Add(useOrder);
        dialog.Add(motorStrip);
        var groups = new List<GroupEditor>();
        var accent = (Brush)dialog.FindResource("Teal");
        var selectedFill = (Brush)dialog.FindResource("Selected");
        var tileFill = (Brush)dialog.FindResource("Subtle");
        var line = (Brush)dialog.FindResource("Line");
        GroupEditor? selection = null;
        GroupEditor? dragging = null;
        var dragStart = new Point();
        var insertionIndex = -1;
        var running = false;

        void AddGroup(MotorGroup value)
        {
            var group = new GroupEditor(value, transit, accent, line);
            groups.Add(group);
            group.Select.Click += (_, _) =>
            {
                selection = group;
                UpdateButtons();
            };
            group.Handle.DragStarted += (_, e) =>
            {
                selection = dragging = group;
                group.Select.IsChecked = true;
                dragStart = group.Handle.TranslatePoint(new Point(e.HorizontalOffset, e.VerticalOffset), motorStrip);
                UpdateButtons();
            };
            group.Handle.DragDelta += (_, e) =>
            {
                if (ReferenceEquals(dragging, group))
                    ShowInsertion(dragStart + new Vector(e.HorizontalChange, e.VerticalChange));
            };
            group.Handle.DragCompleted += (_, e) =>
            {
                if (!ReferenceEquals(dragging, group))
                    return;
                var from = groups.IndexOf(group);
                var to = insertionIndex > from ? insertionIndex - 1 : insertionIndex;
                dragging = null;
                ClearInsertion();
                if (!e.Canceled && to >= 0 && to != from)
                    ReorderTo(to);
            };
        }

        Button AddButton(string caption, Panel parent)
        {
            var button = new Button { Content = caption, Margin = new Thickness(0, 0, 5, 3) };
            parent.Children.Add(button);
            return button;
        }

        var addButton = AddButton("그룹 추가", toolbar);
        var removeButton = AddButton("삭제", toolbar);
        var leftButton = AddButton("← 왼쪽", toolbar);
        var rightButton = AddButton("→ 오른쪽", toolbar);
        var trialBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
        var trialButton = AddButton("선택 그룹 시험", trialBar);
        var stopButton = AddButton("정지", trialBar);
        stopButton.Style = (Style)dialog.FindResource("StopButtonStyle");
        ToolTipService.SetToolTip(trialButton, "현재 명령 출력에서 시작합니다.");
        if (trial is not null)
            dialog.Add(trialBar);
        detailBody.Children.Add(toolbar);
        detailBody.Children.Add(rows);
        dialog.Add(details);
        var initialGroups = pose.MotorGroups.Count > 0 ? pose.MotorGroups : DefaultMotorOrder(pose, transit);
        foreach (var group in initialGroups)
            AddGroup(group);
        selection = groups.FirstOrDefault();
        useOrder.Checked += (_, _) => UpdateButtons();
        useOrder.Unchecked += (_, _) => UpdateButtons();
        addButton.Click += (_, _) =>
        {
            AddGroup(new MotorGroup([], pose.MoveMs, pose.WaitMs));
            selection = groups[^1];
            Refresh();
        };
        removeButton.Click += (_, _) =>
        {
            var index = groups.IndexOf(selection!);
            groups.RemoveAt(index);
            selection = groups.ElementAtOrDefault(Math.Min(index, groups.Count - 1));
            Refresh();
        };
        leftButton.Click += (_, _) => ReorderTo(groups.IndexOf(selection!) - 1);
        rightButton.Click += (_, _) => ReorderTo(groups.IndexOf(selection!) + 1);
        trialButton.Click += async (_, _) => await RunTrialAsync();
        stopButton.Click += async (_, _) => { if (stop is not null) await stop(); };

        void UpdateButtons()
        {
            var index = groups.IndexOf(selection!);
            var editable = !running && useOrder.IsChecked == true;
            addButton.IsEnabled = editable && groups.Count < (transit ? 5 : 6);
            removeButton.IsEnabled = trialButton.IsEnabled = editable && index >= 0;
            leftButton.IsEnabled = editable && index > 0;
            rightButton.IsEnabled = editable && index >= 0 && index + 1 < groups.Count;
            stopButton.IsEnabled = running;
            useOrder.IsEnabled = !running;
            motorStrip.IsEnabled = editable;
            rows.IsEnabled = editable;
            foreach (var group in groups)
                group.Handle.Background = ReferenceEquals(selection, group) ? selectedFill : tileFill;
        }

        void Refresh()
        {
            rows.Children.Clear();
            motorStrip.Children.Clear();
            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                group.SetNumber(index + 1);
                group.Select.IsChecked = ReferenceEquals(selection, group);
                rows.Children.Add(group.Row);
                if (index > 0)
                    motorStrip.Children.Add(new TextBlock { Text = "→", Margin = new Thickness(5, 0, 5, 0) });
                motorStrip.Children.Add(group.Tile);
            }
            UpdateButtons();
        }

        void ClearInsertion()
        {
            foreach (var group in groups)
                group.InsertionLine.Visibility = Visibility.Collapsed;
            insertionIndex = -1;
        }

        void ShowInsertion(Point point)
        {
            ClearInsertion();
            if (point.X < 0 || point.X > motorStrip.ActualWidth || point.Y < 0 || point.Y > motorStrip.ActualHeight)
                return;
            insertionIndex = groups.FindIndex(group =>
                point.X < group.Tile.TranslatePoint(new Point(group.Tile.ActualWidth / 2, 0), motorStrip).X);
            if (insertionIndex < 0)
                insertionIndex = groups.Count;
            var atEnd = insertionIndex == groups.Count;
            var marker = groups[atEnd ? groups.Count - 1 : insertionIndex].InsertionLine;
            marker.HorizontalAlignment = atEnd ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            marker.Visibility = Visibility.Visible;
        }

        void ReorderTo(int to)
        {
            if (selection is null || to < 0 || to >= groups.Count)
                return;
            groups.Remove(selection);
            groups.Insert(to, selection);
            Refresh();
        }

        async Task RunTrialAsync()
        {
            if (trial is null || running || selection is null)
                return;
            try
            {
                var group = selection.Read();
                MotorGroup.ValidateOrder([group], pose.Name, transit);
                running = true;
                UpdateButtons();
                dialog.Status("현재 명령 출력에서 선택 그룹을 시험합니다. Esc 또는 정지로 중단할 수 있습니다.");
                dialog.Status(await trial(group));
            }
            catch (TeachingException ex)
            {
                dialog.Status(ex.Message);
            }
            finally
            {
                running = false;
                UpdateButtons();
            }
        }

        dialog.Closing += (_, e) => e.Cancel = running;
        dialog.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            if (dragging is { } dragged)
            {
                e.Handled = true;
                dragged.Handle.CancelDrag();
            }
            else if (running && stop is not null)
            {
                e.Handled = true;
                await stop();
            }
        };
        List<MotorGroup> ReadOrder()
        {
            if (running)
                throw new TeachingException("BUSY", "그룹 시험을 정지하거나 완료한 뒤 적용하세요.");
            if (useOrder.IsChecked != true)
                return [];
            if (groups.Count == 0)
                throw new TeachingException("INPUT", "실행 그룹을 추가하거나 ‘지정한 순서로 이동’을 해제하세요.");
            var order = groups.Select(group => group.Read()).ToList();
            MotorGroup.ValidateOrder(order, pose.Name, transit);
            return order;
        }
        Refresh();
        return (dialog, ReadOrder);
    }

    private static List<MotorGroup> DefaultMotorOrder(TaughtPose pose, bool transit)
    {
        int[] motors = transit ? [2, 3, 1, 4, 5] : [6, 2, 3, 1, 4, 5];
        var totalMs = Math.Max(pose.MoveMs, 100 * motors.Length);
        return motors.Select((motor, index) => new MotorGroup([motor],
            totalMs / motors.Length + (index < totalMs % motors.Length ? 1 : 0),
            index == motors.Length - 1 ? pose.WaitMs : 0)).ToList();
    }

    private sealed class GroupEditor
    {
        private readonly CheckBox[] motors;
        private readonly TextBox move;
        private readonly TextBox wait;
        private readonly TextBlock label = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private int number;
        public RadioButton Select { get; } = new() { GroupName = "MotorGroup", Width = 112, VerticalAlignment = VerticalAlignment.Center };
        public StackPanel Row { get; } = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 5) };
        public Grid Tile { get; } = new();
        public Border InsertionLine { get; }
        public Thumb Handle { get; }

        public GroupEditor(MotorGroup group, bool transit, Brush accent, Brush line)
        {
            var frame = new FrameworkElementFactory(typeof(Border));
            frame.SetBinding(Border.BackgroundProperty, new Binding(nameof(Thumb.Background))
                { RelativeSource = RelativeSource.TemplatedParent });
            frame.SetValue(Border.BorderBrushProperty, line);
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            frame.SetValue(Border.PaddingProperty, new Thickness(9, 0, 9, 0));
            var caption = new FrameworkElementFactory(typeof(TextBlock));
            caption.SetBinding(TextBlock.TextProperty, new Binding(nameof(Thumb.Tag))
                { RelativeSource = RelativeSource.TemplatedParent });
            caption.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            caption.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            frame.AppendChild(caption);
            Handle = new Thumb
            {
                MinWidth = 70, Height = 40, Cursor = Cursors.SizeWE,
                ToolTip = "좌우로 끌어 순서 바꾸기",
                Template = new ControlTemplate(typeof(Thumb)) { VisualTree = frame },
            };
            Tile.Children.Add(Handle);
            InsertionLine = new Border { Background = accent, Width = 3, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            Tile.Children.Add(InsertionLine);
            Select.Content = label;
            Row.Children.Add(Select);
            motors = Enumerable.Range(1, 6).Select(motor => new CheckBox
            {
                Content = $"M{motor}", Width = 44, VerticalAlignment = VerticalAlignment.Center,
                IsChecked = group.Motors.Contains(motor), IsEnabled = !transit || motor != 6,
            }).ToArray();
            foreach (var motor in motors)
            {
                motor.Checked += (_, _) => UpdateLabel();
                motor.Unchecked += (_, _) => UpdateLabel();
                Row.Children.Add(motor);
            }
            move = AddTime("이동 ms", group.MoveMs);
            wait = AddTime("대기 ms", group.WaitMs);
        }

        private TextBox AddTime(string label, int value)
        {
            Row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(8, 0, 4, 0) });
            var input = new TextBox { Text = value.ToString(), Width = 55, MinHeight = 26, MaxLength = 5 };
            AutomationProperties.SetName(input, label);
            Row.Children.Add(input);
            return input;
        }

        public void SetNumber(int value)
        {
            number = value;
            UpdateLabel();
        }

        private void UpdateLabel()
        {
            var selected = MotorGroup.FormatMotors(SelectedMotors());
            var title = selected.Length > 0 ? selected : "모터 선택";
            label.Text = $"{number}. {title}";
            Select.ToolTip = label.Text;
            Handle.Tag = title;
            AutomationProperties.SetName(Handle, $"순서 끌기 · {title}");
        }

        private IEnumerable<int> SelectedMotors() =>
            Enumerable.Range(1, 6).Where(motor => motors[motor - 1].IsChecked == true);

        public MotorGroup Read() => new(
            SelectedMotors().ToArray(),
            Integer(move.Text, 100, 60000, "그룹 이동 시간"),
            Integer(wait.Text, 0, 60000, "그룹 대기 시간"));
    }
}
