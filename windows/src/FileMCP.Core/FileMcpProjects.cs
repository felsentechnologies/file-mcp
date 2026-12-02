namespace FileMCP.Core;

public sealed record FileMcpProjectSettings(Guid Id, string Name, FileMcpSettings Settings, bool UsesLegacyCredential = false);

public sealed class FileMcpProject
{
    private const int MaxLogCharacters = 500_000;
    private string? _activeDirectory;

    internal FileMcpProject(FileMcpProjectSettings definition, string? profileDirectory = null)
    {
        Definition = definition;
        Runtime = new LocalMcpRuntime(profileDirectory);
        Credentials = ApiKeyStores.ForProject(definition.Id, definition.UsesLegacyCredential);
    }

    public FileMcpProjectSettings Definition { get; internal set; }
    public LocalMcpRuntime Runtime { get; }
    public IApiKeyStore Credentials { get; }
    public string LogText { get; private set; } = "";
    public string? SessionApiKey { get; set; }
    public bool HasSavedApiKey { get; set; }
    public bool IsActive => Runtime.State.Status is LocalMcpRuntimeStatus.Starting or LocalMcpRuntimeStatus.Running or LocalMcpRuntimeStatus.Stopping;
    public string SharedDirectory => IsActive && _activeDirectory is not null ? _activeDirectory : Definition.Settings.AllowedDirectory;

    public string DisplayName => $"{Definition.Name} · {Runtime.State.Status switch
    {
        LocalMcpRuntimeStatus.Starting => "Connecting",
        LocalMcpRuntimeStatus.Running => "Connected",
        LocalMcpRuntimeStatus.Stopping => "Disconnecting",
        LocalMcpRuntimeStatus.Failed => "Failed",
        _ => "Disconnected",
    }}";

    public Task StartAsync(string apiKey)
    {
        if (IsActive) return Task.CompletedTask;
        var settings = Definition.Settings;
        _activeDirectory = FileMcpPlatform.ExpandUserPath(settings.AllowedDirectory);
        return Runtime.StartAsync(new LocalMcpConfiguration(settings.TunnelId, apiKey, settings.Profile, checked((ushort)settings.Port),
            settings.AllowedDirectory, settings.HealthAddress, settings.GitUserName, settings.GitUserEmail, settings.EnableCommands));
    }

    // UI callers append on their dispatcher so the selected log can be displayed immediately.
    public void AppendLog(string text)
    {
        LogText += text;
        if (LogText.Length > MaxLogCharacters)
            LogText = "[...older log truncated...]\n" + LogText[^MaxLogCharacters..];
    }
}

public sealed class FileMcpProjects : IAsyncDisposable
{
    private readonly SettingsStore? _store;
    private readonly List<FileMcpProject> _projects;
    private readonly string? _profileDirectory;

    public FileMcpProjects(SettingsStore store) : this(store, null) { }

    internal FileMcpProjects(SettingsStore store, string? profileDirectory)
    {
        _store = store;
        _profileDirectory = profileDirectory;
        _projects = store.LoadProjects().Select(definition => new FileMcpProject(definition, profileDirectory)).ToList();
    }

    // Retain a usable window if the settings file cannot be opened, without replacing it.
    public FileMcpProjects()
    {
        _projects = [new FileMcpProject(new FileMcpProjectSettings(Guid.NewGuid(), "Default project", new FileMcpSettings()))];
    }

    public IReadOnlyList<FileMcpProject> Projects => _projects;

    public FileMcpProject Add()
    {
        var number = 1;
        while (_projects.Any(project => project.Definition.Name == $"Project {number}")) number++;
        var id = Guid.NewGuid();
        var settings = new FileMcpSettings { Profile = $"filemcp-{id:N}", Port = 0, AllowedDirectory = "" };
        var project = new FileMcpProject(new FileMcpProjectSettings(id, $"Project {number}", settings), _profileDirectory);
        Persist(_projects.Select(current => current.Definition).Append(project.Definition));
        _projects.Add(project);
        return project;
    }

    public void Validate(FileMcpProject project, string name, FileMcpSettings settings)
    {
        if (_store is null) throw new FileMcpException("Restart FileMCP after repairing its settings to save projects.");
        if (string.IsNullOrWhiteSpace(name)) throw new FileMcpException("Enter a project name.");
        var healthAddress = LocalMcpRuntime.NormalizeHealthAddress(settings.HealthAddress);
        foreach (var other in _projects.Where(other => other != project))
        {
            var otherSettings = other.Definition.Settings;
            if (settings.TunnelId.Length != 0 && settings.TunnelId == otherSettings.TunnelId)
                throw new FileMcpException($"The tunnel is already assigned to {other.Definition.Name}.");
            if (FileMcpPlatform.PathComparer.Equals(settings.Profile, otherSettings.Profile))
                throw new FileMcpException($"The tunnel profile is already assigned to {other.Definition.Name}.");
            if (settings.Port != 0 && settings.Port == otherSettings.Port)
                throw new FileMcpException($"MCP port {settings.Port} is already assigned to {other.Definition.Name}.");
            if (healthAddress is not null && !healthAddress.EndsWith(":0", StringComparison.Ordinal) &&
                healthAddress == LocalMcpRuntime.NormalizeHealthAddress(otherSettings.HealthAddress))
                throw new FileMcpException($"The health listener is already assigned to {other.Definition.Name}.");
        }
    }

    public void Save(FileMcpProject project, string name, FileMcpSettings settings)
    {
        Validate(project, name, settings);
        var definition = project.Definition with { Name = name, Settings = settings };
        Persist(_projects.Select(current => current == project ? definition : current.Definition));
        project.Definition = definition;
    }

    public async Task RemoveAsync(FileMcpProject project)
    {
        if (!_projects.Contains(project)) throw new FileMcpException("The project has already been removed.");
        if (_projects.Count <= 1) throw new FileMcpException("Keep at least one project.");
        if (project.IsActive) throw new FileMcpException("Disconnect this project before removing it.");
        Persist(_projects.Where(current => current != project).Select(current => current.Definition));
        _projects.Remove(project);
        await project.Runtime.DisposeAsync().ConfigureAwait(false);
    }

    public Task ShutdownAsync() => Task.WhenAll(_projects.Select(project => Task.Run(project.Runtime.ShutdownAsync)));

    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(_projects.Select(project => Task.Run(() => project.Runtime.DisposeAsync().AsTask()))).ConfigureAwait(false);

    private void Persist(IEnumerable<FileMcpProjectSettings> settings)
    {
        if (_store is null) throw new FileMcpException("Restart FileMCP after repairing its settings to save projects.");
        _store.SaveProjects(_projects.Select(current => current.Definition), settings);
    }
}
