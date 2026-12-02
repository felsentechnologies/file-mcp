using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Input;
using FileMCP.Core;
using Microsoft.Win32;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using Forms = System.Windows.Forms;

namespace FileMCP.App;

public partial class MainWindow : Window
{
    private readonly FileMcpProjects _projects;
    private readonly Dictionary<FileMcpProject, ComboBoxItem> _projectItems = [];
    private readonly Forms.NotifyIcon _trayIcon;
    private FileMcpProject _selected = null!;
    private bool _quitting;

    public MainWindow()
    {
        InitializeComponent();
        _projects = LoadProjectsSafely();
        foreach (var project in _projects.Projects) AddProjectItem(project);
        ProjectPicker.SelectedIndex = 0;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open FileMCP", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("About FileMCP", null, (_, _) => Dispatcher.Invoke(ShowAbout));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit FileMCP", null, (_, _) => Dispatcher.Invoke(async () => await QuitAsync()));
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "FileMCP",
            Visible = true,
            ContextMenuStrip = menu,
            Icon = LoadApplicationIcon(),
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
    }

    private FileMcpProjects LoadProjectsSafely()
    {
        try { return new FileMcpProjects(new SettingsStore()); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "FileMCP", MessageBoxButton.OK, MessageBoxImage.Warning);
            return new FileMcpProjects();
        }
    }

    private void AddProjectItem(FileMcpProject project)
    {
        var item = new ComboBoxItem { Content = project.DisplayName, Tag = project };
        _projectItems.Add(project, item);
        ProjectPicker.Items.Add(item);
        project.Runtime.Log += text => Dispatcher.BeginInvoke(new Action(() =>
        {
            project.AppendLog(text);
            if (project == _selected) ShowProjectLog();
        }));
        project.Runtime.StateChanged += _ => Dispatcher.BeginInvoke(new Action(() =>
        {
            item.Content = project.DisplayName;
            if (project == _selected && !_quitting) UpdateRuntimeState(project.Runtime.State, showError: true);
        }));
    }

    private void ProjectPicker_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ProjectPicker.SelectedItem is not ComboBoxItem { Tag: FileMcpProject project }) return;
        _selected = project;
        ProjectNameBox.Text = project.Definition.Name;
        ApiKeyBox.Password = "";
        ApplySettings(project.Definition.Settings);
        UpdateProjectDirectory();
        UpdateApiKeyStatus();
        UpdateRuntimeState(project.Runtime.State);
        ShowProjectLog();
    }

    private void AddProject_Click(object sender, RoutedEventArgs e)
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
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void RemoveProject_Click(object sender, RoutedEventArgs e)
    {
        var project = _selected;
        var result = System.Windows.MessageBox.Show(this,
            $"Remove the project {project.Definition.Name} from FileMCP?",
            "Remove project", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        try
        {
            var removal = _projects.RemoveAsync(project);
            await removal;
            var item = _projectItems[project];
            _projectItems.Remove(project);
            ProjectPicker.Items.Remove(item);
            if (ProjectPicker.SelectedItem is null) ProjectPicker.SelectedIndex = 0;
            UpdateRuntimeState(_selected.Runtime.State);
            if (!project.Definition.UsesLegacyCredential) project.Credentials.DeleteApiKey();
        }
        catch (Exception ex) { ShowError(ex.Message); }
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

    private void UpdateApiKeyStatus()
    {
        var saved = _selected.Credentials.HasSavedApiKey;
        ApiKeyStatusText.Text = saved ? "API key is saved in Windows Credential Manager" : "No API key is saved";
        DeleteApiKeyButton.IsEnabled = saved;
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var project = _selected;
        var runtime = project.Runtime;
        var status = runtime.State.Status;
        if (status is LocalMcpRuntimeStatus.Running or LocalMcpRuntimeStatus.Starting)
        {
            await runtime.StopAsync();
            return;
        }
        if (status == LocalMcpRuntimeStatus.Stopping) return;
        if (!ValidateConnection(requireApiKey: true) || !ValidateSettings()) return;

        try
        {
            var settings = ReadSettings() with { TunnelId = TunnelIdBox.Text.Trim() };
            _projects.Validate(project, ProjectNameBox.Text.Trim(), settings);
            var typedKey = ApiKeyBox.Password.Trim();
            if (typedKey.Length > 0)
            {
                project.Credentials.SaveApiKey(typedKey);
                ApiKeyBox.Password = "";
                UpdateApiKeyStatus();
            }
            var apiKey = project.Credentials.ReadApiKey();
            SaveProject(settings, ProjectNameBox.Text.Trim());
            await project.StartAsync(apiKey);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void SaveConnection_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateConnection(requireApiKey: true)) return;
        try
        {
            var definition = _selected.Definition;
            var settings = definition.Settings with { TunnelId = TunnelIdBox.Text.Trim() };
            _projects.Validate(_selected, definition.Name, settings);
            var typedKey = ApiKeyBox.Password.Trim();
            if (typedKey.Length > 0)
            {
                _selected.Credentials.SaveApiKey(typedKey);
                ApiKeyBox.Password = "";
            }
            SaveProject(settings, definition.Name);
            UpdateApiKeyStatus();
            AppendLog("Connection settings saved.\n");
            if (_selected.IsActive) AppendLog("Changes will take effect the next time the tunnel starts.\n");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateSettings()) return;
        try
        {
            SaveProject(ReadSettings(), ProjectNameBox.Text.Trim());
            AppendLog("Settings saved.\n");
            if (_selected.IsActive) AppendLog("Changes will take effect the next time the tunnel starts.\n");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void DeleteApiKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _selected.Credentials.DeleteApiKey();
            ApiKeyBox.Password = "";
            UpdateApiKeyStatus();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void BrowseDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose shared directory",
            Multiselect = false,
            InitialDirectory = Directory.Exists(DirectoryBox.Text) ? DirectoryBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(this) == true) DirectoryBox.Text = dialog.FolderName;
    }

    private async void Quit_Click(object sender, RoutedEventArgs e) => await QuitAsync();

    private bool ValidateConnection(bool requireApiKey)
    {
        var tunnelId = TunnelIdBox.Text.Trim();
        if (tunnelId.Length == 0) { MainTabs.SelectedItem = ConnectionTab; ShowError("Enter a Tunnel ID in the Connection tab."); return false; }
        if (!LocalMcpRuntime.IsValidTunnelId(tunnelId)) { MainTabs.SelectedItem = ConnectionTab; ShowError("Tunnel ID must match tunnel_<32 lowercase letters or digits>."); return false; }
        if (requireApiKey && ApiKeyBox.Password.Trim().Length == 0 && !_selected.Credentials.HasSavedApiKey) { MainTabs.SelectedItem = ConnectionTab; ShowError("Enter a Runtime API key in the Connection tab."); return false; }
        return true;
    }

    private bool ValidateSettings()
    {
        if (ProjectNameBox.Text.Trim().Length == 0) { MainTabs.SelectedItem = SettingsTab; ShowError("Enter a project name."); return false; }
        if (DirectoryBox.Text.Trim().Length == 0) { MainTabs.SelectedItem = SettingsTab; ShowError("Choose a shared directory."); return false; }
        if (!LocalMcpRuntime.IsValidProfileName(ProfileBox.Text.Trim())) { MainTabs.SelectedItem = SettingsTab; AdvancedExpander.IsExpanded = true; ShowError("Profile must start with a letter or number and contain only letters, numbers, '.', '_' or '-' (maximum 128 characters)."); return false; }
        if (!ushort.TryParse(PortBox.Text.Trim(), out _)) { MainTabs.SelectedItem = SettingsTab; AdvancedExpander.IsExpanded = true; ShowError("Enter a port from 1 to 65535, or 0 for automatic assignment."); return false; }
        if (LocalMcpRuntime.NormalizeHealthAddress(HealthAddressBox.Text.Trim()) is null) { MainTabs.SelectedItem = SettingsTab; AdvancedExpander.IsExpanded = true; ShowError("Health listener must use localhost, 127.0.0.1, or [::1] with a port from 0 to 65535."); return false; }
        return true;
    }

    private void SaveProject(FileMcpSettings settings, string name)
    {
        _projects.Save(_selected, name, settings);
        _projectItems[_selected].Content = _selected.DisplayName;
        UpdateProjectDirectory();
    }

    private FileMcpSettings ReadSettings() => _selected.Definition.Settings with
    {
        Profile = ProfileBox.Text.Trim(), Port = ushort.Parse(PortBox.Text.Trim()), AllowedDirectory = DirectoryBox.Text.Trim(),
        HealthAddress = HealthAddressBox.Text.Trim(), GitUserName = GitNameBox.Text.Trim(), GitUserEmail = GitEmailBox.Text.Trim(),
        EnableCommands = EnableCommandsCheckBox.IsChecked == true,
    };

    private void UpdateProjectDirectory() => ProjectDirectoryText.Text = _selected.SharedDirectory is { Length: > 0 } directory
        ? directory : "Choose a shared directory in Settings.";

    private void UpdateRuntimeState(LocalMcpRuntimeState state, bool showError = false)
    {
        RemoveProjectButton.IsEnabled = _projects.Projects.Count > 1 && !_selected.IsActive;
        UpdateProjectDirectory();
        switch (state.Status)
        {
            case LocalMcpRuntimeStatus.Stopped:
            case LocalMcpRuntimeStatus.Failed:
                ConnectButton.Content = "Connect"; ConnectButton.IsEnabled = true; break;
            case LocalMcpRuntimeStatus.Starting:
                ConnectButton.Content = "Cancel"; ConnectButton.IsEnabled = true; break;
            case LocalMcpRuntimeStatus.Running:
                ConnectButton.Content = "Disconnect"; ConnectButton.IsEnabled = true; break;
            case LocalMcpRuntimeStatus.Stopping:
                ConnectButton.Content = "Disconnecting…"; ConnectButton.IsEnabled = false; break;
        }
        if (showError && state.Status == LocalMcpRuntimeStatus.Failed && !string.IsNullOrEmpty(state.Error)) ShowError(state.Error);
    }

    private void AppendLog(string text)
    {
        _selected.AppendLog(text);
        ShowProjectLog();
    }

    private void ShowProjectLog()
    {
        LogBox.Text = _selected.LogText;
        LogBox.ScrollToEnd();
    }

    private void ShowError(string message) => System.Windows.MessageBox.Show(this, message, "FileMCP", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void ShowAbout()
    {
        System.Windows.MessageBox.Show(
            this,
            "FileMCP 0.4.0\n\nNative Windows MCP bridge for controlled local file, Git, and optional command access.",
            "About FileMCP",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        e.Cancel = true;
        Hide();
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;
    }

    public void ShutdownForSystemSession()
    {
        if (_quitting) return;
        _quitting = true;
        try { _projects.ShutdownAsync().GetAwaiter().GetResult(); } catch { }
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        IsEnabled = false;
        try { await _projects.DisposeAsync(); }
        finally
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if (e.Key == Key.W) { Hide(); e.Handled = true; }
        else if (e.Key == Key.OemComma) { MainTabs.SelectedItem = SettingsTab; ShowFromTray(); e.Handled = true; }
        else if (e.Key == Key.Q) { _ = QuitAsync(); e.Handled = true; }
    }

    private static System.Drawing.Icon LoadApplicationIcon()
    {
        var icon = Environment.ProcessPath is { Length: > 0 } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : null;
        return icon ?? SystemIcons.Application;
    }
}
