using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using UIMaps.Application.Core;
using UIMaps.Application.Views;
using UIMaps.Application;

namespace UiAtlas.Shell;

public partial class ShellWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private readonly IUiMapsCapabilityLauncher _launcher;
    private readonly IShellHost _host;
    private readonly IRecordingDisplayCatalog _displayCatalog;
    private readonly IRecordableApplicationDiscovery _applicationDiscovery;
    private readonly ExperienceProfileCatalog _profiles;
    private ExperienceProfileDefinition _activeProfile = null!;
    private bool _changingProfile;
    private string _activeRoute = "home";
    private MicroHudWindow? _microHud;
    private RecordingDisplayScope? _activeRecordingDisplayScope;
    private bool _suppressHudCloseRestore;
    private WindowState _windowStateBeforeHud;
    private Rect _normalBoundsBeforeHud;
    private FrameworkElement? _settingsView;
    private bool _workClosing, _workCloseApproved;
    private MapsView? _mapsView;
    private IShellBackNavigation? _pageBackNavigation;
    private DiagnosticsHubView? _diagnosticsHubView;
    private HwndSource? _windowSource;
    private readonly UiAtlas.Presentation.AtlasSettingsNavigation _recorderSettingsNavigation;
    public string RecorderSettingsPipe => _recorderSettingsNavigation.PipeName;
    private bool _changingOrganization;
    private IReadOnlyList<ExperienceNavigationItem> _navigation = [];
    private IReadOnlyList<ExperienceNavigationItem> Navigation => _navigation;
    private bool _sharedToolsExpanded;
    private static bool IsSharedTool(string route) => route is "platform-ontology" or "platform-data" or "platform-integrations" or "recordings" or "maps";
    private void RefreshNavigationItems() => NavigationList.ItemsSource = _host is IShellBusinessUnitHost
        ? Navigation.Where(i => _sharedToolsExpanded || !IsSharedTool(i.Route)).Select(i => i.Route == "organization-tools" ? i with { Glyph = _sharedToolsExpanded ? "\uE70D" : "\uE76C" } : i).ToArray() : Navigation;

    public ShellWindow(IShellHost host)
    {
        _host = host;
        _launcher = host.Launcher;
        _displayCatalog = host.Displays;
        _applicationDiscovery = host.Applications;
        _profiles = host.Profiles;
        _activeRoute = host.StartupRoute;
        InitializeComponent();
        if (host is IShellAssistantCompanionHost) AssistantCompanionButton.Visibility = Visibility.Visible;
        if (host is IShellWorkspaceNavigationHost workspace)
        {
            MinHeight = 480;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            PageLayout.Margin = new Thickness(0);
            RailLayout.Margin = new Thickness(14, 20, 0, 12);
            ProductLogo.Width = 162; ProductLogo.Height = 42;
            ProductLogo.Margin = new Thickness(0, -5, 0, -7);
            WorkspaceSidebar.Margin = new Thickness(0, 12, 0, 0);
            WorkspaceTag.Visibility = Visibility.Visible;
            BreadcrumbBar.MinHeight = 52; BreadcrumbBar.Margin = new Thickness(0);
            BreadcrumbBar.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
            void FitWorkspace(double width)
            {
                RailWidth.Width = new GridLength(width < 1100 ? 205 : 236);
                var inset = Math.Round(Math.Clamp(width * .034, 20, 62));
                var settings = _activeRoute == "settings";
                var viewport = PageHost.Content is UiAtlas.Presentation.IWorkspaceViewport;
                var gutter = Math.Max(inset, (width - RailWidth.Width.Value - 1550) / 2);
                PageHost.Resources[UiAtlas.Presentation.IWorkspaceViewport.RightGutter] = new Thickness(0, 0, gutter, 0);
                PageHost.MaxWidth = settings || viewport ? double.PositiveInfinity : 1550;
                PageHost.Margin = new Thickness(settings || viewport ? gutter : inset, 34, settings || viewport ? 0 : inset, 20);
                BreadcrumbBar.Padding = new Thickness(inset, 0, inset, 0);
            }
            FitWorkspace(Width);
            PageChanged += (_, _) => FitWorkspace(ActualWidth > 0 ? ActualWidth : Width);
            SizeChanged += (_, e) => FitWorkspace(e.NewSize.Width);
            WorkspaceSidebar.Content = workspace.CreateWorkspaceSidebar(this);
            WorkspaceSidebar.Visibility = Visibility.Visible;
            NavigationList.Visibility = ProfileSelector.Visibility = Visibility.Collapsed;
        }
        _recorderSettingsNavigation = new(() => Dispatcher.Invoke(() =>
        {
            RestoreMainWindow(); Navigate("settings");
            if (_settingsView is IShellSettingsSectionNavigation settings) settings.ShowRecordingSettings();
        }));
        Title = host.ProductName;
        ProductTitle.Text = host.ProductName;
        ProductLogo.Wordmark = host.ProductName.ToUpperInvariant();
        ProfileSelector.ItemsSource = _profiles.Profiles;
        var startupMode = _profiles.GetDefinition(host.StartupProfile).Option.Id;
        _changingProfile = true;
        ProfileSelector.SelectedItem = _profiles.Profiles.Single(option => option.Id == startupMode);
        _changingProfile = false;
        ApplyProfile(startupMode);
        if (host is IShellOrganizationHost organizations)
        {
            RefreshOrganizations();
            organizations.OrganizationChanged += (_, _) => Dispatcher.Invoke(() =>
            {
                _routeBack.Clear(); RefreshOrganizations(); if (_activeRoute is not ("settings" or "platform-assistant")) _activeRoute = organizations.OrganizationId is null ? (_host is IShellBusinessUnitHost ? (_activeRoute is "platform-organizations" or "platform-overview" or "platform-organization" or "platform-shared" ? _activeRoute : "platform-home") : "organizations") : (_host is IShellBusinessUnitHost ? "platform-unit" : "skills");
                ApplyProfile(ActiveProfileId);
            });
        }
        if (host is IShellBusinessBreadcrumbHost context) context.BusinessContextChanged += (_, _) => Dispatcher.Invoke(() =>
        {
            if (_host is IShellBusinessUnitHost unit)
            {
                _navigation = BusinessUnitNavigation(unit.BusinessUnitLabel is not null, ActiveProfileId, unit.BusinessOrganizationName is not null, _host is IShellAssistantHost);
                _restoringNavigation = true;
                try { RefreshNavigationItems(); NavigationList.SelectedItem = Navigation.FirstOrDefault(i => i.Route == _activeRoute); }
                finally { _restoringNavigation = false; }
            }
            UpdateBreadcrumbs();
            UpdateBackButton();
        });
        Closing += (_, args) =>
        {
            if (!CanLeaveCurrentPage()) args.Cancel = true;
        };
        Closing += async (_, args) =>
        {
            if (args.Cancel || _workCloseApproved || _host is not IShellWorkSessionsHost work) return;
            args.Cancel = true;
            if (_workClosing) return;
            _workClosing = true;
            try
            {
                if (await work.TryCloseWorkSessionsAsync(this))
                {
                    _workCloseApproved = true;
                    _ = Dispatcher.BeginInvoke(new Action(Close));
                }
            }
            finally { _workClosing = false; }
        };
    }

    public event EventHandler? ProfileChanged;
    public void Navigate(string route)
    {
        if (route == "diagnostics" && ActiveProfileId == ExperienceProfileId.Diagnostics)
        {
            OpenWorkspaceDiagnostics();
            return;
        }
        if (route == "platform-settings")
        {
            Navigate("settings");
            if (_activeRoute == "settings" && _settingsView is IShellSettingsSectionNavigation settings) settings.ShowServerCloudSettings();
            return;
        }
        var item = Navigation.FirstOrDefault(value => value.Route == route && value.IsAvailable)
            ?? throw new ArgumentException("This workspace does not expose that page.", nameof(route));
        SelectNavigation(item);
    }

    public ExperienceProfileId ActiveProfileId => _activeProfile.Option.Id;
    public string ActiveRoute => _activeRoute;
    public string CurrentPageTrail => string.Join(" › ", BreadcrumbItems.Children.Cast<UIElement>()
        .Select(item => item switch { Button b => b.Content as string, TextBlock t => t.Text, _ => null })
        .Where(label => !string.IsNullOrWhiteSpace(label) && label != "›"));

    private async void AssistantCompanionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_host is not IShellAssistantCompanionHost companion) return;
        try { await companion.ToggleAssistantCompanionAsync(this); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "MapLock Assistant", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    public event EventHandler? PageChanged;
    public void OpenWorkspaceDiagnostics()
    {
        if (ActiveProfileId == ExperienceProfileId.Diagnostics)
        {
            if (Navigation.FirstOrDefault(item => item.Route == "diagnostics" && item.IsAvailable) is { } item)
            {
                SelectNavigation(item);
                return;
            }
            ActivateNavigation(new("diagnostics", "Diagnostics", "\uE9D2"));
            if (_activeRoute == "diagnostics" && NavigationList.SelectedItem is ExperienceNavigationItem { Route: not "diagnostics" })
                NavigationList.SelectedItem = null;
        }
    }
    public bool CanChangeWorkspace() => CanLeaveCurrentPage();
    public void SelectWorkspaceProfile(ExperienceProfileId id)
        => ProfileSelector.SelectedItem = _profiles.Profiles.First(option => option.Id == id && option.IsAvailable);
    internal MicroHudWindow? ActiveMicroHud => _microHud;
    internal RecordingDisplayScope? ActiveRecordingDisplayScope => _activeRecordingDisplayScope;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _windowSource?.AddHook(MainWindowWindowProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        _recorderSettingsNavigation.Dispose();
        _windowSource?.RemoveHook(MainWindowWindowProc);
        _windowSource = null;
        _suppressHudCloseRestore = true;
        _microHud?.Close();
        base.OnClosed(e);
    }

    private nint MainWindowWindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmGetMinMaxInfo || lParam == 0)
            return 0;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == 0)
            return 0;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return 0;

        var maximizeBounds = WindowMaximizeBounds.Calculate(
            monitorInfo.Monitor.ToRectangle(),
            monitorInfo.WorkArea.ToRectangle());
        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        minMaxInfo.MinTrackSize.X = Math.Max(minMaxInfo.MinTrackSize.X, (int)Math.Ceiling(MinWidth * dpi.DpiScaleX));
        minMaxInfo.MinTrackSize.Y = Math.Max(minMaxInfo.MinTrackSize.Y, (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));
        minMaxInfo.MaxPosition.X = maximizeBounds.Position.X;
        minMaxInfo.MaxPosition.Y = maximizeBounds.Position.Y;
        minMaxInfo.MaxSize.X = maximizeBounds.Size.Width;
        minMaxInfo.MaxSize.Y = maximizeBounds.Size.Height;
        Marshal.StructureToPtr(minMaxInfo, lParam, false);
        handled = true;
        return 0;
    }

    private void ApplyProfile(ExperienceProfileId requestedProfile)
    {
        _activeProfile = _profiles.GetDefinition(requestedProfile);
        var navigation = _host is IShellOrganizationHost organizations
            ? OrganizationNavigation(organizations.OrganizationId, _activeProfile.Option.Id) : _activeProfile.Navigation;
        _navigation = _host is IShellBusinessUnitHost unitHost
            ? BusinessUnitNavigation(unitHost.BusinessUnitLabel is not null, _activeProfile.Option.Id, unitHost.BusinessOrganizationName is not null, _host is IShellAssistantHost)
            : _host is IShellPlatformHost
                ? new ExperienceNavigationItem[] { new("platform-home", "Home", "\uE80F"), new("platform-ontology", "Shared ontology", "\uE8F1"),
                    new("platform-data", "Organization data", "\uE9D9"), new("platform-integrations", "Integrations", "\uE774") }.Concat(navigation).ToArray()
                : navigation;
        var retainedHistory = _routeBack.Where(route => Navigation.Any(i => i.Route == route && i.IsAvailable)).Reverse().ToArray();
        _routeBack.Clear(); foreach (var route in retainedHistory) _routeBack.Push(route);
        RefreshNavigationItems();

        if (_host is IShellOrganizationHost and not IShellBusinessUnitHost && _activeRoute == "recordings" && _activeProfile.Option.Id != ExperienceProfileId.Diagnostics) _activeRoute = "maps";
        var retained = Navigation.FirstOrDefault(item =>
            item.IsAvailable && string.Equals(item.Route, _activeRoute, StringComparison.Ordinal));
        SelectNavigation(retained ?? Navigation.First(item => item.IsAvailable));
    }

    public static IReadOnlyList<ExperienceNavigationItem> BusinessUnitNavigation(bool selected, ExperienceProfileId profile, bool organizationSelected = true, bool assistantAvailable = false)
    {
        List<ExperienceNavigationItem> items = [new("platform-overview", "Home", "\uE80F"), new("platform-organizations", "Organizations", "\uE821")];
        if (organizationSelected || selected)
        {
            items.Add(new("platform-organization", "Organization", "\uE902", StartsNewSection: true));
            items.Add(new("platform-home", "Business units", "\uE81E"));
            items.Add(new("platform-shared", "Shared resources", "\uE8F1"));
        }
        if (selected)
        {
            items.Add(new("platform-unit", "Home", "\uE80F", StartsNewSection: true));
            items.Add(new("skills", "Skills", "\uE945"));
            items.Add(new("organization-maps", "Applications", "\uE81E"));
            items.Add(new("organization-permissions", "Roles & Policies", "\uE72E"));
            items.Add(new("organization-knowledge", "Knowledge", "\uE8F1"));
            items.Add(new("platform-unit-ontology", "Ontology", "\uE8F1"));
            items.Add(new("platform-unit-data", "Data Explorer", "\uE9D9"));
            items.Add(new("platform-unit-plans", "Collection plans", "\uE8FD"));
            items.Add(new("evaluations", "Evaluations", "\uE9D9"));
            items.Add(new("self-improvement-runs", "Self-Improvement Runs", "\uE895"));
            items.Add(new("simulations", "Simulations", "\uE7F4"));
            items.Add(new("organization-about", "Business unit details", "\uE946"));
        }
        items.AddRange(new ExperienceNavigationItem[] { new("organization-tools", "Organization tools", "\uE76C", StartsNewSection: true), new("platform-ontology", "Shared ontology", "\uE8F1"),
            new("platform-data", "Data explorer", "\uE9D9"), new("platform-integrations", "Integrations", "\uE774"),
            new("maps", "Shared UI Maps", "\uE81E"), new("settings", "Settings", "\uE713", StartsNewSection: true) });
        items.Insert(items.FindIndex(i => i.Route == "maps"), new("recordings", "UI Map Recordings", "\uE714"));
        if (assistantAvailable) items.Insert(items.FindIndex(i => i.Route == "settings"), new("platform-assistant", "Assistant", "\uE8F2"));
        return items;
    }

    public static IReadOnlyList<ExperienceNavigationItem> OrganizationNavigation(string? organizationId, ExperienceProfileId profile)
    {
        List<ExperienceNavigationItem> items = organizationId is null ? [new("organizations", "Organizations", "\uE80F")]
            : [new("skills", "Skills", "\uE945"), new("evaluations", "Evaluations", "\uE9D9"), new("self-improvement-runs", "Self-Improvement Runs", "\uE895"), new("simulations", "Simulations", "\uE7F4"), new("organization-maps", "UI maps", "\uE81E"),
                new("organization-knowledge", "Knowledge", "\uE8F1"), new("organization-about", "About", "\uE946")];
        items.Add(new("maps", "Shared UI Maps", "\uE81E", StartsNewSection: true));
        if (profile == ExperienceProfileId.Diagnostics) items.Add(new("recordings", "UI Map Recordings", "\uE714"));
        items.Add(new("settings", "Settings", "\uE713", StartsNewSection: true)); return items;
    }
    private void RefreshOrganizations()
    {
        if (_host is not IShellOrganizationHost host) return;
        if (_host is IShellBusinessUnitHost unit)
        {
            OrganizationSelector.Visibility = Visibility.Collapsed;
            ProductTitle.Text = _host.ProductName;
            NavigationList.Tag = new { Unit = unit.BusinessUnitName, Organization = unit.BusinessOrganizationName };
            UpdateBreadcrumbs();
            return;
        }
        _changingOrganization = true;
        OrganizationSelector.Visibility = Visibility.Visible;
        OrganizationSelector.ItemsSource = new[] { new ShellOrganization("", "All organizations") }.Concat(host.Organizations()).ToArray();
        OrganizationSelector.SelectedItem = OrganizationSelector.Items.Cast<ShellOrganization>().FirstOrDefault(o => o.Id == (host.OrganizationId ?? ""));
        _changingOrganization = false;
    }
    private void OrganizationSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingOrganization || _host is not IShellOrganizationHost host || OrganizationSelector.SelectedItem is not ShellOrganization selected) return;
        if (!CanLeaveCurrentPage()) { RefreshOrganizations(); return; }
        host.SelectOrganization(string.IsNullOrEmpty(selected.Id) ? null : selected.Id);
    }

    private void ProfileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingProfile || ProfileSelector.SelectedItem is not ExperienceProfileOption selected)
            return;

        if (!selected.IsAvailable)
        {
            _changingProfile = true;
            ProfileSelector.SelectedItem = _activeProfile.Option;
            _changingProfile = false;
            return;
        }

        if (!CanLeaveCurrentPage())
        {
            _changingProfile = true; ProfileSelector.SelectedItem = _activeProfile.Option; _changingProfile = false;
            return;
        }
        if (_host is not IShellOrganizationHost) _activeRoute = _profiles.GetDefinition(selected.Id).LandingRoute ?? _activeRoute;
        ApplyProfile(selected.Id);
        ProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NavigationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavigationList.SelectedItem is not ExperienceNavigationItem item || !item.IsAvailable)
            return;

        if (_restoringNavigation) return;
        ActivateNavigation(item);
    }

    private bool _restoringNavigation;
    private bool CanLeaveCurrentPage()
    {
        if (PageHost.Content is IShellNavigationGuard guard && !guard.CanLeave(this)) return false;
        return _host is not IShellOrganizationHost org || PageHost.Content is not FrameworkElement page || org.CanLeaveOrganizationView(page, this);
    }

    private void ActivateNavigation(ExperienceNavigationItem item)
    {
        if (item.Route == "organization-tools")
        {
            _sharedToolsExpanded = !_sharedToolsExpanded;
            _restoringNavigation = true;
            try { RefreshNavigationItems(); NavigationList.SelectedItem = Navigation.FirstOrDefault(i => i.Route == _activeRoute); }
            finally { _restoringNavigation = false; }
            return;
        }
        if (item.Route != _activeRoute && !CanLeaveCurrentPage())
        {
            _restoringNavigation = true;
            NavigationList.SelectedItem = Navigation.FirstOrDefault(value => value.Route == _activeRoute);
            _restoringNavigation = false;
            return;
        }
        if (item.Route is "platform-home" or "platform-organization" or "platform-organizations" or "platform-overview" && _host is IShellBusinessUnitHost { BusinessUnitLabel: not null } unit)
        {
            _activeRoute = item.Route; unit.LeaveBusinessUnit(); return;
        }
        if (!_goingBack && item.Route != _activeRoute && _host is IShellBusinessUnitHost { BusinessUnitLabel: not null })
            _routeBack.Push(_activeRoute);
        _activeRoute = item.Route;
        if (_host is IShellPlatformHost platform && item.Route.StartsWith("platform-", StringComparison.Ordinal))
        {
            ShowPage(platform.CreatePlatformView(item.Route, this)); return;
        }
        if (_host is IShellOrganizationHost organizations && item.Route is "organizations" or "skills" or "evaluations" or "self-improvement-runs" or "simulations" or "organization-maps" or "organization-permissions" or "organization-knowledge" or "organization-about")
        {
            ShowPage(organizations.CreateOrganizationView(item.Route, this, Navigate)); return;
        }
        switch (item.Route)
        {
            case "business-knowledge" or "skills" or "execution-history" or "people-escalation" when _host is IShellSkillsHost skills:
                ShowPage(skills.CreateSkillView(item.Route));
                break;
            case "work-sessions" when _host is IShellWorkSessionsHost work:
                ShowPage(work.CreateWorkSessionsView(this));
                break;
            case "recordings":
                ShowPage(_host.CreateRecordingsView());
                break;
            case "home":
                ShowHome("Home");
                break;
            case "maps":
                _mapsView ??= CreateMapsView();
                ShowPage(_mapsView);
                break;
            case "settings":
                _settingsView ??= _host.CreateSettingsView();
                ShowPage(_settingsView);
                break;
            case "diagnostics":
                _diagnosticsHubView ??= CreateDiagnosticsHubView();
                ShowPage(_diagnosticsHubView);
                break;
        }
    }

    private void ShowHome(string heading)
    {
        if (_host is IShellHomeHost homeHost)
        {
            ShowPage(homeHost.CreateHomeView(Navigate));
            return;
        }
        var home = new HomeView(heading, _host is IShellWorkSessionsHost);
        home.OpenUiMapRequested += (_, _) => NavigateToMaps();
        ShowPage(home);
    }

    private MapsView CreateMapsView()
    {
        var view = new MapsView(_launcher, _host.Maps, _applicationDiscovery) { SharingEnabled = true };
        view.LaunchCompleted += (_, result) => ReportLaunch(result);
        return view;
    }

    private DiagnosticsHubView CreateDiagnosticsHubView()
    {
        var view = new DiagnosticsHubView(_applicationDiscovery, _launcher.SupportsFullDiagnosticsWorkspace);
        view.RecordApplicationRequested += async (_, args) =>
        {
            if (NavigateToMaps() is { } maps) await maps.RunUiMapRecordingAsync(args.Target);
        };
        view.ExploreApplicationRequested += (_, args) =>
        {
            var result = _launcher.OpenAmbientDiagnostics(args.Target);
            ReportLaunch(result);
            if (result.Success)
                WindowState = WindowState.Minimized;
        };
        view.OpenFullDiagnosticsRequested += (_, _) => ReportLaunch(_launcher.OpenDiagnostics());
        return view;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pageBackNavigation?.CanGoBack == true)
        {
            if (CanLeaveCurrentPage()) _pageBackNavigation.GoBack();
        }
        else if (BackTarget() is { } target)
        {
            _goingBack = true;
            try
            {
                Navigate(target);
                if (_activeRoute == target)
                {
                    while (_routeBack.TryPeek(out var route) && !CanNavigateBackTo(route)) _routeBack.Pop();
                }
            }
            finally { _goingBack = false; }
        }
        UpdateBackButton();
    }

    private bool CanNavigateBackTo(string route) => route != _activeRoute &&
        (Navigation.Any(i => i.Route == route && i.IsAvailable) || (route == "diagnostics" && ActiveProfileId == ExperienceProfileId.Diagnostics));

    private string? BackTarget()
    {
        if (_host is IShellBusinessUnitHost)
        {
            var parent = _activeRoute switch
            {
                "platform-home" or "platform-shared" => "platform-organization",
                "platform-organization" => "platform-organizations",
                "platform-organizations" => "platform-overview",
                "platform-unit" => "platform-home",
                _ => null
            };
            if (parent is not null && CanNavigateBackTo(parent)) return parent;
        }
        return _routeBack.FirstOrDefault(CanNavigateBackTo) ??
            (_host is IShellBusinessUnitHost { BusinessUnitLabel: not null } && CanNavigateBackTo("platform-unit") ? "platform-unit" : null);
    }

    private void UpdateBackButton()
    {
        if (BackButton is not null)
            BackButton.Visibility = _pageBackNavigation?.CanGoBack == true || BackTarget() is not null
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private string ReportLaunch(CapabilityLaunchResult result)
    {
        if (!result.Success && !result.Cancelled)
            MessageBox.Show(this, result.Message, _host.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
        return result.Message;
    }

    private void MicroHudButton_Click(object sender, RoutedEventArgs e)
    {
        if (_microHud is { IsVisible: true })
        {
            _microHud.Activate();
            return;
        }

        var scopes = _displayCatalog.List(new WindowInteropHelper(this).Handle);
        if (scopes.Count == 0)
        {
            MessageBox.Show(this, "No display is available for the Micro HUD.", _host.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (scopes.Count == 1)
        {
            OpenMicroHud(scopes[0]);
            return;
        }

        ShowDisplayScopeMenu(scopes);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeRestoreGlyph is not null)
            MaximizeRestoreGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    internal void OpenMicroHud()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var scopes = _displayCatalog.List(handle);
        var scope = scopes.FirstOrDefault(value => !value.IncludesAllDisplays && scopes[0].HudBounds == value.HudBounds)
            ?? scopes.FirstOrDefault(value => !value.IncludesAllDisplays)
            ?? scopes.FirstOrDefault();
        if (scope is null)
        {
            MessageBox.Show(this, "No display is available for the Micro HUD.", _host.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        OpenMicroHud(scope);
    }

    internal void OpenMicroHud(RecordingDisplayScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (_microHud is { IsVisible: true })
        {
            _microHud.Activate();
            return;
        }

        _windowStateBeforeHud = WindowState;
        _normalBoundsBeforeHud = RestoreBounds;
        _suppressHudCloseRestore = false;
        _activeRecordingDisplayScope = scope;
        MicroHudWindow? hud = null;
        try
        {
            var hudProfile = _host is IShellAssistantHost
                ? _activeProfile with { HudCommands = _activeProfile.HudCommands.Where(command => command.Id != "hud.run-workflow").Append(new ExperienceCommand("hud.assistant", "Chat", "\uE8F2")).ToArray() }
                : _activeProfile;
            hud = new MicroHudWindow(scope.HudBounds, hudProfile) { Title = _host.ProductName + " Micro HUD" };
            _microHud = hud;
            hud.RecordUiMapRequested += MicroHud_RecordUiMapRequested;
            if (_host is IShellWorkSessionsHost work)
                hud.RecordWorkSessionRequested += async (_, _) =>
                {
                    _suppressHudCloseRestore = true;
                    hud.Close();
                    try { await work.StartWorkSessionAsync(this, scope); }
                    finally { _suppressHudCloseRestore = false; }
                };
            if (_host is IShellWorkflowRunHost runtime)
                hud.RunWorkflowRequested += async (_, _) => { hud.Close(); RestoreMainWindow(); await runtime.RunWorkflowAsync(this); };
            if (_host is IShellAssistantHost assistant)
                hud.AssistantRequested += async (_, _) =>
                {
                    hud.Close(); RestoreMainWindow();
                    try { await assistant.OpenAssistantAsync(this); }
                    catch (Exception error) { MessageBox.Show(this, error.Message, "Open chat", MessageBoxButton.OK, MessageBoxImage.Error); }
                };
            hud.DiagnosticsRequested += (_, _) =>
            {
                hud.Close(); RestoreMainWindow();
                OpenWorkspaceDiagnostics();
            };
            hud.Closed += MicroHud_Closed;
            hud.Show();
            Hide();
            hud.Activate();
        }
        catch (Exception ex)
        {
            if (hud is not null)
            {
                hud.RecordUiMapRequested -= MicroHud_RecordUiMapRequested;
                hud.Closed -= MicroHud_Closed;
                hud.Close();
            }
            _microHud = null;
            _activeRecordingDisplayScope = null;
            RestoreMainWindow();
            MessageBox.Show(this, ex.GetBaseException().Message, "Micro HUD", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MicroHud_Closed(object? sender, EventArgs e)
    {
        if (sender is MicroHudWindow hud)
        {
            hud.RecordUiMapRequested -= MicroHud_RecordUiMapRequested;
            hud.Closed -= MicroHud_Closed;
        }
        if (ReferenceEquals(_microHud, sender))
            _microHud = null;
        if (ReferenceEquals(_microHud, null))
            _activeRecordingDisplayScope = null;
        if (!_suppressHudCloseRestore)
            RestoreMainWindow();
    }

    private async void MicroHud_RecordUiMapRequested(object? sender, EventArgs e)
    {
        if (sender is not MicroHudWindow hud || !ReferenceEquals(_microHud, hud))
            return;

        var displayScope = _activeRecordingDisplayScope;
        _suppressHudCloseRestore = true;
        hud.Close();
        try
        {
            var maps = NavigateToMaps();
            if (maps is not null)
                await maps.StartNewMapRecordingAsync(standalonePicker: true, displayScope: displayScope);
        }
        finally
        {
            _suppressHudCloseRestore = false;
            RestoreMainWindow();
        }
    }

    private void ShowDisplayScopeMenu(IReadOnlyList<RecordingDisplayScope> scopes)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = MicroHudButton,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = -250,
            MinWidth = 296,
        };
        AutomationProperties.SetName(menu, "Choose displays for UI Map recording");
        foreach (var scope in scopes)
        {
            var header = new Grid { MinWidth = 250, Margin = new Thickness(3, 1, 3, 1) };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = scope.HudMenuLabel,
                FontWeight = scope.IsCurrentDisplay ? FontWeights.Bold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var code = global::UiAtlas.Presentation.Appearance.Bind(new TextBlock
            {
                Text = scope.DeviceCode,
                Margin = new Thickness(16, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            }, ("Foreground", "MutedInkBrush"));
            Grid.SetColumn(code, 1);
            header.Children.Add(code);
            var item = new MenuItem { Header = header, Tag = scope, Padding = new Thickness(8, 7, 8, 7) };
            AutomationProperties.SetName(item, scope.HudMenuLabel);
            item.Click += (_, _) => OpenMicroHud(scope);
            menu.Items.Add(item);
        }
        MicroHudButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void RestoreMainWindow()
    {
        if (!IsLoaded)
            return;

        WindowState = WindowState.Normal;
        if (!_normalBoundsBeforeHud.IsEmpty && _normalBoundsBeforeHud.Width > 0 && _normalBoundsBeforeHud.Height > 0)
        {
            Left = _normalBoundsBeforeHud.Left;
            Top = _normalBoundsBeforeHud.Top;
            Width = _normalBoundsBeforeHud.Width;
            Height = _normalBoundsBeforeHud.Height;
        }
        Show();
        WindowState = _windowStateBeforeHud == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    private void SelectNavigation(ExperienceNavigationItem item)
    {
        if (IsSharedTool(item.Route) && !_sharedToolsExpanded)
        {
            _sharedToolsExpanded = true; _restoringNavigation = true;
            try { RefreshNavigationItems(); } finally { _restoringNavigation = false; }
        }
        if (Equals(NavigationList.SelectedItem, item))
            ActivateNavigation(item);
        else
            NavigationList.SelectedItem = item;
    }

    private MapsView? NavigateToMaps()
    {
        var maps = Navigation.FirstOrDefault(item => item.IsAvailable && item.Route == "maps");
        if (maps is null)
            return null;

        SelectNavigation(maps);
        return PageHost.Content as MapsView;
    }

    private void PageBackChanged(object? sender, EventArgs e)
    {
        UpdateBackButton();
        if (PageHost.Content is IShellPageBreadcrumbs) UpdateBreadcrumbs();
    }

    private void ShowPage(FrameworkElement page)
    {
        if (_pageBackNavigation is not null) _pageBackNavigation.CanGoBackChanged -= PageBackChanged;
        PageHost.Content = page;
        PageChanged?.Invoke(this, EventArgs.Empty);
        UpdateBreadcrumbs();
        _pageBackNavigation = page as IShellBackNavigation;
        if (_pageBackNavigation is not null) _pageBackNavigation.CanGoBackChanged += PageBackChanged;
        UpdateBackButton();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitorHandle, ref MonitorInfo monitorInfo);
}
