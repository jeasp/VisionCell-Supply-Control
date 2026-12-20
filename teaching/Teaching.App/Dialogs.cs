using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Teaching.Core;

namespace Teaching.App;

internal static partial class Dialogs
{
    internal sealed record PoseEdit(string Name, int MoveMs, int WaitMs);
    internal sealed record GearEdit(string Name, GearPoint Point, bool Delete = false, bool UseOwnTransit = false,
        bool UseCurrentPoint = false);
    internal sealed record SettingsEdit(StationSettings Settings, string Token);

    public static GearLocation? SplitSequence(Window owner, GearLocation gear)
    {
        var (dialog, readSequence) = CreateSplitSequenceDialog(owner, gear);
        return dialog.ShowDialog() == true ? readSequence() : null;
    }

    private static (Editor Dialog, Func<GearLocation> ReadSequence) CreateSplitSequenceDialog(Window owner, GearLocation gear)
    {
        var dialog = new Editor(owner, $"순서 나누기 · {gear.Name}", 530);
        dialog.Note("기록 순서를 유지합니다. 집기와 경유가 끝나는 자세를 각각 선택하세요.");
        if (gear.Pickup.Count > 0 || gear.UseOwnTransit || gear.OwnDropoff is not null)
            dialog.Note("저장하면 이 위치의 기존 동작을 이번 기록으로 교체합니다.");
        dialog.Note("경유 중에는 집기 마지막 자세의 M6 값을 유지합니다.");
        var labels = gear.Draft.Select((pose, index) => $"{index + 1}. {pose.Name} · M6 {pose.PositionUs[5]}µs").ToArray();
        var pickup = new ComboBox { ItemsSource = labels[..^2], MinHeight = 28 };
        var transit = new ComboBox { MinHeight = 28 };
        pickup.SelectionChanged += (_, _) =>
        {
            transit.ItemsSource = labels[(pickup.SelectedIndex + 1)..^1];
            transit.SelectedIndex = -1;
        };
        dialog.Field("집기 마지막", pickup);
        dialog.Field("경유 마지막", transit);
        GearLocation ReadSequence()
        {
            if (pickup.SelectedIndex < 0 || transit.SelectedIndex < 0)
                throw new TeachingException("INPUT", "집기 마지막과 경유 마지막 자세를 선택하세요.");
            var pickupCount = pickup.SelectedIndex + 1;
            return gear.WithSavedSequence(pickupCount, pickupCount + transit.SelectedIndex + 1);
        }
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 2) };
        dialog.Add(preview);
        var confirm = dialog.Accept(() => ReadSequence(), "확인");
        void Preview()
        {
            try
            {
                var sequence = ReadSequence();
                preview.Text = $"집기 {sequence.Pickup.Count}개 → 경유 {sequence.Transit.Count}개 → 내려놓기 {sequence.OwnDropoff!.Count}개"
                    + $"\n경유 M6: 집기 완료 명령값 {sequence.Pickup[^1].PositionUs[5]}µs 유지";
                preview.Foreground = (Brush)dialog.FindResource("Teal");
                confirm.IsEnabled = true;
            }
            catch (TeachingException ex)
            {
                preview.Text = ex.Message;
                if (ex.Message.Contains("M6", StringComparison.Ordinal))
                    preview.Text += "\n취소 후 해당 자세의 ‘모터 실행 순서’에서 경유용 그룹을 확인하세요. 목표값과 그룹은 자동 변경하지 않습니다.";
                preview.Foreground = (Brush)dialog.FindResource("Red");
                confirm.IsEnabled = false;
            }
        }
        pickup.SelectionChanged += (_, _) => Preview();
        transit.SelectionChanged += (_, _) => Preview();
        Preview();
        return (dialog, ReadSequence);
    }

    public static PoseEdit? EditPose(Window owner, TaughtPose pose)
    {
        var dialog = new Editor(owner, "자세 이름과 시간", 385);
        var name = new TextBox { Text = pose.Name, MaxLength = 80 };
        var move = NumberBox(pose.MoveMs);
        var wait = NumberBox(pose.WaitMs);
        dialog.Field("자세 이름", name);
        dialog.Field("이동 시간 (ms)", move);
        dialog.Field("대기 시간 (ms)", wait);
        dialog.Note(pose.MotorGroups.Count == 0 ? "속도 제한에 따라 실제 적용 시간이 늘어날 수 있습니다."
            : "실행 그룹이 지정돼 있어 모터 실행 순서 창의 그룹별 시간을 사용합니다.");
        PoseEdit? result = null;
        dialog.Accept(() => result = ParsePose(name.Text, move.Text, wait.Text));
        dialog.ShowDialog();
        return result;
    }

    internal static PoseEdit ParsePose(string name, string move, string wait) =>
        new(Name(name), Integer(move, 100, 60000, "이동 시간"), Integer(wait, 0, 60000, "대기 시간"));

    public static int? EditPosePulse(Window owner, TaughtPose pose, int axis, JointLimit limit)
    {
        var motor = axis + 1;
        var dialog = new Editor(owner, $"M{motor} 목표 펄스 수정", 385);
        var field = MotorNumberBox(pose.PositionUs[axis], $"M{motor} 목표 펄스");
        dialog.Note($"자세 ‘{pose.Name}’ · 허용 범위 {limit.MinUs}~{limit.MaxUs}µs");
        dialog.Field("목표 펄스 (µs)", field);
        dialog.Loaded += (_, _) =>
        {
            field.Focus();
            field.SelectAll();
        };
        int? result = null;
        dialog.Accept(() => result = ParsePosePulse(field.Text, motor, limit));
        dialog.ShowDialog();
        return result;
    }

    internal static int ParsePosePulse(string text, int motor, JointLimit limit) =>
        Integer(text, limit.MinUs, limit.MaxUs, $"M{motor} 펄스");

    public static GearEdit? EditGear(Window owner, GearLocation gear, GearPoint? candidate, CameraProfile? currentProfile)
    {
        var dialog = new Editor(owner, "기어 위치 편집", 430);
        var name = new TextBox { Text = gear.Name, MaxLength = 80 };
        dialog.Field("위치 이름", name);
        dialog.Note($"저장 좌표 ({gear.Point.X}, {gear.Point.Y}) · {gear.Point.Width}×{gear.Point.Height}");
        dialog.Note($"저장 카메라 프로필 · {gear.CameraProfile?.Setup ?? "미등록"}");
        var replace = new CheckBox { Content = candidate is null
            ? "현재 영상에서 중심을 선택하면 좌표를 바꿀 수 있습니다."
            : $"선택한 중심 ({candidate.X}, {candidate.Y}) · {candidate.Width}×{candidate.Height} 사용",
            IsEnabled = candidate is not null, Margin = new Thickness(0, 6, 0, 6) };
        dialog.Add(replace);
        if (candidate is not null && currentProfile is not null)
            dialog.Note($"좌표를 바꾸면 카메라 프로필 ‘{currentProfile.Setup}’에 등록합니다.");
        var ownTransit = new CheckBox { Content = "이 위치 전용 경유 목록 사용", IsChecked = gear.UseOwnTransit,
            Margin = new Thickness(0, 6, 0, 6) };
        dialog.Add(ownTransit);
        dialog.Note("선택을 풀면 공통 경유 목록을 사용합니다. 전용 경유 자세는 저장됩니다.");
        GearEdit? result = null;
        dialog.AddSecondary("위치 삭제", () =>
        {
            result = new(gear.Name, gear.Point, Delete: true);
            dialog.DialogResult = true;
        });
        dialog.Accept(() => result = new(Name(name.Text), replace.IsChecked == true ? candidate! : gear.Point,
            UseOwnTransit: ownTransit.IsChecked == true, UseCurrentPoint: replace.IsChecked == true));
        dialog.ShowDialog();
        return result;
    }

    public static SettingsEdit? EditStation(Window owner, StationSettings station, string token, bool connected)
    {
        var dialog = new Editor(owner, "연결 및 모터 설정", 620);
        var tabs = new TabControl { MinHeight = 335, Margin = new Thickness(0, 0, 0, 4) };
        dialog.Add(tabs);
        var link = new StackPanel { Margin = new Thickness(12) };
        tabs.Items.Add(new TabItem { Header = "연결", Content = link });
        var host = new TextBox { Text = station.Host, MaxLength = 253, IsEnabled = !connected };
        var control = NumberBox(station.ControlPort);
        var camera = NumberBox(station.CameraPort);
        var secret = new PasswordBox { Password = token, MaxLength = 64, MinHeight = 28, IsEnabled = !connected };
        control.IsEnabled = camera.IsEnabled = !connected;
        Editor.Field(link, "Pi 주소", host);
        Editor.Field(link, "제어 포트", control);
        Editor.Field(link, "영상 포트", camera);
        Editor.Field(link, "연결 토큰", secret);
        Editor.Note(link, connected
            ? "주소, 포트, 토큰을 변경하려면 먼저 연결을 해제하세요."
            : "Pi에서 설정한 토큰을 입력하세요. 연결에 성공한 토큰은 이 Windows 계정에서 다시 사용합니다.");
        Editor.Note(link, "시뮬레이션은 연결 탭의 정보 없이 실행됩니다.");

        var motion = new StackPanel { Margin = new Thickness(12, 6, 12, 4) };
        tabs.Items.Add(new TabItem { Header = "펄스 및 속도", Content = motion });
        if (station.NeedsInitialReview)
        {
            tabs.SelectedIndex = 1;
            Editor.Note(motion, "이전 제한에 1500µs가 포함되지 않습니다. 실제 장비에 맞는 초기 펄스를 지정하세요.");
        }
        var stepMs = NumberBox(station.Motion.StepMs);
        var initMs = NumberBox(station.Motion.InitMs);
        var timeGroup = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        timeGroup.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        timeGroup.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        AddSettingColumn(timeGroup, 0, "단계 조절 (ms)", stepMs);
        AddSettingColumn(timeGroup, 1, "초기 자세 이동 (ms)", initMs);
        motion.Children.Add(timeGroup);
        var limits = new Grid();
        for (var column = 0; column < 5; column++)
            limits.ColumnDefinitions.Add(new() { Width = new GridLength(column == 4 ? 1.3 : 1, GridUnitType.Star) });
        AddLimitCell(limits, new TextBlock { Text = "모터", FontWeight = FontWeights.SemiBold }, 0, 0);
        AddLimitCell(limits, new TextBlock { Text = "최소 (µs)" }, 0, 1);
        AddLimitCell(limits, new TextBlock { Text = "최대 (µs)" }, 0, 2);
        AddLimitCell(limits, new TextBlock { Text = "초기 (µs)" }, 0, 3);
        AddLimitCell(limits, new TextBlock { Text = "최대 속도 (µs/s)" }, 0, 4);
        var minimum = new TextBox[6];
        var maximum = new TextBox[6];
        var initial = new TextBox[6];
        var speed = new TextBox[6];
        for (var joint = 0; joint < 6; joint++)
        {
            var label = joint == 5 ? "M6 · 집게" : $"M{joint + 1}";
            var limit = station.Motion.Limits[joint];
            minimum[joint] = MotorNumberBox(limit.MinUs, $"{label} 최소 펄스");
            maximum[joint] = MotorNumberBox(limit.MaxUs, $"{label} 최대 펄스");
            initial[joint] = MotorNumberBox(limit.InitialUs, $"{label} 초기 펄스");
            speed[joint] = MotorNumberBox(limit.MaxUsPerSecond, $"{label} 최대 펄스 속도");
            AddLimitCell(limits, new TextBlock { Text = label }, joint + 1, 0);
            AddLimitCell(limits, minimum[joint], joint + 1, 1);
            AddLimitCell(limits, maximum[joint], joint + 1, 2);
            AddLimitCell(limits, initial[joint], joint + 1, 3);
            AddLimitCell(limits, speed[joint], joint + 1, 4);
        }
        motion.Children.Add(limits);
        Editor.Note(motion, "초기 펄스는 최소와 최대 사이여야 합니다. 연속 조그 속도는 축별 최대 속도를 따릅니다.");
        var descriptions = new Grid { Margin = new Thickness(12, 6, 12, 4) };
        tabs.Items.Add(new TabItem { Header = "모터 별칭·방향", Content = descriptions });
        for (var column = 0; column < 4; column++)
            descriptions.ColumnDefinitions.Add(new() { Width = new GridLength(column == 0 ? 0.4 : 1, GridUnitType.Star) });
        var headers = new[] { "모터", "별칭", "펄스 증가 메모", "펄스 감소 메모" };
        for (var column = 0; column < headers.Length; column++)
            AddLimitCell(descriptions, new TextBlock { Text = headers[column] }, 0, column);
        var notes = new TextBox[6, 3];
        for (var axis = 0; axis < 6; axis++)
        {
            var motor = station.Motors[axis];
            var values = new[] { motor.Alias, motor.Increase, motor.Decrease };
            AddLimitCell(descriptions, new TextBlock { Text = $"M{axis + 1}" }, axis + 1, 0);
            for (var column = 0; column < values.Length; column++)
            {
                var note = new TextBox { Text = values[column], MaxLength = 80, MinHeight = 26 };
                AutomationProperties.SetName(note, $"M{axis + 1} {headers[column + 1]}");
                notes[axis, column] = note;
                AddLimitCell(descriptions, note, axis + 1, column + 1);
            }
        }

        var gripper = new StackPanel { Margin = new Thickness(12) };
        tabs.Items.Add(new TabItem { Header = "집게", Content = gripper });
        var gripperOpen = NumberBox(station.Gripper.OpenUs);
        var gripperClose = NumberBox(station.Gripper.CloseUs);
        Editor.Field(gripper, "열기 펄스 (µs)", gripperOpen);
        Editor.Field(gripper, "닫기 펄스 (µs)", gripperClose);
        Editor.Note(gripper, "초기 자세 옆의 집게 버튼에서 사용합니다. M6 최소·최대 범위 안에서 설정하세요.");
        Editor.Note(gripper, "버튼 이동에는 단계 조절 시간과 M6 최대 속도가 적용됩니다.");

        SettingsEdit? result = null;
        dialog.Accept(() =>
        {
            if (secret.Password.Length > 0 && !StationSettings.ValidToken(secret.Password))
                throw new TeachingException("SETTINGS", "연결 토큰은 영문·숫자·밑줄·하이픈 16~64자입니다.");
            var configuredLimits = new JointLimit[6];
            for (var joint = 0; joint < 6; joint++)
            {
                var label = $"M{joint + 1}";
                var min = Integer(minimum[joint].Text, MotionSettings.MinPulseUs, MotionSettings.MaxPulseUs, $"{label} 최소 펄스");
                var max = Integer(maximum[joint].Text, min, MotionSettings.MaxPulseUs, $"{label} 최대 펄스");
                var start = Integer(initial[joint].Text, min, max, $"{label} 초기 펄스");
                configuredLimits[joint] = new(min, max, start,
                    Integer(speed[joint].Text, 1, MotionSettings.MaxSpeedUsPerSecond, $"{label} 최대 속도"));
            }
            var value = new StationSettings
            {
                Host = host.Text.Trim(),
                ControlPort = Integer(control.Text, 1, 65535, "제어 포트"),
                CameraPort = Integer(camera.Text, 1, 65535, "영상 포트"),
                Motion = new MotionSettings(configuredLimits, Integer(stepMs.Text, 100, 60000, "단계 조절 시간"),
                    Integer(initMs.Text, 100, 60000, "초기 자세 이동 시간")),
                Vision = station.Vision,
                Gripper = new GripperSettings(
                    Integer(gripperOpen.Text, configuredLimits[5].MinUs, configuredLimits[5].MaxUs, "집게 열기 펄스"),
                    Integer(gripperClose.Text, configuredLimits[5].MinUs, configuredLimits[5].MaxUs, "집게 닫기 펄스")),
                Motors = Enumerable.Range(0, 6).Select(axis => new MotorDescription(
                    notes[axis, 0].Text.Trim(), notes[axis, 1].Text.Trim(), notes[axis, 2].Text.Trim())).ToArray(),
            };
            value.Validate();
            result = new(value, secret.Password);
        });
        dialog.ShowDialog();
        return result;
    }

    public static VisionOptions? EditVision(Window owner, VisionOptions current, int? width, int? height)
    {
        var dialog = new Editor(owner, "검출 및 자동 매칭 설정", 435);
        var detector = new ComboBox
        {
            ItemsSource = new[] { "원", "흰색 기어", "원 (보간 시험)" },
            SelectedIndex = current.DetectWhiteGear ? 1 : current.InterpolateCircles ? 2 : 0,
        };
        dialog.Field("검출 대상", detector);
        var min = NumberBox(current.MinRadius);
        var max = NumberBox(current.MaxRadius);
        var circleFields = new StackPanel();
        Editor.Field(circleFields, "최소 반지름 (px)", min);
        Editor.Field(circleFields, "최대 반지름 (px)", max);
        Editor.Note(circleFields, "내부 구멍이 잡히면 최소 반지름을 바깥쪽 원에 맞추세요.");
        Editor.Note(circleFields, "저장 위치 사이를 시험하려면 ‘원 (보간 시험)’을 선택하고 자동 매칭을 켜세요.");
        dialog.Add(circleFields);
        var threshold = NumberBox(current.WhiteThreshold);
        var minArea = NumberBox(current.MinWhiteArea);
        var maxArea = NumberBox(current.MaxWhiteArea);
        var gearFields = new StackPanel();
        Editor.Field(gearFields, "밝기 기준 (1~255)", threshold);
        Editor.Field(gearFields, "최소 면적 (px²)", minArea);
        Editor.Field(gearFields, "최대 면적 (px²)", maxArea);
        Editor.Note(gearFields, "어두운 배경에서 밝은 기어를 찾습니다. 자동 매칭을 켜면 저장 위치 사이의 자세를 계산합니다.");
        dialog.Add(gearFields);
        void ShowDetectorFields()
        {
            var white = detector.SelectedIndex == 1;
            gearFields.Visibility = white ? Visibility.Visible : Visibility.Collapsed;
            circleFields.Visibility = white ? Visibility.Collapsed : Visibility.Visible;
        }
        detector.SelectionChanged += (_, _) => ShowDetectorFields();
        ShowDetectorFields();
        var full = new CheckBox { Content = "전체 영상에서 찾기", IsChecked = current.RoiWidth == 0,
            Margin = new Thickness(0, 5, 0, 6) };
        var x = NumberBox(current.RoiX);
        var y = NumberBox(current.RoiY);
        var w = NumberBox(current.RoiWidth > 0 ? current.RoiWidth : width ?? 640);
        var h = NumberBox(current.RoiHeight > 0 ? current.RoiHeight : height ?? 480);
        dialog.Add(full);
        var roi = new StackPanel();
        Editor.Field(roi, "왼쪽 X (px)", x);
        Editor.Field(roi, "위쪽 Y (px)", y);
        Editor.Field(roi, "영역 너비 (px)", w);
        Editor.Field(roi, "영역 높이 (px)", h);
        roi.IsEnabled = full.IsChecked != true;
        full.Checked += (_, _) => roi.IsEnabled = false;
        full.Unchecked += (_, _) => roi.IsEnabled = true;
        dialog.Add(roi);
        if (width is not null && height is not null)
            dialog.Note($"현재 영상 {width}×{height}px · 왼쪽 위가 (0, 0)입니다.");
        var setup = new TextBox { Text = current.CameraSetup, MaxLength = 80 };
        var tolerance = NumberBox(current.MatchTolerancePixels);
        dialog.Field("카메라 설치 프로필", setup);
        dialog.Field("매칭 허용 오차 (px)", tolerance);
        dialog.Note("실제 카메라는 설치 이름을 입력하세요. 카메라 위치나 렌즈·크롭 설정을 바꾸면 새 이름을 사용하고 좌표를 다시 등록하세요.");
        VisionOptions? result = null;
        dialog.Accept(() =>
        {
            var white = detector.SelectedIndex == 1;
            var radiusLimit = Math.Min(width ?? 4096, height ?? 4096) / 2;
            if (!white && radiusLimit < 4)
                throw new TeachingException("VISION", "이 영상은 원 검출에 필요한 크기보다 작습니다. 카메라 해상도를 높이세요.");
            var entireFrame = full.IsChecked == true;
            var value = current with
            {
                MinRadius = white ? current.MinRadius : Integer(min.Text, 4, radiusLimit, "최소 반지름"),
                MaxRadius = white ? current.MaxRadius : Integer(max.Text, 4, radiusLimit, "최대 반지름"),
                RoiX = entireFrame ? 0 : Integer(x.Text, 0, 4095, "왼쪽 X"),
                RoiY = entireFrame ? 0 : Integer(y.Text, 0, 4095, "위쪽 Y"),
                RoiWidth = entireFrame ? 0 : Integer(w.Text, 1, 4096, "영역 너비"),
                RoiHeight = entireFrame ? 0 : Integer(h.Text, 1, 4096, "영역 높이"),
                CameraSetup = setup.Text.Trim(),
                MatchTolerancePixels = Integer(tolerance.Text, 0, CameraMatcher.MaximumTolerancePixels, "매칭 허용 오차"),
                DetectWhiteGear = white,
                InterpolateCircles = detector.SelectedIndex == 2,
                WhiteThreshold = white ? Integer(threshold.Text, 1, 255, "밝기 기준") : current.WhiteThreshold,
                MinWhiteArea = white ? Integer(minArea.Text, 1, VisionOptions.MaximumWhiteArea, "최소 면적") : current.MinWhiteArea,
                MaxWhiteArea = white ? Integer(maxArea.Text, 1, VisionOptions.MaximumWhiteArea, "최대 면적") : current.MaxWhiteArea,
            };
            value.Validate();
            if (width is int imageWidth && height is int imageHeight)
                value.RegionFor(imageWidth, imageHeight);
            result = value;
        });
        dialog.ShowDialog();
        return result;
    }

    public static void ShowHelp(Window owner)
    {
        var dialog = new Editor(owner, "로봇팔 티칭 도움말", 630);
        dialog.Section("연결과 초기 자세");
        dialog.Note("실제 장비는 Pi 주소와 토큰을 설정한 뒤 연결하세요. 장비 없이 시험하려면 시뮬레이션을 선택하세요.");
        dialog.Note("초기 자세를 누르면 모터별 설정 펄스를 출력합니다. 처음에는 실제 자세를 알 수 없어 갑자기 움직일 수 있습니다. 움직일 공간을 확인한 뒤 누르세요.");
        dialog.Section("모터 조절");
        dialog.Note("모터 행을 클릭하면 해당 모터가 선택됩니다. 단계 조절은 모터 조절 영역에서 ↑ / ↓를 한 번 누르거나 해당 모터의 − / +를 클릭합니다.");
        dialog.Note("연속 조그는 모터 행을 클릭하거나 1–6으로 모터를 선택합니다. ↑ / ↓를 짧게 눌렀다 놓으면 1µs, 약 0.25초 이상 누르면 연속으로 조절합니다. − / +는 누르고 있는 동안 조그합니다.");
        dialog.Note("키나 버튼을 놓거나 포커스를 잃으면 연속 조그가 끝납니다. 두 방향을 함께 눌렀다면 둘 다 놓고 다시 누르세요.");
        dialog.Section("기어 위치와 자세");
        dialog.Note("화면을 고정하고 원을 검출한 뒤 후보를 선택하세요. 영상에서 중심을 직접 클릭할 수도 있습니다. 위치 추가를 누르면 원본 좌표와 이미지 크기를 저장합니다.");
        dialog.Note("순서 기록에서 잡기 직전 → 집게 닫기 → 중간 위치 → 내려놓을 위치 → 집게 열기를 각각 기록합니다. 필요한 자세는 중간에 더 기록할 수 있습니다.");
        dialog.Note("저장할 때 집기 마지막과 경유 마지막을 선택합니다. 전체 시험은 저장한 순서로 진행하며 경유 중에는 집기 완료 시의 M6 명령값을 유지합니다.");
        dialog.Note("카메라 위치나 해상도를 바꾸면 저장 좌표를 다시 확인하세요. 실행 버튼은 기록한 모터 자세를 재생합니다.");
        dialog.Section("실행과 정지");
        dialog.Note("정지 또는 Esc를 누르면 현재 명령 출력을 유지합니다. 정지 해제를 눌러 다시 조작할 수 있습니다. 물리적 비상정지는 별도의 전원 차단 수단입니다.");
        dialog.Note("명령 펄스는 서보에 보낸 값입니다. 이동 완료는 명령 출력 완료를 뜻합니다. 실제 관절 도달을 확인할 센서는 없습니다.");
        dialog.CloseOnly();
        dialog.ShowDialog();
    }

    public static void ShowLog(Window owner, Func<string> readLog)
    {
        var dialog = new Editor(owner, "모터 통신 로그", 740);
        var text = new TextBox
        {
            IsReadOnly = true,
            Text = readLog(),
            VerticalContentAlignment = VerticalAlignment.Top,
            Height = Math.Clamp(owner.ActualHeight - 170, 180, 380),
            FontFamily = new FontFamily("Consolas, Malgun Gothic"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        dialog.Add(text);
        dialog.AddSecondary("새로 고침", () => text.Text = readLog());
        dialog.AddSecondary("CSV 내보내기", () =>
        {
            var file = new SaveFileDialog
            {
                FileName = "모터-통신-로그.csv", Filter = "CSV 파일 (*.csv)|*.csv", DefaultExt = ".csv",
            };
            if (file.ShowDialog(dialog) == true)
            {
                try
                {
                    File.WriteAllText(file.FileName, readLog(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                    dialog.Status("통신 로그를 저장했습니다.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    dialog.Status("로그를 저장할 수 없습니다. 대상 경로의 쓰기 권한을 확인하세요.");
                }
            }
        });
        dialog.CloseOnly();
        dialog.ShowDialog();
    }

    private static void AddSettingColumn(Grid grid, int column, string label, Control field)
    {
        var stack = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 6, 0, 0, 0) };
        AutomationProperties.SetName(field, label);
        stack.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) });
        stack.Children.Add(field);
        Grid.SetColumn(stack, column);
        grid.Children.Add(stack);
    }

    private static void AddLimitCell(Grid grid, FrameworkElement element, int row, int column)
    {
        if (row == grid.RowDefinitions.Count)
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        element.Margin = new Thickness(column == 0 ? 0 : 6, 0, 0, 3);
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static TextBox NumberBox(int number) => new()
        { Text = number.ToString(CultureInfo.InvariantCulture), MaxLength = 7 };

    private static TextBox MotorNumberBox(int value, string label)
    {
        var field = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), MaxLength = 4, MinHeight = 24 };
        AutomationProperties.SetName(field, label);
        return field;
    }

    internal static string Name(string text)
    {
        text = text.Trim();
        if (text.Length is < 1 or > 80 || text.Any(char.IsControl))
            throw new TeachingException("NAME", "이름을 1~80자로 입력하세요.");
        return text;
    }

    private static int Integer(string text, int min, int max, string field)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number < min || number > max)
            throw new TeachingException("INPUT", $"{field} 값을 {min}~{max} 사이의 정수로 입력하세요.");
        return number;
    }

    private sealed class Editor : Window
    {
        private readonly StackPanel body = new();
        private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly StackPanel secondary = new() { Orientation = Orientation.Horizontal };
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        public Editor(Window owner, string title, double width)
        {
            Owner = owner;
            Title = title;
            Width = width;
            MaxHeight = Math.Max(380, Math.Min(owner.ActualHeight - 28, 700));
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FontFamily = (FontFamily)owner.FindResource("UiFont");
            FontSize = 13;
            Foreground = (Brush)owner.FindResource("Ink");
            Background = (Brush)owner.FindResource("Surface");
            UseLayoutRounding = true;
            var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };
            Content = root;
            var heading = new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(heading, Dock.Top);
            root.Children.Add(heading);
            var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(bottom, Dock.Bottom);
            status.Foreground = (Brush)owner.FindResource("Red");
            status.Margin = new Thickness(0, 0, 0, 7);
            bottom.Children.Add(status);
            var bar = new DockPanel();
            DockPanel.SetDock(secondary, Dock.Left);
            bar.Children.Add(secondary);
            bar.Children.Add(actions);
            bottom.Children.Add(bar);
            root.Children.Add(bottom);
            root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }

        public void Add(UIElement element) => body.Children.Add(element);

        public void Field(string label, Control control) => Field(body, label, control);

        public static void Field(Panel panel, string label, Control control)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(118) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 6, 0) });
            AutomationProperties.SetName(control, label);
            Grid.SetColumn(control, 1);
            row.Children.Add(control);
            panel.Children.Add(row);
        }

        public void Note(string text) => Note(body, text);

        public static void Note(Panel panel, string text) =>
            panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });

        public void Section(string title) => Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold,
            FontSize = 15, Margin = new Thickness(0, 8, 0, 3) });

        public void AddSecondary(string label, Action action)
        {
            var button = new Button { Content = label, MinWidth = 68, Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => action();
            secondary.Children.Add(button);
        }

        public void Status(string message)
        {
            status.Text = message;
            status.Visibility = Visibility.Visible;
        }

        public Button Accept(Action action, string label = "적용")
        {
            var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 66 };
            var save = new Button { Content = label, IsDefault = true, MinWidth = 72, Margin = new Thickness(6, 0, 0, 0),
                Style = (Style)FindResource("PrimaryButton") };
            save.Click += (_, _) =>
            {
                try { action(); DialogResult = true; }
                catch (TeachingException ex) { Status(ex.Message); }
            };
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            return save;
        }

        public void CloseOnly() => actions.Children.Add(new Button { Content = "닫기", IsCancel = true, MinWidth = 72 });
    }
}
