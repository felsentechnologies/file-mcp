using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FileMCP.Core;

namespace FileMCP.Linux;

public partial class MainWindow : Window
{
    private readonly SettingsStore _settingsStore = new();
    private readonly FileMcpProjects _projects;
    private readonly Dictionary<FileMcpProject, ComboBoxItem> _projectItems = [];
    private readonly Action _shutdown;
    private readonly string? _settingsLoadError;
    private FileMcpProject _selected = null!;
    private bool _busy;
    private bool _quitting;
    private bool _backgroundNoticeShown;
    private bool _trayAvailable;

    /// <summary>Raised with (status text, tray connect label, connect enabled) whenever the runtime state changes.</summary>
    internal event Action<string, string, bool>? RuntimeStatusChanged;

    // Used by the XAML previewer only.
    public MainWindow() : this(() => { }) { }

    public MainWindow(Action shutdown)
    {
        InitializeComponent();
        _shutdown = shutdown;
        _projects = LoadProjectsSafely(out _settingsLoadError);
        foreach (var project in _projects.Projects) AddProjectItem(project);
        ProjectPicker.SelectedIndex = 0;
        Closing += OnClosing;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Opened += async (_, _) =>
        {
            if (_settingsLoadError is not null) await ShowErrorAsync(_settingsLoadError);
        };
        TrayAvailable = false;
    }

    /// <summary>Set once the StatusNotifier host check completes.</summary>
    internal bool TrayAvailable
    {
        get => _trayAvailable;
        set
        {
            _trayAvailable = value;
            CloseHintText.Text = value
                ? "Closing the window keeps FileMCP running in the system tray."
                : "Closing the window while connected keeps FileMCP running in the background; launch FileMCP again to reopen it.";
        }
    }

    private FileMcpProjects LoadProjectsSafely(out string? error)
    {
        error = null;
        try { return new FileMcpProjects(_settingsStore); }
        catch (Exception ex)
        {
            error = ex.Message;
            return new FileMcpProjects();
        }
    }

    private void AddProjectItem(FileMcpProject project)
    {
        var item = new ComboBoxItem { Content = project.DisplayName, Tag = project };
        _projectItems.Add(project, item);
        ProjectPicker.Items.Add(item);
        project.Runtime.Log += text => Dispatcher.UIThread.Post(() =>
        {
            project.AppendLog(text);
            if (project == _selected) ShowProjectLog();
        });
        project.Runtime.StateChanged += _ => Dispatcher.UIThread.Post(() =>
        {
            item.Content = project.DisplayName;
            if (project == _selected && !_quitting) UpdateRuntimeState(project.Runtime.State, reportFailure: true);
            else if (!_quitting) UpdateTrayStatus();
        });
    }

    private void ProjectPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProjectPicker.SelectedItem is not ComboBoxItem { Tag: FileMcpProject project }) return;
        _selected = project;
        ProjectNameBox.Text = project.Definition.Name;
        ApiKeyBox.Text = "";
        ApplySettings(project.Definition.Settings);
        UpdateProjectDirectory();
        UpdateRuntimeState(project.Runtime.State);
        ShowProjectLog();
        ApiKeyStatusText.Text = "Checking keyring…";
        DeleteApiKeyButton.IsEnabled = false;
        _ = RefreshApiKeyStatusAsync(project);
    }

    private void AddProject_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var project = _projects.Add();
            AddProjectItem(project);
            ProjectPicker.SelectedItem = _projectItems[project];
            MainTabs.SelectedItem = SettingsTab;
            ProjectNameBox.Focus();
            ProjectNameBox.SelectAll();
        }
        catch (Exception ex) { _ = ShowErrorAsync(ex.Message); }
    }

    private async void RemoveProject_Click(object? sender, RoutedEventArgs e)
    {
        var project = _selected;
        SetBusy(true);
        try
        {
            if (!await MessageDialog.ConfirmAsync(this, "Remove project", $"Remove the project {project.Definition.Name} from FileMCP?", "Remove")) return;
            await _projects.RemoveAsync(project);
            var item = _projectItems[project];
            _projectItems.Remove(project);
            ProjectPicker.Items.Remove(item);
            if (ProjectPicker.SelectedItem is null) ProjectPicker.SelectedIndex = 0;
            if (!project.Definition.UsesLegacyCredential && project.HasSavedApiKey) await Task.Run(project.Credentials.DeleteApiKey);
        }
        catch (Exception ex) { await ShowErrorAsync(ex.Message); }
        finally { SetBusy(false); }
    }

    private void ApplySettings(FileMcpSettings settings)
    {
        TunnelIdBox.Text = settings.TunnelId;
        ProfileBox.Text = settings.Profile;
        PortBox.Text = settings.Port.ToString();
        DirectoryBox.Text = settings.AllowedDirectory;
        HealthAddressBox.Text = settings.HealthAddress;
        GitNameBox.Text = settings.GitUserName;
        GitEmailBox.Text = settings.GitUserEmail;
        EnableCommandsCheckBox.IsChecked = settings.EnableCommands;
    }

    private static string Text(TextBox box) => (box.Text ?? "").Trim();

    private async Task RefreshApiKeyStatusAsync(FileMcpProject project)
    {
        string? problem = null;
        var credentials = (SecretServiceCredentialStore)project.Credentials;
        try { project.HasSavedApiKey = await Task.Run(() => credentials.ReadApiKeyOrNull() is not null); }
        catch (Exception ex) { project.HasSavedApiKey = false; problem = ex.Message; }

        if (problem is not null) project.AppendLog("Secret Service: " + problem + "\n");
        if (project != _selected || _quitting) return;

        ApiKeyStatusText.Text = project.HasSavedApiKey
            ? "API key is saved in the Secret Service keyring"
            : project.SessionApiKey is not null
                ? "API key is kept in memory for this session only"
                : problem is not null ? "Keyring unavailable — see Logs" : "No API key is saved";
        DeleteApiKeyButton.IsEnabled = project.HasSavedApiKey || project.SessionApiKey is not null;
        ShowProjectLog();
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e) => await ToggleConnectionAsync();

    internal async Task ToggleConnectionAsync()
    {
        if (_busy || _quitting) return;
        var project = _selected;
        var runtime = project.Runtime;
        var status = runtime.State.Status;
        if (status is LocalMcpRuntimeStatus.Running or LocalMcpRuntimeStatus.Starting)
        {
            await Task.Run(runtime.StopAsync);
            return;
        }
        if (status == LocalMcpRuntimeStatus.Stopping) return;

        SetBusy(true);
        Task? startup = null;
        try
        {
            if (!await ValidateConnectionAsync() || !await ValidateSettingsAsync()) return;
            var settings = ReadSettings() with { TunnelId = Text(TunnelIdBox) };
            var name = Text(ProjectNameBox);
            _projects.Validate(project, name, settings);
            var apiKey = await ResolveApiKeyAsync(project);
            if (apiKey is null || _quitting) return;
            SaveProject(settings, name);
            startup = project.StartAsync(apiKey);
        }
        catch (Exception ex) { await ShowErrorAsync(ex.Message); }
        finally { SetBusy(false); }
        if (startup is not null) await startup;
    }

    /// <summary>
    /// Saves a newly typed key in the keyring. If no Secret Service is usable, the key is kept in memory for this
    /// session only — it is never written to settings.json or any other file.
    /// </summary>
    private async Task<string?> ResolveApiKeyAsync(FileMcpProject project)
    {
        var typed = Text(ApiKeyBox);
        if (typed.Length > 0)
        {
            await StoreTypedApiKeyAsync(project, typed);
            return typed;
        }
        if (project.SessionApiKey is not null) return project.SessionApiKey;
        try
        {
            return await Task.Run(project.Credentials.ReadApiKey);
        }
        catch (Exception ex)
        {
            MainTabs.SelectedItem = ConnectionTab;
            await ShowErrorAsync(ex.Message);
            return null;
        }
    }

    private async Task StoreTypedApiKeyAsync(FileMcpProject project, string typed)
    {
        ApiKeyBox.Text = "";
        try
        {
            await Task.Run(() => project.Credentials.SaveApiKey(typed));
            project.SessionApiKey = null;
            AppendLog("Runtime API key saved in the Secret Service keyring.\n");
        }
        catch (Exception ex)
        {
            project.SessionApiKey = typed;
            AppendLog("WARNING: could not save the API key in the keyring; it is kept in memory for this session only.\n");
            await ShowErrorAsync("The API key could not be saved in the Secret Service keyring:\n\n" + ex.Message +
                "\n\nFileMCP will keep it in memory for this session only. It is never written to disk.");
        }
        await RefreshApiKeyStatusAsync(project);
    }

    private async void SaveConnection_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var project = _selected;
        SetBusy(true);
        try
        {
            if (!await ValidateConnectionAsync()) return;
            var definition = project.Definition;
            var settings = definition.Settings with { TunnelId = Text(TunnelIdBox) };
            _projects.Validate(project, definition.Name, settings);
            var typed = Text(ApiKeyBox);
            if (typed.Length > 0) await StoreTypedApiKeyAsync(project, typed);
            SaveProject(settings, definition.Name);
            AppendLog("Connection settings saved.\n");
            if (project.IsActive) AppendLog("Changes will take effect the next time the tunnel starts.\n");
        }
        catch (Exception ex) { await ShowErrorAsync(ex.Message); }
        finally { SetBusy(false); }
    }

    private async void SaveSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ValidateSettingsAsync()) return;
        try
        {
            SaveProject(ReadSettings(), Text(ProjectNameBox));
            AppendLog("Project settings saved.\n");
            if (_selected.IsActive) AppendLog("Changes will take effect the next time the tunnel starts.\n");
        }
        catch (Exception ex) { await ShowErrorAsync(ex.Message); }
    }

    private async void DeleteApiKey_Click(object? sender, RoutedEventArgs e)
    {
        var project = _selected;
        SetBusy(true);
        try
        {
            project.SessionApiKey = null;
            ApiKeyBox.Text = "";
            await Task.Run(project.Credentials.DeleteApiKey);
            AppendLog("Runtime API key deleted.\n");
        }
        catch (Exception ex) { await ShowErrorAsync(ex.Message); }
        finally { SetBusy(false); }
        await RefreshApiKeyStatusAsync(project);
    }

    private async void BrowseDirectory_Click(object? sender, RoutedEventArgs e)
    {
        var project = _selected;
        try
        {
            var current = FileMcpPlatform.ExpandUserPath(Text(DirectoryBox));
            var start = Directory.Exists(current) ? current : FileMcpPlatform.DocumentsDirectory;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose shared directory",
                AllowMultiple = false,
                SuggestedStartLocation = Directory.Exists(start) ? await StorageProvider.TryGetFolderFromPathAsync(start) : null,
            });
            if (project == _selected && folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) DirectoryBox.Text = path;
        }
        catch (Exception ex) { await ShowErrorAsync("Could not open the folder picker: " + ex.Message); }
    }

    private async void Quit_Click(object? sender, RoutedEventArgs e) => await QuitAsync();

    private async Task<bool> ValidateConnectionAsync()
    {
        var tunnelId = Text(TunnelIdBox);
        string? error = null;
        if (tunnelId.Length == 0) error = "Enter a Tunnel ID in the Connection tab.";
        else if (!LocalMcpRuntime.IsValidTunnelId(tunnelId)) error = "Tunnel ID must match tunnel_<32 lowercase letters or digits>.";
        else if (Text(ApiKeyBox).Length == 0 && _selected.SessionApiKey is null && !_selected.HasSavedApiKey)
        {
            await RefreshApiKeyStatusAsync(_selected);
            if (!_selected.HasSavedApiKey) error = "Enter a Runtime API key in the Connection tab.";
        }
        if (error is null) return true;
        MainTabs.SelectedItem = ConnectionTab;
        await ShowErrorAsync(error);
        return false;
    }

    private async Task<bool> ValidateSettingsAsync()
    {
        string? error = null;
        var advanced = true;
        if (Text(ProjectNameBox).Length == 0) { error = "Enter a project name."; advanced = false; }
        else if (Text(DirectoryBox).Length == 0) { error = "Choose a shared directory."; advanced = false; }
        else if (!LocalMcpRuntime.IsValidProfileName(Text(ProfileBox))) error = "Profile must start with a letter or number and contain only letters, numbers, '.', '_' or '-' (maximum 128 characters).";
        else if (!ushort.TryParse(Text(PortBox), out _)) error = "Enter a port from 1 to 65535, or 0 for automatic assignment.";
        else if (LocalMcpRuntime.NormalizeHealthAddress(Text(HealthAddressBox)) is null) error = "Health listener must use localhost, 127.0.0.1, or [::1] with a port from 0 to 65535.";
        if (error is null) return true;
        MainTabs.SelectedItem = SettingsTab;
        if (advanced) AdvancedExpander.IsExpanded = true;
        await ShowErrorAsync(error);
        return false;
    }

    private void SaveProject(FileMcpSettings settings, string name)
    {
        _projects.Save(_selected, name, settings);
        _projectItems[_selected].Content = _selected.DisplayName;
        UpdateProjectDirectory();
    }

    private FileMcpSettings ReadSettings() => _selected.Definition.Settings with
    {
        Profile = Text(ProfileBox), Port = ushort.Parse(Text(PortBox)), AllowedDirectory = Text(DirectoryBox),
        HealthAddress = Text(HealthAddressBox), GitUserName = Text(GitNameBox), GitUserEmail = Text(GitEmailBox),
        EnableCommands = EnableCommandsCheckBox.IsChecked == true,
    };

    private void UpdateProjectDirectory() => ProjectDirectoryText.Text = _selected.SharedDirectory is { Length: > 0 } directory
        ? directory : "Choose a shared directory in Settings.";

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ProjectPicker.IsEnabled = !busy;
        AddProjectButton.IsEnabled = !busy;
        MainTabs.IsEnabled = !busy;
        UpdateRuntimeState(_selected.Runtime.State);
    }

    private void UpdateRuntimeState(LocalMcpRuntimeState state, bool reportFailure = false)
    {
        RemoveProjectButton.IsEnabled = !_busy && _projects.Projects.Count > 1 && !_selected.IsActive;
        UpdateProjectDirectory();
        (string label, bool enabled, string status, IBrush color) = state.Status switch
        {
            LocalMcpRuntimeStatus.Starting => ("Cancel connection", true, "Connecting…", Brushes.Orange),
            LocalMcpRuntimeStatus.Running => ("Disconnect", true, "Connected", Brushes.LimeGreen),
            LocalMcpRuntimeStatus.Stopping => ("Disconnecting…", false, "Disconnecting…", Brushes.Orange),
            LocalMcpRuntimeStatus.Failed => ("Connect", true, "Failed", Brushes.IndianRed),
            _ => ("Connect", true, "Disconnected", Brushes.Gray),
        };
        if (_busy) enabled = false;
        ConnectButton.Content = label;
        ConnectButton.IsEnabled = enabled;
        StatusText.Text = status;
        StatusDot.Fill = color;
        UpdateTrayStatus();
        if (reportFailure && state.Status == LocalMcpRuntimeStatus.Failed && !string.IsNullOrEmpty(state.Error)) _ = ShowErrorAsync(state.Error);
    }

    private void UpdateTrayStatus()
    {
        var connected = _projects.Projects.Count(project => project.Runtime.State.Status == LocalMcpRuntimeStatus.Running);
        var status = connected switch { 0 => StatusText.Text ?? "Disconnected", 1 => "1 project connected", _ => $"{connected} projects connected" };
        RuntimeStatusChanged?.Invoke(status, $"{ConnectButton.Content} {_selected.Definition.Name}", ConnectButton.IsEnabled);
    }

    private void AppendLog(string text)
    {
        _selected.AppendLog(text);
        ShowProjectLog();
    }

    private void ShowProjectLog()
    {
        LogBox.Text = _selected.LogText;
        LogBox.CaretIndex = _selected.LogText.Length;
    }

    private Task ShowErrorAsync(string message) => MessageDialog.ShowAsync(this, "FileMCP", message);

    internal async Task ShowAboutAsync()
    {
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        await MessageDialog.ShowAsync(IsVisible ? this : null, "About FileMCP",
            $"FileMCP {FileMcpConstants.Version} (Linux {architecture})\n\n" +
            "Native Linux MCP bridge for controlled local file, Git, and optional command access.\n\n" +
            $"Projects: {_settingsStore.ProjectsPath}\n" +
            $"Data: {FileMcpPlatform.DataDirectory}\n" +
            "Runtime API key: Secret Service keyring");
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_quitting) return;
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            ShutdownForSystemSession();
            return;
        }
        e.Cancel = true;
        var active = _projects.Projects.Any(project => project.IsActive);
        if (!TrayAvailable && !active)
        {
            // Nothing is shared and there is no tray to come back through: closing means quitting.
            _ = QuitAsync();
            return;
        }
        Hide();
        if (!_backgroundNoticeShown)
        {
            _backgroundNoticeShown = true;
            AppendLog(TrayAvailable
                ? "FileMCP keeps running in the system tray. Use the tray menu to reopen or quit.\n"
                : "FileMCP keeps running in the background. Launch FileMCP again to reopen this window.\n");
        }
    }

    internal void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    internal void ShutdownForSystemSession()
    {
        if (_quitting) return;
        _quitting = true;
        try { _projects.ShutdownAsync().GetAwaiter().GetResult(); } catch { }
    }

    internal async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        IsEnabled = false;
        try { await _projects.DisposeAsync(); }
        catch { }
        finally
        {
            _shutdown();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & KeyModifiers.Control) == 0) return;
        if (e.Key == Key.W) { Close(); e.Handled = true; }
        else if (e.Key == Key.OemComma) { MainTabs.SelectedItem = SettingsTab; ShowFromTray(); e.Handled = true; }
        else if (e.Key == Key.Q) { _ = QuitAsync(); e.Handled = true; }
    }
}
