using System.Text.Json;

namespace Raizen.Endpoint.Service;

/// <summary>
/// Persists a small JSON file to track in-progress updates.
/// If the agent restarts and finds a stale marker, the previous update attempt
/// failed — the service can decide whether to retry or report the failure.
/// Stored in %TEMP% so it survives MSI reinstalls.
/// </summary>
public sealed class UpdateMarker
{
    public string? PreviousVersion { get; set; }
    public string? TargetVersion { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public int AttemptCount { get; set; }

    private static readonly string MarkerPath = Path.Combine(
        Path.GetTempPath(), "raizen-update-marker.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static UpdateMarker? Load()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return null;
            var json = File.ReadAllText(MarkerPath);
            return JsonSerializer.Deserialize<UpdateMarker>(json, Opts);
        }
        catch
        {
            return null;
        }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(MarkerPath, JsonSerializer.Serialize(this, Opts));
        }
        catch
        {
            // Best effort — don't block the update over a marker write failure
        }
    }

    public static void Delete()
    {
        try { File.Delete(MarkerPath); } catch { }
    }
}
