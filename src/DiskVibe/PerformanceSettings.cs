using System.IO;
using System.Text.Json;

namespace DiskVibe;

internal sealed record PerformanceSettings(bool MonitorPerformance = false)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskVibe", "performance.json");

    internal static PerformanceSettings Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<PerformanceSettings>(File.ReadAllText(path))
                ?? throw new InvalidDataException("The performance settings file is empty.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
