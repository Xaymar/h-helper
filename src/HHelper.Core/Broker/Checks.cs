using System.Text.Json;

namespace HHelper.Core.Broker;

/// <summary>First-use verification checks (spec part 2, section 6).</summary>
public static class CheckIds
{
    public const string P1 = "P1", P2 = "P2";
    public const string F1 = "F1", F2 = "F2", F3 = "F3";
    public const string C1 = "C1";
    public const string B1 = "B1", B2 = "B2";
    public const string R1 = "R1", R2 = "R2";

    /// <summary>Checks that only read; they run automatically.</summary>
    public static readonly IReadOnlySet<string> ReadOnly = new HashSet<string> { P1, F1, B1, R1 };

    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>
    {
        [P1] = "Performance mode reads as a known value",
        [P2] = "Turbo takes effect (writes Turbo and Quiet, runs a 30 s load each, then restores)",
        [F1] = "Fan table and fan mode read as expected",
        [F2] = "Silent fan mode switches cleanly (Silent, then Auto, then restore)",
        [F3] = "A custom fan curve takes effect (30 s at the factory top speed, then restore)",
        [C1] = "The webcam bit turns the camera off and on (toggles it and back)",
        [B1] = "Forced-discharge flag is clear",
        [B2] = "Forced discharge works on AC (30 s on battery while plugged in, then back)",
        [R1] = "Keyboard lighting controller answers",
        [R2] = "Lighting speed and brightness parameters behave as expected (you watch the keyboard)",
    };
}

public sealed record CheckResult(string Id, bool Passed, string Detail, string? EcFirmware, DateTimeOffset At);

public interface ICheckStore
{
    IReadOnlyDictionary<string, CheckResult> Load();
    void Save(CheckResult result);
}

/// <summary>Check results on disk, per machine. Results only count for the EC firmware they were taken on.</summary>
public sealed class FileCheckStore(string path) : ICheckStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly object _lock = new();

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "H-Helper", "checks.json");

    public IReadOnlyDictionary<string, CheckResult> Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<Dictionary<string, CheckResult>>(File.ReadAllText(path), Options) ?? new();
            }
            catch (Exception e) when (e is IOException or JsonException) { }
            return new Dictionary<string, CheckResult>();
        }
    }

    public void Save(CheckResult result)
    {
        lock (_lock)
        {
            var all = new Dictionary<string, CheckResult>(Load()) { [result.Id] = result };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, Options));
            File.Move(tmp, path, overwrite: true);
        }
    }
}

public sealed class MemoryCheckStore : ICheckStore
{
    private readonly Dictionary<string, CheckResult> _items = new();
    public IReadOnlyDictionary<string, CheckResult> Load() { lock (_items) return new Dictionary<string, CheckResult>(_items); }
    public void Save(CheckResult result) { lock (_items) _items[result.Id] = result; }
}
