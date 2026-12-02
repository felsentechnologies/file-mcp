using System.Text.Json;

namespace FileMCP.Core;

public sealed class SettingsStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Windows: %LOCALAPPDATA%\FileMCP\settings.json. Linux: $XDG_CONFIG_HOME/filemcp/settings.json
    /// (normally ~/.config/filemcp/settings.json). The API key is never stored here.
    /// </summary>
    public SettingsStore(string? directory = null)
    {
        var root = directory ?? FileMcpPlatform.ConfigDirectory;
        _path = Path.Combine(root, "settings.json");
    }

    public string FilePath => _path;
    public string ProjectsPath => Path.Combine(Path.GetDirectoryName(_path)!, "projects.json");

    public FileMcpSettings Load()
    {
        if (!File.Exists(_path)) return new FileMcpSettings();
        try
        {
            var settings = JsonSerializer.Deserialize<FileMcpSettings>(File.ReadAllText(_path), JsonOptions) ?? new FileMcpSettings();
            if (settings.Port is < 1 or > 65535) settings.Port = 8008;
            if (string.IsNullOrWhiteSpace(settings.Profile)) settings.Profile = "filemcp";
            if (string.IsNullOrWhiteSpace(settings.AllowedDirectory)) settings.AllowedDirectory = FileMcpPlatform.DefaultSharedDirectory;
            if (string.IsNullOrWhiteSpace(settings.HealthAddress)) settings.HealthAddress = "127.0.0.1:0";
            return settings;
        }
        catch (JsonException ex) { throw new FileMcpException("Could not read FileMCP settings: " + ex.Message); }
    }

    public void Save(FileMcpSettings settings) => Write(_path, settings);

    internal FileMcpProjectSettings[] LoadProjects()
    {
        using var lease = AcquireProjectsLock();
        if (File.Exists(ProjectsPath)) return ReadProjects();
        FileMcpProjectSettings[] migrated = [new(Guid.NewGuid(), "Default project", Load(), UsesLegacyCredential: true)];
        Write(ProjectsPath, migrated);
        return migrated;
    }

    private FileMcpProjectSettings[] ReadProjects()
    {
        try
        {
            var projects = JsonSerializer.Deserialize<FileMcpProjectSettings[]>(File.ReadAllText(ProjectsPath), JsonOptions);
            if (projects is not { Length: > 0 } || projects.Any(project => project is null || project.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(project.Name) || project.Settings is null) || projects.Select(project => project.Id).Distinct().Count() != projects.Length ||
                projects.Count(project => project.UsesLegacyCredential) > 1)
                throw new JsonException("Expected a project list with unique IDs and settings.");
            return projects;
        }
        catch (JsonException ex) { throw new FileMcpException("Could not read FileMCP projects: " + ex.Message); }
    }

    internal void SaveProjects(IEnumerable<FileMcpProjectSettings> expected, IEnumerable<FileMcpProjectSettings> updated)
    {
        using var lease = AcquireProjectsLock();
        if (!File.Exists(ProjectsPath) || !ReadProjects().SequenceEqual(expected))
            throw new FileMcpException("The project list changed in another FileMCP instance. Reopen FileMCP before saving changes.");
        Write(ProjectsPath, updated);
    }

    private FileStream AcquireProjectsLock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        try { return new FileStream(ProjectsPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new FileMcpException("Could not lock the project list: " + ex.Message); }
    }

    private static void Write<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path)!; Directory.CreateDirectory(directory);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions)); File.Move(temp, path, true); }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
    }
}
