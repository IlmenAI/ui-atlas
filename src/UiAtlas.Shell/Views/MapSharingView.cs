using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using UiAtlas.Catalog;
using UiAtlas.Shell.Catalog;
using UIMaps.Application.Core;

namespace UIMaps.Application.Views;

internal sealed class MapSharingView : UserControl
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 16L << 20 };
    private readonly AtlasCatalogClient _catalog;
    private readonly SharingStore _store;
    private readonly IMapsLibrarySource _source;
    private readonly Action<MapsLibraryRecord> _openMap;
    private readonly Stack<Func<Task>> _pages = new();
    private readonly StackPanel _body = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 0) };
    private CancellationTokenSource _lifetime = new();
    private CancellationToken Token => _lifetime.Token;
    private bool _busy;
    private DirectoryInfo? _prepared;

    public MapSharingView(IMapsLibrarySource source, Action<MapsLibraryRecord> openMap, Action navigationChanged, MapsLibraryRecord? publish = null)
    {
        _source = source;
        _openMap = openMap;
        _catalog = source is AtlasMapsLibrarySource atlas ? atlas.Client : new AtlasCatalogClient();
        _store = new SharingStore(_catalog.Root);
        var layout = new DockPanel();
        DockPanel.SetDock(_status, Dock.Bottom);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        layout.Children.Add(_status);
        layout.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        _pages.Push(publish is null ? Home : () => PublishOptions(publish));
        Loaded += async (_, _) =>
        {
            if (_lifetime.IsCancellationRequested) { _lifetime.Dispose(); _lifetime = new(); }
            await Run(_pages.Peek());
            navigationChanged();
        };
        Unloaded += (_, _) => { _lifetime.Cancel(); if (!_busy) ClearPrepared(); };
    }

    public bool Back()
    {
        if (_busy) return true;
        if (_pages.Count <= 1) return false;
        _pages.Pop();
        _ = Run(_pages.Peek());
        return true;
    }

    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _body.IsEnabled = false;
        _status.Text = "Working…";
        try { await action(); if (_status.Text == "Working…") _status.Text = ""; }
        catch (OperationCanceledException) { _status.Text = "Operation cancelled."; }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _busy = false; _body.IsEnabled = true; if (!IsLoaded) ClearPrepared(); }
    }

    private Task Open(Func<Task> page) { _pages.Push(page); return page(); }
    private async Task<GitHubMaps> GitHub()
    {
        var account = _store.Read().Account;
        return new GitHubMaps(Http, account is null ? null : await GitHubCredentials.Token(account, Token));
    }

    private void Page(string title)
    {
        ClearPrepared();
        _body.Children.Clear();
        var heading = Text(title, 36);
        heading.FontWeight = FontWeights.SemiBold;
        heading.SetResourceReference(FontFamilyProperty, "HeadingFontFamily");
        _body.Children.Add(heading);
    }
    private static TextBlock Text(string value, double size = 14) => new() { Text = value, FontSize = size,
        TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 5) };
    private void Note(string value) => _body.Children.Add(Text(value));
    private static Button Button(string label, Func<Task> action, Func<Func<Task>, Task> run)
    {
        var button = new Button { Content = label, Margin = new(0, 5, 8, 5), Padding = new(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty, "SecondaryActionButtonStyle");
        button.Click += async (_, _) => await run(action);
        return button;
    }
    private void Action(string label, Func<Task> action) => _body.Children.Add(Button(label, action, Run));
    private void Row(string title, string detail, Func<Task> details, params (string Label, Func<Task> Act)[] actions)
    {
        var row = new Grid { Margin = new(3, 4, 3, 4) };
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var labels = new StackPanel();
        var caption = Text(title, 16);
        caption.FontWeight = FontWeights.SemiBold;
        labels.Children.Add(caption);
        if (detail.Length != 0) labels.Children.Add(Text(detail, 13));
        row.Children.Add(labels);
        var menu = new ContextMenu();
        foreach (var item in actions.Prepend(("Details", details)))
        {
            var option = new MenuItem { Header = item.Item1 };
            option.Click += async (_, _) => await Run(item.Item2);
            menu.Items.Add(option);
        }
        var more = new Button { Content = "…", ContextMenu = menu, MinWidth = 38, Height = 34, Margin = new(6) };
        more.SetResourceReference(StyleProperty, "SecondaryActionButtonStyle");
        AutomationProperties.SetName(more, title + " actions");
        more.Click += (_, _) => { menu.PlacementTarget = more; menu.Placement = PlacementMode.Bottom; menu.IsOpen = true; };
        Grid.SetColumn(more, 1);
        row.Children.Add(more);
        var next = Button("❯", details, Run);
        AutomationProperties.SetName(next, "Open " + title);
        Grid.SetColumn(next, 2);
        next.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(next);
        var border = new Border { Child = row, Padding = new(8, 2, 8, 2), BorderThickness = new(0, 0, 0, 1) };
        border.SetResourceReference(BorderBrushProperty, "LineBrush");
        _body.Children.Add(border);
    }

    private Task Home()
    {
        Page("Map sharing");
        Row("Discover", "Find map releases in connected repositories", () => Open(() => Discover(null)));
        Row("On this machine", "Installed revisions and editable workspaces", () => Open(Installed));
        Row("Publish", "Share a Ready map from this library", () => Open(PublishMaps));
        Row("Repositories", "Manage connected GitHub repositories", () => Open(Repositories));
        Row("GitHub account", _store.Read().Account ?? "Browsing public repositories", () => Open(Account));
        return Task.CompletedTask;
    }

    private Task Account()
    {
        Page("GitHub account");
        var current = _store.Read().Account;
        if (current is not null)
        {
            Note("Connected as " + current);
            Action("Disconnect account", () => { _store.Update(s => s with { Account = null }); return Account(); });
        }
        else Note("Sign in to discover private repositories and publish maps.");
        Note("GitHub username");
        var name = new TextBox { Text = current ?? "", MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(name, "GitHub username");
        _body.Children.Add(name);
        Action("Sign in with GitHub", async () =>
        {
            var login = name.Text.Trim();
            await GitHubCredentials.Login(login, Token);
            var api = new GitHubMaps(Http, await GitHubCredentials.Token(login, Token));
            var verified = await api.Account(Token);
            if (!verified.Equals(login, StringComparison.OrdinalIgnoreCase)) throw new IOException("GitHub returned a different account. Select the intended account.");
            _store.Update(s => s with { Account = verified });
            await Account();
        });
        return Task.CompletedTask;
    }

    private Task Repositories()
    {
        Page("Repositories");
        Action("Connect repository", () => Open(Connect));
        var repos = _store.Read().Repositories;
        if (repos.Length == 0) Note("Connect a public, company or personal GitHub repository to discover its maps.");
        foreach (var repo in repos)
            Row(repo.Name, repo.Visibility, () => Open(() => Repository(repo)), ("Disconnect", () => Disconnect(repo)));
        return Task.CompletedTask;
    }

    private Task Disconnect(MapRepository repo)
    {
        _store.Update(s => s with { Repositories = s.Repositories.Where(r => r.Name != repo.Name).ToArray() });
        return Repositories();
    }

    private Task Connect()
    {
        Page("Connect repository");
        Note("GitHub repository URL or owner/name");
        var input = new TextBox();
        AutomationProperties.SetName(input, "GitHub repository");
        _body.Children.Add(input);
        Action("Look up repository", async () =>
        {
            var repo = await (await GitHub()).Repository(input.Text, Token);
            await Open(() => ConfirmRepository(repo));
        });
        Action("GitHub account", () => Open(Account));
        return Task.CompletedTask;
    }

    private Task ConfirmRepository(MapRepository repo)
    {
        Page(repo.Name);
        Note($"Visibility: {repo.Visibility}   ·   Access: {(repo.CanPublish ? "Read and publish" : "Read")}");
        if (_store.Read().Repositories.Any(r => r.Name == repo.Name)) Note("Already connected on this machine.");
        else Action("Connect repository", async () =>
        {
            _store.Update(s => s with { Repositories = s.Repositories.Where(r => r.Name != repo.Name).Append(repo).ToArray() });
            _pages.Pop(); // Lookup result
            _pages.Pop(); // Repository input
            await _pages.Peek()();
        });
        return Task.CompletedTask;
    }

    private async Task Repository(MapRepository saved)
    {
        Page(saved.Name);
        var repo = await (await GitHub()).Repository(saved.Name, Token);
        Note($"Visibility: {repo.Visibility}   ·   Access: {(repo.CanPublish ? "Read and publish" : "Read")}");
        Action("Discover maps", () => Open(() => Discover(repo)));
    }

    private async Task Discover(MapRepository? selected)
    {
        Page(selected is null ? "Discover" : selected.Name);
        Action("Refresh releases", _pages.Peek());
        var repos = selected is null ? _store.Read().Repositories : [selected];
        if (repos.Length == 0) { Note("Connect a repository to discover its releases."); Action("Repositories", () => Open(Repositories)); return; }
        var api = await GitHub();
        var count = 0;
        foreach (var repo in repos)
        {
            try
            {
                foreach (var release in await api.Discover(repo.Name, Token))
                {
                    count++;
                    Row(release.Manifest.Application, repo.Name + "  ·  " + Short(release.Manifest.Revision) + (release.Editable ? "  ·  Workspace available" : "  ·  Revision only"),
                        () => Open(() => Release(release)));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Note(repo.Name + " — " + ex.Message); }
        }
        if (count == 0) Note("No map releases loaded.");
    }

    private static string Short(string revision) => revision.Split(':').Last()[..12];
    private Task Release(MapRelease release)
    {
        Page(release.Manifest.Application);
        Note(release.Repository);
        Note(release.Manifest.Revision);
        if (!string.IsNullOrWhiteSpace(release.Manifest.Notes)) Note(release.Manifest.Notes);
        foreach (var asset in release.Manifest.Assets) Note($"{asset.Name}  ·  {asset.Bytes:N0} bytes");
        Note("A read-only install includes the reviewed map. Features that inspect original observations or bind recorded workflows require the workspace.");
        Action("Install read-only revision", () => Install(release, false));
        if (release.Editable)
        {
            Note("The editable workspace includes its original source evidence and history.");
            Action("Install editable workspace", () => Install(release, true));
        }
        else Note("Read-only because the publisher included the revision alone.");
        return Task.CompletedTask;
    }

    private async Task Install(MapRelease release, bool editable)
    {
        var stage = Directory.CreateTempSubdirectory("atlas-sharing-");
        try
        {
            await (await GitHub()).Download(release, stage.FullName, editable, Token);
            var installed = await _catalog.RequestAsync(new CatalogRequest("sharing-install", _catalog.Root, SourcePath: stage.FullName,
                RevisionRef: release.Manifest.Revision) { IncludeRecordingSources = editable }, Token);
            var id = installed.MapId ?? throw new IOException("Missing catalog receipt.");
            var rows = await _source.LoadAsync(Token);
            var draft = rows.FirstOrDefault(r => r.CatalogMapId == id && r.Entry.LatestMapRevisionRef == release.Manifest.Revision)?.Entry.MapDraftRef;
            var receipt = new MapReceipt(release.Repository, release.Manifest.Application, release.Manifest.Revision,
                editable, id, DateTimeOffset.UtcNow, draft);
            _store.Update(s =>
            {
                var prior = s.Receipts.FirstOrDefault(r => r.Repository == receipt.Repository && r.Revision == receipt.Revision && r.Editable == editable);
                receipt = prior ?? receipt;
                return prior is null ? s with { Receipts = s.Receipts.Append(receipt).ToArray() } : s;
            });
            await Open(() => Receipt(receipt));
        }
        finally { stage.Delete(true); }
    }

    private async Task Installed()
    {
        Page("On this machine");
        var maps = (await _source.LoadAsync(Token)).Where(r => !r.Entry.Archived).ToArray();
        var receipts = _store.Read().Receipts;
        var visible = receipts.Where(r => maps.Any(m => m.CatalogMapId == r.MapId)).ToArray();
        var own = maps.Where(m => m.Entry.MapDraftRef.Length > 0 && !visible.Any(r => r.MapId == m.CatalogMapId)).ToArray();
        if (own.Length == 0 && visible.Length == 0) Note("Record a map or install a release to see it here.");
        if (own.Length > 0 || visible.Any(r => r.Editable)) Section("Editable workspaces");
        foreach (var map in own)
            Row(MapName(map), map.Entry.IsReady ? "Local workspace · Ready to publish" : "Local workspace · Draft", () => Open(() => LocalDetails(map)));
        foreach (var receipt in visible.Where(r => r.Editable)) InstalledRow(receipt);
        if (visible.Any(r => !r.Editable)) Section("Read-only revisions");
        foreach (var receipt in visible.Where(r => !r.Editable)) InstalledRow(receipt);
    }

    private void Section(string title)
    {
        var heading = Text(title, 21);
        heading.Margin = new(0, 20, 0, 5);
        heading.FontWeight = FontWeights.SemiBold;
        _body.Children.Add(heading);
    }

    private void InstalledRow(MapReceipt receipt) => Row(receipt.Application, receipt.Repository + "  ·  " + Short(receipt.Revision),
        () => Open(() => Receipt(receipt)));

    private Task LocalDetails(MapsLibraryRecord map)
    {
        Page(MapName(map));
        Note("Editable workspace on this machine");
        if (map.Entry.LatestMapRevisionRef.Length > 0) Note(map.Entry.LatestMapRevisionRef);
        EditorActions(map);
        return Task.CompletedTask;
    }

    private void EditorActions(MapsLibraryRecord map)
    {
        Action("Open UI Map Editor", async () => _openMap(await new AtlasMapsLibrarySource(_catalog).LoadDetailsAsync(map, Token)));
        if (map.Entry.IsReady && !map.Entry.Archived) Action("Publish this revision", () => Open(() => PublishOptions(map)));
        else Note("Mark the saved map Ready in the Maps library to publish it.");
    }

    private async Task Receipt(MapReceipt receipt)
    {
        Page(receipt.Application);
        Note("Installed from " + receipt.Repository);
        Note(receipt.Revision);
        Note("Installed " + receipt.InstalledAt.ToLocalTime().ToString("g"));
        var rows = (await _source.LoadAsync(Token)).Where(r => r.CatalogMapId == receipt.MapId && !r.Entry.Archived);
        var map = receipt.Editable && !string.IsNullOrEmpty(receipt.DraftRef) ?
            rows.FirstOrDefault(r => r.Entry.MapDraftRef == receipt.DraftRef) :
            rows.FirstOrDefault(r => r.Entry.LatestMapRevisionRef == receipt.Revision && (!receipt.Editable || r.Entry.MapDraftRef.Length > 0));
        if (map is null) { Note("This map is no longer available in the current library."); return; }
        if (receipt.Editable)
        {
            Note("Editable workspace. Save changes in the UI Map Editor and mark the updated revision Ready before publishing.");
            if (map.Entry.LatestMapRevisionRef != receipt.Revision) Note("Current local revision: " + map.Entry.LatestMapRevisionRef);
            EditorActions(map);
        }
        else
        {
            Note("Read-only. Editing and publishing require the author's workspace. Install the editable workspace if the publisher offers it.");
            Action("View revision", async () => _openMap(await new AtlasMapsLibrarySource(_catalog).LoadDetailsAsync(map, Token)));
        }
    }

    private async Task PublishMaps()
    {
        Page("Publish a UI map");
        var ready = (await _source.LoadAsync(Token)).Where(r => r.Entry.IsReady && !r.Entry.Archived && r.Entry.MapDraftRef.Length > 0 && r.Entry.LatestMapRevisionRef.Length > 0).ToArray();
        if (ready.Length == 0) Note("Mark a map Ready in the Maps library to publish it.");
        foreach (var record in ready)
            Row(MapName(record), Short(record.Entry.LatestMapRevisionRef), () => Open(() => PublishOptions(record)));
    }
    private static string MapName(MapsLibraryRecord record) => string.IsNullOrWhiteSpace(record.FriendlyName) ?
        record.Entry.ApplicationDisplayName : record.FriendlyName;
    private Task PublishOptions(MapsLibraryRecord record)
    {
        Page("Publish " + MapName(record));
        var state = _store.Read();
        if (state.Account is null) { Action("Sign in with GitHub", () => Open(Account)); return Task.CompletedTask; }
        if (state.Repositories.Length == 0) { Action("Connect repository", () => Open(Connect)); return Task.CompletedTask; }
        Note("Destination repository");
        var destinations = new ComboBox { ItemsSource = state.Repositories, DisplayMemberPath = "Name", SelectedIndex = 0 };
        AutomationProperties.SetName(destinations, "Destination repository");
        _body.Children.Add(destinations);
        Note("Release notes");
        var notes = new TextBox { MaxLength = 2000, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 50 };
        AutomationProperties.SetName(notes, "Release notes");
        _body.Children.Add(notes);
        var full = new CheckBox { Content = "Include full editable workspace", IsEnabled = record.Entry.MapDraftRef.Length > 0, Margin = new(0,12,0,8) };
        _body.Children.Add(full);
        Note("The revision includes mapped labels and references. The optional workspace adds all source recordings, screenshots, raw captured text and edit history.");
        Action("Review publication", async () =>
        {
            var repo = await (await GitHub()).Repository(((MapRepository)destinations.SelectedItem).Name, Token);
            if (!repo.CanPublish) throw new IOException("This account needs write access to the selected repository.");
            await Open(() => Review(record, repo, full.IsChecked == true, notes.Text.Trim()));
        });
        return Task.CompletedTask;
    }

    private void ClearPrepared()
    {
        if (_prepared is null) return;
        _prepared.Delete(true);
        _prepared = null;
    }

    private async Task Review(MapsLibraryRecord record, MapRepository repo, bool editable, string notes)
    {
        Page("Review publication");
        var stage = Directory.CreateTempSubdirectory("atlas-sharing-");
        _prepared = stage;
        var revision = record.Entry.LatestMapRevisionRef;
        await _catalog.RequestAsync(new CatalogRequest("sharing-export", _catalog.Root, MapId: record.CatalogMapId,
            SourcePath: stage.FullName, RevisionRef: revision) { IncludeRecordingSources = editable }, Token);
        var revisionFile = new FileInfo(Path.Combine(stage.FullName, GitHubMaps.RevisionFile));
        Note($"{MapName(record)} → {repo.Name} ({repo.Visibility})");
        Note(revision);
        if (notes.Length > 0) Note(notes);
        Note($"{revisionFile.Name}  ·  {revisionFile.Length:N0} bytes. Mapped labels and reviewed values are included.");
        Action("Inspect revision", () =>
        {
            using var input = revisionFile.OpenRead();
            var frozen = UIMaps.Protocol.V3.UiMapRevision.Parser.ParseFrom(input);
            new MapViewerWindow(record with { Revision = frozen, Draft = null, Session = null, LocalPath = null, IsSummary = false }) { Owner = Window.GetWindow(this) }.Show();
            return Task.CompletedTask;
        });
        var workspace = new FileInfo(Path.Combine(stage.FullName, GitHubMaps.WorkspaceFile));
        var evidence = new StackPanel();
        _body.Children.Add(evidence);
        var consent = new CheckBox { Content = $"I reviewed the files for {repo.Name} ({repo.Visibility})", Margin = new(0, 10, 0, 5) };
        const string excluded = "Original recordings, screenshots and edit history are excluded.";
        if (editable)
        {
            using var archive = ZipFile.OpenRead(workspace.FullName);
            var recordings = archive.Entries.Count(e => e.Name.EndsWith(".mlrec", StringComparison.OrdinalIgnoreCase));
            evidence.Children.Add(Text($"{workspace.Name}  ·  {workspace.Length:N0} bytes. Includes {recordings} recording bundle(s), with their screenshots and raw text, and the workspace's edit history."));
            evidence.Children.Add(Button("Exclude all source evidence", () =>
            {
                workspace.Delete();
                editable = false;
                evidence.Children.Clear();
                evidence.Children.Add(Text(excluded));
                consent.IsChecked = false;
                return Task.CompletedTask;
            }, Run));
        }
        else evidence.Children.Add(Text(excluded));
        _body.Children.Add(consent);
        var publish = Button("Publish release", async () =>
        {
            await (await GitHub()).Publish(repo.Name, MapName(record), revision, stage.FullName, editable, Token, notes);
            Page("Release published");
            Note(MapName(record) + " is available from " + repo.Name + ".");
            Note(revision);
            Action("Discover releases", () => Open(() => Discover(repo)));
        }, Run);
        publish.IsEnabled = false;
        consent.Checked += (_, _) => publish.IsEnabled = true;
        consent.Unchecked += (_, _) => publish.IsEnabled = false;
        _body.Children.Add(publish);
    }
}
