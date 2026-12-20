using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Teaching.Core;

namespace Teaching.App;

public partial class MainWindow
{
    private TaughtPose? copiedPose;
    private PoseView? copiedPoseSection;

    private sealed record PosePasteTarget(List<TaughtPose> List, int Index, bool Transit, string Section,
        GearLocation? Localize = null);

    private bool CanUsePoseClipboard => !AutoMatchEnabled && !editingPosePulse && CanEditProject(motors.Snapshot);
    private bool CanPasteCopiedPose => CanUsePoseClipboard && copiedPose is not null && PasteTarget() is { List.Count: < 1000 };

    private void PoseGrid_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;
        var row = ItemsControl.ContainerFromElement(PoseGrid, source) as DataGridRow;
        if (e.ChangedButton == MouseButton.Right)
            PoseGrid.SelectedItem = row?.Item;
        else if (e.ChangedButton == MouseButton.Left && row is null && !PoseGrid.IsKeyboardFocusWithin)
            PoseGrid.Focus();
    }

    private void PoseGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key != Key.C)
            return;
        e.Handled = true;
        if (e.IsRepeat)
            return;
        CopySelectedPose();
    }

    private void PoseCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.IsRepeat && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
            e.Handled = true;
    }

    private void PoseClipboardMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
            return;
        ((MenuItem)menu.Items[0]).IsEnabled = CanUsePoseClipboard && SelectedPose is not null;
        ((MenuItem)menu.Items[1]).IsEnabled = CanPasteCopiedPose;
    }

    private void PastePose_CanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = CanPasteCopiedPose;
        e.Handled = true;
    }

    private void PastePose_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        PasteCopiedPose();
        e.Handled = true;
    }

    private void CopyPose_Click(object sender, RoutedEventArgs e) => CopySelectedPose();

    private void PastePose_Click(object sender, RoutedEventArgs e) => PasteCopiedPose();

    private void CopySelectedPose()
    {
        if (!CanUsePoseClipboard || SelectedPoseRow is not { } row)
            return;
        var selected = row.Pose;
        copiedPose = CopyPose(selected);
        copiedPoseSection = CopySection(row);
        Feedback($"‘{selected.Name}’ 자세를 복사했습니다.");
    }

    private PoseView? CopySection(PoseRow row)
    {
        if (row.Transit) return PoseView.Transit;
        if (row.Source is null) return null;
        if (ReferenceEquals(row.Source, project.Dropoff) || ReferenceEquals(row.Source, SelectedGear?.OwnDropoff))
            return PoseView.Dropoff;
        if (ReferenceEquals(row.Source, SelectedGear?.Pickup))
            return PoseView.Pickup;
        // Recorded rows acquire an explicit section only when the sequence is saved.
        return string.Concat(row.Pose.Name.Where(c => !char.IsWhiteSpace(c))) switch
        {
            "잡기직전" or "M6닫기" or "집게닫기" => PoseView.Pickup,
            "들어올리기" or "중간위치" => PoseView.Transit,
            "내려놓을위치" or "M6열기" or "집게열기" => PoseView.Dropoff,
            _ => null
        };
    }

    private PosePasteTarget? PasteTarget()
    {
        if (SelectedPoseRow is { Source: { } source } row)
        {
            var index = source.IndexOf(row.Pose);
            if (index < 0) return null;
            if (ShowingSavedSequence && row.Transit && index == source.Count - 1
                && copiedPoseSection == PoseView.Dropoff && SelectedGear is { } boundaryGear)
                return PasteIntoSavedGear(boundaryGear, PoseView.Dropoff, atStart: true);
            return new(source, index + 1, row.Transit, row.Section);
        }
        if (ShowingSavedSequence)
            return SelectedGear is { } gear && copiedPoseSection is { } section ? PasteIntoSavedGear(gear, section) : null;
        if (CurrentView is PoseView.Transit or PoseView.Dropoff && SelectedGear is { } selectedGear)
            return PasteIntoSavedGear(selectedGear, CurrentView);
        if (CurrentPoses is not { } list)
            return null;
        return new(list, list.Count, TransitSelected, CurrentListName);
    }

    private PosePasteTarget PasteIntoSavedGear(GearLocation gear, PoseView section, bool atStart = false)
    {
        var (list, owner, label) = section switch
        {
            PoseView.Transit => (project.TransitFor(gear), gear.UseOwnTransit ? null : gear, $"중간 경유 · {gear.Name}"),
            PoseView.Dropoff => (project.DropoffFor(gear), gear.OwnDropoff is null ? gear : null, $"내려놓기 · {gear.Name}"),
            _ => (gear.Pickup, null, $"집기 · {gear.Name}")
        };
        return new(list, atStart ? 0 : list.Count, section == PoseView.Transit, label, owner);
    }

    private void PasteCopiedPose()
    {
        if (!CanUsePoseClipboard || copiedPose is not { } source)
            return;
        if (PasteTarget() is not { } target)
        {
            Feedback("붙여넣을 자세 행을 선택하거나 저장한 집기·경유·내려놓기 목록을 여세요.", warning: true);
            return;
        }
        if (target.List.Count >= 1000)
        {
            Feedback("목록에 자세를 최대 1000개 저장할 수 있습니다.", warning: true);
            return;
        }
        try
        {
            MotorGroup.ValidateOrder(source.MotorGroups, source.Name, target.Transit);
            var pose = CopyPose(source);
            if (target.Localize is { } gear)
            {
                // An insertion addressed to one gear must not modify other gears' shared route.
                var list = target.List.Select(CopyPose).ToList();
                list.Insert(target.Index, pose);
                if (target.Transit)
                {
                    gear.Transit = list;
                    gear.UseOwnTransit = true;
                }
                else
                    gear.OwnDropoff = list;
            }
            else
                target.List.Insert(target.Index, pose);
            MarkDirty();
            RefreshPoseList(pose);
            Feedback($"{target.Section}에 ‘{pose.Name}’ 자세를 붙여넣었습니다.");
        }
        catch (TeachingException ex)
        {
            Feedback(ex.Message, warning: true);
        }
    }

    private static TaughtPose CopyPose(TaughtPose pose) => new()
    {
        Name = pose.Name,
        PositionUs = (int[])pose.PositionUs.Clone(),
        MoveMs = pose.MoveMs,
        WaitMs = pose.WaitMs,
        MotorGroups = pose.MotorGroups.Select(group => group with { Motors = (int[])group.Motors.Clone() }).ToList(),
    };
}
