using System.IO;
using System.Text.Json;
using Teaching.Core;

namespace Teaching.App;

internal sealed record SupplyReport(Guid Session, int Gear, int Attempt, DateTimeOffset Started,
    string? Project, CameraProfile Profile, GearPoint Point, string Outcome, DateTimeOffset? Ended = null,
    DetectedCircle? Remaining = null, string? Detail = null, bool? Continuous = null,
    DateTimeOffset? CylinderStarted = null);

internal sealed class SupplyAttempt
{
    private readonly string folder;
    private SupplyReport report;
    private readonly Action<SupplyReport>? changed;
    private SupplyAttempt(string folder, SupplyReport report, Action<SupplyReport>? changed)
    { this.folder = folder; this.report = report; this.changed = changed; }

    internal static SupplyAttempt Begin(string directory, Guid session, int gear, string? project,
        CameraProfile profile, InterpolatedGearPlan plan, CameraFrame frame, IReadOnlyList<DetectedCircle> scene,
        bool? continuous = null, Action<SupplyReport>? changed = null)
    {
        var folder = Path.Combine(directory, "supply-runs", session.ToString("N"), $"{gear:D3}-1");
        Directory.CreateDirectory(folder);
        var entry = new SupplyAttempt(folder, new(session, gear, 1, DateTimeOffset.Now, project, profile, plan.Point,
            "미완료", Continuous: continuous), changed);
        File.WriteAllBytes(Path.Combine(folder, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            References = plan.References.Select(g => new { g.Id, g.Name, g.Point }), plan.Pickup, plan.Transit, plan.Dropoff,
            Objects = scene, frame.Sequence, frame.Epoch
        }));
        entry.Save();
        return entry;
    }

    internal void NoteCylinderStart()
    {
        report = report with { CylinderStarted = DateTimeOffset.Now };
        changed?.Invoke(report);
    }
    internal void Finish()
    {
        report = report with { Outcome = "투입 감지·왕복 시간 종료", Ended = DateTimeOffset.Now };
        Save();
    }
    internal void Interrupt(string reason)
    {
        report = report with { Ended = DateTimeOffset.Now, Detail = reason };
        Save();
    }
    private void Save()
    {
        var file = Path.Combine(folder, "attempt.json");
        File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(report));
        File.Move(file + ".tmp", file, true);
        changed?.Invoke(report);
    }
}
