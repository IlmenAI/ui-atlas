using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using UiAtlas.Core.Storage;
using UiAtlas.Catalog;
using UiAtlas.Launcher;
using UiAtlas.Shell;
using UiAtlas.Shell.Catalog;
using UIMaps.Application.Core;
using UIMaps.Application.Views;
using Xunit;

namespace UiAtlas.Shell.Tests;

public sealed class LauncherTests
{
    [Fact]
    public void AtlasGroupsRecordingsWithoutChangingTheirAuthorityReferences()
    {
        var first = new MapsLibraryRecord(new UIMaps.Protocol.V3.MapLibraryEntry { ApplicationRef = "authority:first", MapDraftRef = "draft:first" }, null, null, null)
            { DisplayApplicationRef = "atlas:app:example" };
        var second = new MapsLibraryRecord(new UIMaps.Protocol.V3.MapLibraryEntry { ApplicationRef = "authority:second", MapDraftRef = "draft:second" }, null, null, null)
            { DisplayApplicationRef = "atlas:app:example" };
        var application = Assert.Single(MapsLibraryViewModel.BuildGroups([first, second]));
        Assert.Equal(2, application.Maps.Count);
        Assert.Equal("authority:first", first.Entry.ApplicationRef);
        Assert.Equal("authority:second", second.Entry.ApplicationRef);
    }
    [Fact]
    public void StartupPreferenceIsExplicitAndCommandOverrideIsTemporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "atlas-launcher-" + Guid.NewGuid().ToString("N"));
        try
        {
            var preferences = new LauncherPreferences(Path.Combine(root, "startup.json"));
            var catalog = new LocalArtifactCatalog(Path.Combine(root, "catalog"));
            Assert.Equal(ExperienceProfileId.Maps, preferences.Load());
            preferences.Save(ExperienceProfileId.Diagnostics);
            var host = new AtlasShellHost(catalog: catalog, preferences: preferences);
            Assert.Equal("diagnostics", host.StartupRoute);
            Assert.Equal("maps", new AtlasShellHost(ExperienceProfileId.Maps, catalog, preferences).StartupRoute);
            Assert.Equal(ExperienceProfileId.Diagnostics, preferences.Load());
            Assert.Throws<ArgumentException>(() => preferences.Save(ExperienceProfileId.Work));
            Assert.Throws<ArgumentException>(() => LauncherPreferences.ParseWorkspace(["--workspace", "work"]));
            Assert.Null(LauncherPreferences.ParseWorkspace([]));
            Assert.Equal(ExperienceProfileId.Diagnostics, LauncherPreferences.ParseWorkspace(["--workspace", "diagnostics"]));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void AtlasCompositionShowsSharedWindowAndAllItsPagesWithoutMapLockServices()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "atlas-ui-" + Guid.NewGuid().ToString("N"));
            Application? app = null;
            ShellWindow? window = null;
            try
            {
                app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/UiAtlas.Shell;component/ShellTheme.xaml") });
                RecordingAppendUiTests.AppendDuringRefreshOpensPickerAndIgnoresObsoleteRefreshFailure();
                var host = new AtlasShellHost(catalog: new LocalArtifactCatalog(root), preferences: new LauncherPreferences(Path.Combine(root, "startup.json")));
                window = new ShellWindow(host) { ShowActivated = false };
                window.Show();
                Assert.True(window.IsVisible);
                Assert.Equal("UI Atlas", window.Title);
                Assert.Equal("maps", window.ActiveRoute);
                var selector = Assert.IsType<ComboBox>(window.FindName("ProfileSelector"));
                Assert.Equal(new[] { ExperienceProfileId.Maps, ExperienceProfileId.Diagnostics }, selector.Items.Cast<ExperienceProfileOption>().Select(value => value.Id));
                var page = Assert.IsType<ContentControl>(window.FindName("PageHost"));
                var mapsView = Assert.IsType<MapsView>(page.Content);
                var store = new SharingStore(root);
                store.Update(s => s with { Repositories = [new("company/shared", "private", true)] });
                var sharingEntry = Assert.IsType<Button>(mapsView.FindName("SharingEntry"));
                Assert.Equal(Visibility.Visible, sharingEntry.Visibility);
                sharingEntry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                var sharingPanel = Assert.IsType<ContentControl>(mapsView.FindName("SharingPanel"));
                var sharingView = Assert.IsType<MapSharingView>(sharingPanel.Content);
                var layout = Assert.IsType<DockPanel>(sharingView.Content);
                var list = Assert.IsType<StackPanel>(layout.Children.OfType<ScrollViewer>().Single().Content);
                Button RowButton(string name) => list.Children.OfType<Border>().SelectMany(b => ((Grid)b.Child).Children.OfType<Button>())
                    .Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name);
                RowButton("Open Repositories").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var repoMenu = RowButton("company/shared actions").ContextMenu!;
                Assert.NotNull(RowButton("Open company/shared"));
                repoMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Disconnect")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Empty(store.Read().Repositories);
                mapsView.GoBack();
                Assert.NotNull(RowButton("Open Repositories"));
                mapsView.GoBack();
                Assert.False(mapsView.CanGoBack);
                selector.SelectedItem = selector.Items.Cast<ExperienceProfileOption>().Single(value => value.Id == ExperienceProfileId.Diagnostics);
                Assert.Equal("diagnostics", window.ActiveRoute);
                selector.SelectedItem = selector.Items.Cast<ExperienceProfileOption>().Single(value => value.Id == ExperienceProfileId.Maps);
                Assert.Equal("maps", window.ActiveRoute);
                window.Navigate("recordings");
                var recordingsView = Assert.IsType<AtlasRecordingsView>(page.Content);
                recordingsView.SetRecordings([
                    new("word-1", DateTimeOffset.Now, "complete", "WINWORD", 128, "map-1"),
                    new("booking-1", DateTimeOffset.Now.AddDays(-1), "complete", "prowin32", 96, "map-2"),
                    new("slides-1", DateTimeOffset.Now.AddDays(-2), "complete", "POWERPNT", 84, "map-3"),
                    new("excel-1", DateTimeOffset.Now.AddDays(-3), "complete", "EXCEL", 112, null),
                    new("word-2", DateTimeOffset.Now.AddDays(-4), "complete", "WINWORD", 76, null),
                    new("archived-1", DateTimeOffset.Now.AddDays(-5), "complete", "EXCEL", 64, null, true),
                ]);
                window.UpdateLayout();
                var recordingList = Assert.IsType<ItemsControl>(recordingsView.FindName("RecordingList"));
                Assert.Equal(5, recordingList.Items.Count);
                if (Environment.GetEnvironmentVariable("UIATLAS_RECORDINGS_QA_DIR") is { Length: > 0 } recordingQa)
                {
                    Directory.CreateDirectory(recordingQa);
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var image = File.Create(Path.Combine(recordingQa, "recordings-library.png"));
                    encoder.Save(image);
                }
                var search = Assert.IsType<TextBox>(recordingsView.FindName("SearchBox"));
                search.Text = "word";
                Assert.Equal(2, recordingList.Items.Count);
                search.Text = "";
                var status = Assert.IsType<ComboBox>(recordingsView.FindName("StatusFilter"));
                status.SelectedItem = status.Items.Cast<ComboBoxItem>().Single(item => Equals(item.Content, "Archived"));
                Assert.Single(recordingList.Items.Cast<object>());
                window.Navigate("diagnostics");
                Assert.IsType<DiagnosticsHubView>(page.Content);
                var calc = new RecordableApplicationTarget(42, 10, "Calc", "Untitled — Calc", "soffice.bin", "Display", new System.Drawing.Rectangle(0, 0, 800, 600));
                var diagnostics = new DiagnosticsHubView(new SelectedApplications(calc));
                diagnostics.RefreshTargets();
                var record = (Button)diagnostics.FindName("RecordButton");
                RecordableApplicationTarget? selectedTarget = null;
                diagnostics.RecordApplicationRequested += (_, args) => selectedTarget = args.Target;
                Assert.True(record.IsEnabled);
                record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(calc, selectedTarget);
                ((ListBox)diagnostics.FindName("ApplicationsList")).SelectedIndex = -1;
                Assert.False(record.IsEnabled);
                window.Navigate("settings");
                var settingsView = Assert.IsType<AtlasSettingsView>(page.Content);
                var settingsScroll = Assert.IsType<ScrollViewer>(settingsView.Content);
                var readiness = Assert.IsType<DockPanel>(settingsScroll.Content).Children.OfType<MapReadinessSettingsPanel>().Single();
                var toggle = Assert.IsType<StackPanel>(readiness.Content).Children.OfType<CheckBox>().Single();
                Assert.False(toggle.IsChecked);
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.True(new MapReadinessSettingsStore(root).Load().RequireReview);
                window.UpdateLayout();
                if (Environment.GetEnvironmentVariable("UIATLAS_SETTINGS_QA_DIR") is { Length: > 0 } qa)
                {
                    Directory.CreateDirectory(qa);
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth,
                        (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var image = File.Create(Path.Combine(qa, "atlas-readiness-setting.png"));
                    encoder.Save(image);
                }
                var reopened = new MapReadinessSettingsPanel(root);
                Assert.True(Assert.IsType<StackPanel>(reopened.Content).Children.OfType<CheckBox>().Single().IsChecked);
                toggle.IsChecked = false;
                toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.False(new MapReadinessSettingsStore(root).Load().RequireReview);
                window.Navigate("maps");
                Assert.Throws<ArgumentException>(() => window.Navigate("integrations"));
                var businessWindow = new ShellWindow(new BusinessUnitHost(host));
                try
                {
                    businessWindow.OpenWorkspaceDiagnostics();
                    businessWindow.Navigate("platform-assistant");
                    var back = (Button)businessWindow.FindName("BackButton");
                    Assert.Equal(Visibility.Visible, back.Visibility);
                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("diagnostics", businessWindow.ActiveRoute);
                    Assert.IsType<DiagnosticsHubView>(((ContentControl)businessWindow.FindName("PageHost")).Content);
                    businessWindow.Navigate("evaluations");
                    businessWindow.Navigate("self-improvement-runs");
                    Assert.Equal("self-improvement-runs", businessWindow.ActiveRoute);
                    var library = Assert.IsType<TextBlock>(((ContentControl)businessWindow.FindName("PageHost")).Content);
                    Assert.Equal("organization/self-improvement-runs", library.Text);
                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("evaluations", businessWindow.ActiveRoute);
                }
                finally { businessWindow.Close(); }
                Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), assembly => assembly.GetName().Name is "UIMaps.Application" or "UIMaps.LocalServices");
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
            catch (Exception error) { failure = error; }
            finally { window?.Close(); app?.Shutdown(); if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Shared shell did not complete startup and navigation.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
    private sealed class BusinessUnitHost(IShellHost atlas) : IShellHost, IShellBusinessUnitHost, IShellAssistantHost, IShellPlatformHost, IShellOrganizationHost
    {
        public string ProductName => "MapLock";
        public string BusinessUnitLabel => "Test unit";
        public string OrganizationId => "existing-organization";
        public IReadOnlyList<ShellOrganization> Organizations() => [new(OrganizationId, "Existing organization")];
        public event EventHandler? OrganizationChanged { add { } remove { } }
        public void SelectOrganization(string? id) { }
        public FrameworkElement CreateOrganizationView(string route, Window owner, Action<string> navigate)
            => new TextBlock { Text = "organization/" + route };
        public ExperienceProfileCatalog Profiles => atlas.Profiles;
        public ExperienceProfileId StartupProfile => ExperienceProfileId.Diagnostics;
        public string StartupRoute => "platform-unit";
        public IUiMapsCapabilityLauncher Launcher => atlas.Launcher;
        public IMapsLibrarySource Maps => atlas.Maps;
        public IRecordableApplicationDiscovery Applications => atlas.Applications;
        public IRecordingDisplayCatalog Displays => atlas.Displays;
        public FrameworkElement CreateSettingsView() => atlas.CreateSettingsView();
        public FrameworkElement CreateRecordingsView() => atlas.CreateRecordingsView();
        public FrameworkElement CreatePlatformView(string route, Window owner) => new TextBlock { Text = route };
        public Task OpenAssistantAsync(Window owner) => Task.CompletedTask;
        public void LeaveBusinessUnit() { }
    }

    private sealed class SelectedApplications(params RecordableApplicationTarget[] targets) : IRecordableApplicationDiscovery
    {
        public IReadOnlyList<RecordableApplicationTarget> Discover(RecordingDisplayScope? displayScope = null) => targets;
    }
}
