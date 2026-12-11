using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Teaching.App;

public partial class MainWindow
{
    private async void SupplyHistory_Click(object sender, RoutedEventArgs e)
    {
        if (batchRun is not null) { Feedback("시험이 끝나면 공급 기록을 볼 수 있습니다."); return; }
        var path = Path.Combine(paths.Directory, "supply-runs");
        var profile = CurrentCameraProfile;
        var projectFile = projectPath;
        var frame = shownCamera;
        try
        {
            var entries = await Task.Run(() =>
            {
                var list = new List<(string Folder, SupplyReport Row)>();
                if (!Directory.Exists(path)) return list;
                foreach (var file in Directory.EnumerateFiles(path, "attempt.json", SearchOption.AllDirectories))
                {
                    var row = JsonSerializer.Deserialize<SupplyReport>(File.ReadAllText(file));
                    if (row is null || row.Project != projectFile || profile is not null && profile != row.Profile ||
                        frame is not null && (row.Point.Width != frame.Image.PixelWidth || row.Point.Height != frame.Image.PixelHeight)) continue;
                    list.Add((Path.GetDirectoryName(file)!, row));
                }
                return list.OrderByDescending(e => e.Row.Started).ToList();
            });
            if (closing || batchRun is not null) return;
            var panel = new DockPanel { Margin = new Thickness(14) };
            var map = new UniformGrid { Rows = 4, Columns = 5 };
            DockPanel.SetDock(map, Dock.Top);
            panel.Children.Add(map);
            var title = new TextBlock { Text = "칸별 공급 완료 / 시도 · 칸을 누르면 해당 위치의 기록을 볼 수 있습니다.", Margin = new Thickness(0, 8, 0, 8) };
            DockPanel.SetDock(title, Dock.Top);
            panel.Children.Add(title);
            title.Text += $"\n공급 완료 {entries.Count(e => e.Row.Outcome == "투입 감지·왕복 시간 종료")} / 전체 시도 {entries.Count}건";
            var rows = new ListBox { Height = 155, DisplayMemberPath = "Content" };
            DockPanel.SetDock(rows, Dock.Top);
            panel.Children.Add(rows);
            var photos = new UniformGrid { Columns = 2, Rows = 1 };
            panel.Children.Add(photos);
            rows.SelectionChanged += (_, _) =>
            {
                photos.Children.Clear();
                if (rows.SelectedItem is not ListBoxItem { Tag: string folder }) return;
                foreach (var (name, caption) in new[] { ("before.jpg", "집기 전"), ("after.jpg", "판정 시점") })
                {
                    var photo = Path.Combine(folder, name);
                    if (!File.Exists(photo)) continue;
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = new Uri(photo);
                    bitmap.EndInit();
                    var box = new DockPanel();
                    var label = new TextBlock { Text = caption };
                    DockPanel.SetDock(label, Dock.Top);
                    box.Children.Add(label);
                    box.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform });
                    photos.Children.Add(box);
                }
            };
            for (int i = 0; i < 20; i++)
            {
                var cell = entries.Where(e => e.Row.Point.X * 5 / e.Row.Point.Width +
                    5 * (e.Row.Point.Y * 4 / e.Row.Point.Height) == i).ToList();
                var completed = cell.Count(e => e.Row.Outcome == "투입 감지·왕복 시간 종료");
                var button = new Button { Content = cell.Count == 0 ? "자료 없음" : $"{completed} / {cell.Count}", Margin = new Thickness(2),
                    Background = Brushes.WhiteSmoke };
                button.Click += (_, _) => { rows.Items.Clear(); foreach (var (folder, row) in cell)
                    rows.Items.Add(new ListBoxItem { Content = $"{row.Started:MM-dd HH:mm:ss}   기어 {row.Gear}   시도 {row.Attempt}   ({row.Point.X}, {row.Point.Y})   {row.Outcome}", Tag = folder, ToolTip = row.Detail });
                    if (rows.Items.Count > 0) rows.SelectedIndex = 0; };
                map.Children.Add(button);
            }
            new Window { Title = $"공급 이력 · {entries.Count}건", Owner = this, Width = 800, Height = 610,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel }.ShowDialog();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Feedback("시험 이력 파일을 읽을 수 없습니다.", warning: true); }
    }
}
