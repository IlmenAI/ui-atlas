using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Runtime.InteropServices;
using UiAtlas.Core.Contracts;
using UiAtlas.Core.Recording;
using UiAtlas.Core.Recording.Windows;

namespace UiAtlas.Core.Cli;

internal sealed partial class RecordingHighlightOverlay
{
    private IReadOnlyList<MapperHighlight> _mapperHighlights = [];
    private IReadOnlyList<AutomationObservation> _mapperMsaaEvidence = [];
    private IReadOnlyList<MapperHighlight> _mapperVisualGrids = [];
    private IReadOnlyList<AutomationObservation> _mapperControls = [];
    private IReadOnlyList<FieldObservation> _fieldObservations = [];
    private FrameObservation? _fieldSourceFrame;
    private WindowObservation? _fieldSourceSurface;
    private bool _fieldSourceMatchesLiveSurface;
    private long _mapperObservationRevision;
    private long _mapperVisualEpoch;
    private readonly HashSet<MapperHighlightKind> _hiddenMapperKinds = [MapperHighlightKind.Fields];
    private readonly Dictionary<string, Window> _gridHitWindows = new(StringComparer.Ordinal);
    private MapperGridInspector? _gridInspector;
    private MapperLegendWindow? _mapperLegend;
    private RectI? _mapperCaptureRoot;
    private bool _mapperUsesVisibleFrameBounds;
    private long _mapperSurfaceHwnd;
    private bool _mapperTargetVisible = true;
    private bool _mapperEnabled;
    private bool _mapperNeedsRefresh;
    private long _mapperRevision;
    private bool _gridExplorationActive;
    internal Func<Func<CancellationToken, Task<GridImageExplorationResult>>, CancellationToken, Task<GridImageExplorationResult>>? ExplorationRunner { get; set; }
    internal Func<CancellationToken, Task>? HideRecorderForExploration { get; set; }
    internal Action? RestoreRecorderAfterExploration { get; set; }
    internal Action<string, DataGridReviewContext, GridSchemaReview>? SaveReviewedDataGrid { get; set; }
    internal FrameObservation? GridEvidenceFrame { get; set; }
    internal Func<FrameObservation, byte[]?>? RecordedFramePixels { get; set; }
    internal Action? ResumeAfterGridInspector { get; set; }
    internal Action<bool>? GridReviewActiveChanged { get; set; }
    internal IReadOnlyList<MapperHighlight> MapperHighlights => _mapperHighlights;
    internal MapperGridInspector? GridInspector => _gridInspector;
    internal MapperLegendWindow? MapperLegend => _mapperLegend;
    internal IReadOnlyCollection<Window> GridHitWindows => _gridHitWindows.Values;

    internal void SetFieldObservations(IReadOnlyList<FieldObservation> fields, FrameObservation? sourceFrame = null)
    {
        var snapshot = fields.ToArray();
        Post(() =>
        {
            _fieldObservations = snapshot;
            _fieldSourceFrame = sourceFrame;
            _fieldSourceSurface = sourceFrame is null ? null : ResolveMapperSurface(sourceFrame);
            _fieldSourceMatchesLiveSurface = false;
            _mapperHighlights = _mapperHighlights.Where(item => item.Kind != MapperHighlightKind.Fields)
                .Concat(CurrentFieldHighlights(_mapperSurfaceHwnd)).ToArray();
            RefreshMapperTarget();
            RenderHighlights();
        });
    }

    private IReadOnlyList<MapperHighlight> CurrentFieldHighlights(long surfaceHwnd) =>
        _fieldSourceFrame is not { } frame || _fieldSourceSurface?.Hwnd != surfaceHwnd ? [] :
            MapperHighlightModel.BuildFieldsFromFrame(frame, surfaceHwnd, _fieldObservations,
                hwnd => WindowCatalog.IsSameProcessWindow(_target, hwnd) &&
                    WindowCatalog.GetTopLevelHandle((nint)hwnd).ToInt64() == surfaceHwnd);

    private bool IsMapperKindVisible(MapperHighlightKind kind) => !_hiddenMapperKinds.Contains(kind);

    private void SetMapperKindVisible(MapperHighlightKind kind, bool visible)
    {
        var changed = visible ? _hiddenMapperKinds.Remove(kind) : _hiddenMapperKinds.Add(kind);
        if (!changed) return;
        RenderHighlights();
        UpdateMapperWindowVisibility();
    }

    public void ReplaceMapperHighlights(RectI root, FrameObservation frame)
    {
        var observationRevision = Interlocked.Increment(ref _mapperObservationRevision);
        var surface = ResolveMapperSurface(frame);
        var surfaceHwnd = ResolveMapperSurfaceHwnd(_target.Hwnd, surface);
        if (surfaceHwnd != frame.Window.Hwnd) root = surface.Bounds;
        // Native fallback enumerates handles/geometry only; it sends no input and performs no OCR.
        IReadOnlyList<AutomationObservation> hints = [];
        try { hints = NativeGridHostDiscovery.Collect(WindowCatalog.Resolve(surfaceHwnd)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        var automation = MapperMsaaGeometry.ProjectLive(surface, MapperHighlightModel.FrameControls(frame, surfaceHwnd,
            hwnd => WindowCatalog.IsSameProcessWindow(_target, hwnd)
                && WindowCatalog.GetTopLevelHandle((nint)hwnd).ToInt64() == surfaceHwnd));
        var current = frame.Trigger == "mapped-resume-baseline" ? hints : automation.Concat(hints).ToArray();
        var pixels = RecordedFramePixels?.Invoke(frame);
        if (_dispatcher is null || _dispatcher.HasShutdownStarted) return;
        Post(() =>
        {
            if (_windowClosed || observationRevision != Volatile.Read(ref _mapperObservationRevision)) return;
            _mapperEnabled = true;
            _mapperUsesVisibleFrameBounds = !string.IsNullOrEmpty(frame.NativeEpisodeEntry);
            if (automation.Count == 0 && frame.AutomationStatus != "ok" &&
                _mapperCaptureRoot == root && _mapperSurfaceHwnd == surfaceHwnd)
            {
                // A screenshot-only / unavailable observation is not evidence that controls vanished.
                RequestMapperRefresh(invalidateVisual: false);
                return;
            }
            ApplyMapperSnapshot(root, surfaceHwnd, current,
                TabHighlightLayerResolver.ResolveVisibleLayerKey(surface, automation));
            Console.WriteLine($"Mapper overlay: surface=0x{surfaceHwnd:X}; root={root.X},{root.Y},{root.Width},{root.Height}; " +
                $"hostHints={hints.Count}; nativeGrids={_mapperHighlights.Count(g => g.Kind == MapperHighlightKind.NativeGrid)}; " +
                $"gridCandidates={_mapperHighlights.Count(g => g.Kind == MapperHighlightKind.GridCandidate)}.");
            RefreshMapperTarget();
            RenderHighlights();
            if (pixels is { Length: > 0 })
                _ = DiscoverMapperGridsAsync(root, surface, frame, current, pixels, observationRevision, _mapperVisualEpoch);
        });
    }

    private async Task DiscoverMapperGridsAsync(RectI root, WindowObservation surface, FrameObservation frame,
        IReadOnlyList<AutomationObservation> controls, byte[] pixels, long observationRevision, long visualEpoch)
    {
        try
        {
            var grids = await Task.Run(() => MapperGridDiscovery.Discover(frame, surface, controls, pixels)).ConfigureAwait(false);
            Post(() =>
            {
                if (_windowClosed || observationRevision != Volatile.Read(ref _mapperObservationRevision) ||
                    visualEpoch != _mapperVisualEpoch || _currentRootBounds != root || _mapperSurfaceHwnd != surface.Hwnd) return;
                var visible = AutomationObservationVisibility.FilterEffectivelyVisible(_mapperControls);
                var currentGrids = grids.Where(g => visible.Any(c => MapperGridDiscovery.SameHost(g.Control, c))).ToArray();
                ApplyMapperSnapshot(root, surface.Hwnd, _mapperControls, _visibleLayerKey, currentGrids);
                RefreshMapperTarget();
                RenderHighlights();
                Console.WriteLine($"Mapper grid discovery: frame={frame.Sequence}; visualCandidates={grids.Count}.");
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or NotSupportedException)
        { Console.WriteLine($"Mapper grid discovery unavailable: {ex.GetType().Name}."); }
    }

    private void ApplyMapperSnapshot(RectI root, long surfaceHwnd, IReadOnlyList<AutomationObservation> controls, string layer,
        IReadOnlyList<MapperHighlight>? visualGrids = null)
    {
        // Table review owns its selection from the initial candidate through naming.
        // A passive refresh must not dismiss this modal flow before Explore starts.
        // Explore still freshly validates the live target before any scrolling.
        if (_gridExplorationActive || _gridInspector is not null) return;
        if (_mapperSurfaceHwnd != surfaceHwnd || _visibleLayerKey != layer) _mapperVisualEpoch++;
        _mapperRevision++;
        _mapperCaptureRoot = root;
        _currentRootBounds = root;
        _mapperSurfaceHwnd = surfaceHwnd;
        _visibleLayerKey = layer;
        _mapperControls = controls;
        _mapperVisualGrids = visualGrids ?? [];
        _mapperHighlights = MapperHighlightModel.Build(root, controls, _mapperVisualGrids)
            .Concat(CurrentFieldHighlights(surfaceHwnd)).ToArray();
        _mapperMsaaEvidence = controls.Where(MapperHighlightModel.IsMsaa).ToArray();
        _mapperNeedsRefresh = false;
        if (_gridInspector is not null)
        {
            var selection = _mapperHighlights.FirstOrDefault(g => g.IsGrid && g.Id == _gridInspector.Selection.Id);
            if (selection is not null) _gridInspector.Update(selection);
            // An occluded UIA table may disappear from a passive snapshot. Keep the
            // selected inspector until the app itself can provide a current view;
            // Explore still resolves and validates the live target before input.
            else if (WindowCatalog.GetTopLevelHandle(NativeMethods.GetForegroundWindow()).ToInt64() == surfaceHwnd)
                _gridInspector.Close();
        }
        SyncGridHitWindows();
    }

    private void RefreshMapperFromLiveSurface(RectI rootBounds, WindowTarget surface,
        IReadOnlyList<AutomationObservation> automation, IReadOnlyList<AutomationObservation> hints,
        string layer, bool layerChanged, long expectedRevision, RectI? probedSurfaceBounds = null)
    {
        // An older background probe must not replace a newer recorded observation.
        if (!_mapperEnabled || _mapperRevision != expectedRevision || !_mapperTargetVisible) return;
        // Compare with the origin frozen before the background probe. Re-reading
        // DWM here could make stale controls appear to belong to a newly moved window.
        if (_currentRootBounds != rootBounds)
        { RequestMapperRefresh(invalidateVisual: false); return; }
        var surfaceBounds = probedSurfaceBounds ?? rootBounds;
        if (probedSurfaceBounds is not null)
        {
            try
            {
                if (!WindowCatalog.IsSameProcessWindow(_target, surface.Hwnd) ||
                    !NativeMethods.IsWindowVisible((nint)surface.Hwnd) ||
                    MapperRootBounds(WindowCatalog.Resolve(surface.Hwnd)) != surfaceBounds)
                { RequestMapperRefresh(invalidateVisual: false); return; }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { RequestMapperRefresh(invalidateVisual: false); return; }
        }
        var sameSurface = !layerChanged && surface.Hwnd == _mapperSurfaceHwnd &&
            _mapperCaptureRoot is { } captured && captured.Width == surfaceBounds.Width && captured.Height == surfaceBounds.Height;
        // A passive UIA query cannot retract a different provider's response.
        // Preserve its full parent chain for visibility checks until the next
        // recorded observation, surface transition or layer/size change.
        var msaa = sameSurface ? _mapperMsaaEvidence.Select(c => c with { Bounds = CurrentBounds(c.Bounds) }) : [];
        var visual = sameSurface && !_mapperNeedsRefresh
            ? _mapperHighlights.Where(g => g.Kind != MapperHighlightKind.Fields && MapperHighlightModel.IsVisual(g.Control))
                .Select(g => g.Control with { Bounds = CurrentBounds(g) })
            : [];
        var visible = AutomationObservationVisibility.FilterEffectivelyVisible(automation);
        var grids = sameSurface && !_mapperNeedsRefresh ? _mapperVisualGrids
            .Select(g => g with { Bounds = CurrentBounds(g), Control = g.Control with { Bounds = CurrentBounds(g.Control.Bounds) } })
            .Where(g => visible.Any(c => MapperGridDiscovery.SameHost(g.Control, c))).ToArray() : [];
        ApplyMapperSnapshot(surfaceBounds, surface.Hwnd, automation.Concat(hints).Concat(msaa).Concat(visual).ToArray(), layer, grids);
        RefreshMapperOcclusion();
        RenderHighlights();
    }

    private void RequestMapperRefresh(bool invalidateVisual = true)
    {
        if (invalidateVisual) _mapperVisualEpoch++;
        _mapperNeedsRefresh |= invalidateVisual;
        _lastVisibleLayerRefreshUtc = DateTimeOffset.MinValue;
    }

    internal static long ResolveMapperSurfaceHwnd(long selectedHwnd, WindowObservation observed) =>
        observed.IsVisible && !observed.IsMinimized && !observed.IsCloaked &&
        observed.Bounds.Width > 0 && observed.Bounds.Height > 0 ? observed.Hwnd : selectedHwnd;

    internal static WindowObservation ResolveMapperSurface(FrameObservation frame) =>
        (frame.ScopedWindows ?? [frame.Window]).Where(window => window.ProcessId == frame.Window.ProcessId &&
            (window.Hwnd == frame.Window.Hwnd || window.RootOwnerHwnd == frame.Window.RootOwnerHwnd) &&
            window.IsVisible && !window.IsMinimized && !window.IsCloaked && window.Bounds is { Width: > 0, Height: > 0 })
        .OrderByDescending(window => window.IsEnabled).ThenBy(window => window.ZOrder).FirstOrDefault() ?? frame.Window;

    private void ClearMapperHighlights()
    {
        Interlocked.Increment(ref _mapperObservationRevision);
        _mapperRevision++;
        _mapperHighlights = [];
        _mapperMsaaEvidence = [];
        _mapperVisualGrids = [];
        _mapperControls = [];
        _fieldObservations = [];
        _fieldSourceFrame = null;
        _fieldSourceSurface = null;
        _fieldSourceMatchesLiveSurface = false;
        _mapperCaptureRoot = null;
        foreach (var window in _gridHitWindows.Values) window.Close();
        _gridHitWindows.Clear();
        _gridClipState.Clear();
        _gridInspector?.Close();
        _gridInspector = null;
        RequestMapperRefresh();
    }

    private RectI CurrentBounds(MapperHighlight item) => item.Kind == MapperHighlightKind.Fields
        ? item.Bounds : CurrentBounds(item.Bounds);

    private RectI CurrentBounds(RectI bounds) => _mapperCaptureRoot is not { } captured ? bounds :
        bounds with { X = bounds.X + _currentRootBounds.X - captured.X,
            Y = bounds.Y + _currentRootBounds.Y - captured.Y };

    private void SyncGridHitWindows()
    {
        var grids = _mapperHighlights.Where(g => g.IsGrid).ToArray();
        foreach (var id in _gridHitWindows.Keys.Where(id => !grids.Any(g => g.Id == id)).ToArray())
        {
            _gridHitWindows[id].Close();
            _gridClipState.Remove(_gridHitWindows[id]);
            _gridHitWindows.Remove(id);
        }
        foreach (var grid in grids)
        {
            if (!_gridHitWindows.TryGetValue(grid.Id, out var hit))
            {
                hit = global::UiAtlas.Presentation.Appearance.Bind(new Window { Title = "UiAtlas inspect grid", WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                    ShowInTaskbar = false, ShowActivated = false, Topmost = true, Cursor = Cursors.Hand }, ("Background", "PanelBrush"));
                var id = grid.Id;
                hit.PreviewMouseDown += (_, e) =>
                {
                    e.Handled = true;
                    if (e.ChangedButton != MouseButton.Left) return;
                    var selected = _mapperHighlights.FirstOrDefault(g => g.Id == id);
                    if (selected is not null && _mapperTargetVisible) InspectGrid(selected);
                };
                hit.PreviewMouseUp += (_, e) => e.Handled = true;
                hit.SourceInitialized += (_, _) => ConfigureMapperWindow(hit, noActivate: true);
                _gridHitWindows.Add(id, hit);
            }
            PositionGridHitWindow(hit, CurrentBounds(grid));
        }
        UpdateMapperWindowVisibility();
    }

    private void PositionGridHitWindow(Window window, RectI bounds)
    {
        if (_window is null || !TryProjectToOverlayRect(bounds, out var projected)) return;
        // PointFromScreen uses the overlay's monitor DPI and also handles negative screen coordinates.
        window.Left = _window.Left + projected.Left;
        window.Top = _window.Top + projected.Top;
        window.Width = projected.Width;
        window.Height = projected.Height;
    }

    internal void InspectGrid(MapperHighlight selected)
    {
        if (!selected.IsGrid || !IsMapperKindVisible(selected.Kind)) return;
        if (_gridInspector is null)
        {
            var inspector = new MapperGridInspector(selected);
            try { inspector.AutoAnalyze = new AzureHeaderSettingsStore().Load().AutoAnalyze; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or AzureHeaderException)
            { Console.Error.WriteLine("Header reading preferences could not be loaded. Manual review remains available."); }
            inspector.SourceInitialized += (_, _) => ConfigureMapperWindow(inspector, noActivate: true);
            inspector.Explore = ExploreGridAsync;
            inspector.SaveDataGrid = (name, review) =>
            {
                var context = inspector.ReviewContext ?? throw new InvalidOperationException("grid-review-context-missing");
                var save = SaveReviewedDataGrid ?? throw new InvalidOperationException("recording-workspace-unavailable");
                save(name, context, review);
            };
            inspector.NamingStarted += () => { ConfigureMapperWindow(inspector, noActivate: false); PositionInspector(); };
            inspector.Finished += () => { GridReviewActiveChanged?.Invoke(false); ResumeAfterGridInspector?.Invoke(); };
            inspector.ExplorationStateChanged += () => { if (!inspector.IsExploring) PositionInspector(); };
            inspector.Closed += (_, _) => { if (ReferenceEquals(_gridInspector, inspector)) _gridInspector = null; };
            _gridInspector = inspector;
            GridReviewActiveChanged?.Invoke(true);
        }
        else if (_gridInspector.Result is null && !_gridInspector.IsExploring && !_gridInspector.IsReviewingSchema) _gridInspector.Update(selected);
        PositionInspector();
        UpdateMapperWindowVisibility();
        if (_gridInspector is { AutoAnalyze: true, Result: null, IsExploring: false } automatic)
            automatic.Dispatcher.BeginInvoke(new Action(() => { if (automatic.IsVisible && automatic.Result is null) _ = automatic.StartExplorationAsync(); }));
    }

    private void PositionInspector()
    {
        if (_gridInspector is null || _gridInspector.UserPositioned || _window is null) return;
        if (_gridInspector.IsVisible)
        {
            // SizeToContent is authoritative only after Show/layout. Each HWND can
            // also have a different monitor DPI from the desktop-wide overlay.
            _gridInspector.UpdateLayout();
            var physical = ReadPhysicalBounds(_gridInspector);
            var selected = CurrentBounds(_gridInspector.Selection);
            var rootBounds = _currentRootBounds;
            var physicalWidth = Math.Min(physical.Width, rootBounds.Width);
            var physicalHeight = Math.Min(physical.Height, rootBounds.Height);
            var x = Math.Clamp(selected.X + selected.Width - physicalWidth - 14,
                rootBounds.X, rootBounds.X + rootBounds.Width - physicalWidth);
            var y = Math.Clamp(selected.Y + selected.Height - physicalHeight - 14,
                rootBounds.Y, rootBounds.Y + rootBounds.Height - physicalHeight);
            PositionPhysicalGridWindow(_gridInspector, new(x, y, physicalWidth, physicalHeight));
            return;
        }
        if (!TryProjectToOverlayRect(CurrentBounds(_gridInspector.Selection), out var grid)) return;
        var width = _gridInspector.Width;
        _gridInspector.Measure(new Size(width, double.PositiveInfinity));
        var height = _gridInspector.DesiredSize.Height;
        var left = _window.Left + grid.Right - width - 14;
        var top = _window.Top + grid.Bottom - height - 14;
        // Clamp to the selected application's visible rectangle, including monitors left of the primary.
        if (TryProjectToOverlayRect(_currentRootBounds, out var root))
        {
            left = Math.Max(_window.Left + root.Left, left);
            top = Math.Max(_window.Top + root.Top, top);
        }
        _gridInspector.Left = left;
        _gridInspector.Top = top;
    }

    private static void ConfigureMapperWindow(Window window, bool noActivate)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var style = GetWindowLong(hwnd, GwlExStyle);
        // Review is an interactive app window even while the recorder HUD is hidden.
        // Pure drawing/hit overlays remain tool windows excluded from app switching.
        style = window is MapperGridInspector ? style & ~WsExToolWindow : style | WsExToolWindow;
        if (noActivate) style |= WsExNoActivate;
        else style &= ~WsExNoActivate;
        _ = SetWindowLong(hwnd, GwlExStyle, style);
        // User screenshots include Mapper. Its capture/input scopes explicitly hide all owned windows.
    }

    private void UpdateMapperWindowVisibility()
    {
        var sessionVisible = Volatile.Read(ref _captureVisibleRequested) != 0 &&
            Volatile.Read(ref _screenshotVisibilityHolds) == 0;
        var visible = _mapperTargetVisible && sessionVisible && !_gridExplorationActive;
        var inputEnabled = Volatile.Read(ref _automationTransparencyHolds) == 0;
        foreach (var (id, window) in _gridHitWindows)
        {
            var grid = _mapperHighlights.FirstOrDefault(g => g.Id == id);
            if (visible && grid is not null && IsMapperKindVisible(grid.Kind))
            {
                if (!window.IsVisible) window.Show();
                PositionPhysicalGridWindow(window, CurrentBounds(grid));
                ApplyGridInputClip(window, CurrentBounds(grid));
                SetMapperInputEnabled(window, inputEnabled);
            }
            else window.Hide();
        }
        if (_gridInspector is not null)
        {
            if (visible && IsMapperKindVisible(_gridInspector.Selection.Kind) || _gridExplorationActive && _mapperTargetVisible)
            {
                if (!_gridInspector.IsVisible) _gridInspector.Show();
                if (!_gridExplorationActive) PositionInspector();
            }
            else _gridInspector.Hide();
            SetMapperInputEnabled(_gridInspector, inputEnabled);
        }
        if (sessionVisible && _mapperEnabled && _window is not null && !_gridExplorationActive && _gridInspector is null)
        {
            if (_mapperLegend is null)
            {
                var legend = new MapperLegendWindow(IsMapperKindVisible, SetMapperKindVisible);
                legend.SourceInitialized += (_, _) => ConfigureMapperWindow(legend, noActivate: false);
                _window.Closed += (_, _) => { legend.Close(); _mapperLegend = null; };
                _mapperLegend = legend;
            }
            if (!_mapperLegend.IsVisible) _mapperLegend.Show();
            _mapperLegend.Place(_currentRootBounds);
            SetMapperInputEnabled(_mapperLegend, inputEnabled);
        }
        else _mapperLegend?.Hide();
    }

    private Task<GridImageExplorationResult> ExploreGridAsync(MapperHighlight selection,
        IProgress<AcquisitionProgress> progress, CancellationToken cancellation) => ExplorationRunner is { } runner
        ? runner(token => _dispatcher!.InvokeAsync(() => ExploreGridCoreAsync(selection, progress, token)).Task.Unwrap(), cancellation)
        : ExploreGridCoreAsync(selection, progress, cancellation);

    private async Task<GridImageExplorationResult> ExploreGridCoreAsync(MapperHighlight selection,
        IProgress<AcquisitionProgress> progress, CancellationToken cancellation)
    {
        if (_gridExplorationActive) throw new InvalidOperationException("operation-busy");
        var inspector = _gridInspector ?? throw new InvalidOperationException("inspector-closed");
        var bounds = CurrentBounds(selection);
        // Leave Stop outside the captured table. This window never reclaims foreground.
        inspector.UpdateLayout();
        var size = ReadPhysicalBounds(inspector);
        RectI desktop;
        var previousDpi = SetThreadDpiAwarenessContext((nint)(-4));
        try { desktop = new(NativeMethods.GetSystemMetrics(76), NativeMethods.GetSystemMetrics(77),
            NativeMethods.GetSystemMetrics(78), NativeMethods.GetSystemMetrics(79)); }
        finally { if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi); }
        var places = new[]
        {
            new RectI(bounds.X + bounds.Width + 12, bounds.Y, size.Width, size.Height),
            new RectI(bounds.X - size.Width - 12, bounds.Y, size.Width, size.Height),
            new RectI(bounds.X, bounds.Y - size.Height - 12, size.Width, size.Height),
            new RectI(bounds.X, bounds.Y + bounds.Height + 12, size.Width, size.Height)
        };
        var place = places.FirstOrDefault(p => MapperHighlightModel.Contains(desktop, p));
        if (place is null || !place.IsValid) throw new InvalidOperationException("no-room-for-explorer");
        PositionPhysicalGridWindow(inspector, place);
        var window = _mapperSurfaceHwnd == 0 ? _target.Hwnd : _mapperSurfaceHwnd;
        var host = MapperGridDiscovery.HostHwnd(selection.Control);
        if (host == 0) host = window;
        var surface = WindowCatalog.Resolve(window);
        var retainedHost = GridEvidenceFrame is { } evidence
            ? MapperGridDiscovery.ResolveRetainedHost(selection, evidence, bounds) : null;
        inspector.ReviewContext = new(DataGridTargetBinding.DescribeLocator(window, host), _visibleLayerKey,
            new(selection.Control.ClassName, selection.Control.AutomationId, selection.Control.ControlType, selection.Control.Name),
            bounds with { X = bounds.X - surface.Bounds.X, Y = bounds.Y - surface.Bounds.Y },
            IsUiaNative: selection.Kind == MapperHighlightKind.NativeGrid,
            SourceFrame: retainedHost is null ? null : GridEvidenceFrame!.Sequence, SourceEvidenceId: retainedHost?.RuntimeId);
        _gridExplorationActive = true;
        _mapperRevision++;
        var directory = System.IO.Path.Combine((Environment.GetEnvironmentVariable("UIMAPS_LOCAL_DATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            "UiAtlas", "GridExplorations", Guid.NewGuid().ToString("N"));
        var recorderHidden = false;
        var overlayHidden = false;
        try
        {
            await HideForScreenshotAsync(cancellation).ConfigureAwait(false);
            overlayHidden = true;
            if (HideRecorderForExploration is { } hideRecorder)
            { await hideRecorder(cancellation).ConfigureAwait(false); recorderHidden = true; }
            // Allow the Explore button's release to finish before arming the takeover guard.
            await Task.Delay(200, cancellation).ConfigureAwait(false);
            using var targetWindow = await GridExplorationWindowScope.EnterAsync(_target, window, cancellation).ConfigureAwait(false);
            await inspector.Dispatcher.InvokeAsync(() =>
            {
                // Activation raises the app above other topmost windows; keep Stop reachable without taking focus.
                _ = NativeMethods.SetWindowPos(new WindowInteropHelper(inspector).Handle, NativeMethods.HwndTopMost,
                    0, 0, 0, 0, 0x0213);
            });
            _ = DwmFlush();
            await Task.Delay(20, cancellation).ConfigureAwait(false);
            var worker = typeof(RecordingHighlightOverlay).Assembly.Location;
            return await Task.Run(() => new GridImageExplorer(worker).ExploreAsync(window, host, bounds,
                selection.Name, directory, progress, cancellation), cancellation).ConfigureAwait(false);
        }
        finally
        {
            _gridExplorationActive = false;
            if (recorderHidden) RestoreRecorderAfterExploration?.Invoke();
            if (overlayHidden) RestoreAfterScreenshot();
            if (_dispatcher is { HasShutdownStarted: false } dispatcher)
                await dispatcher.InvokeAsync(() => { if (!_windowClosed) { RequestMapperRefresh(); PositionInspector(); } });
        }
    }

    private static void SetMapperInputEnabled(Window window, bool enabled)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        var style = GetWindowLong(handle, GwlExStyle);
        var updated = enabled ? style & ~WsExTransparent : style | WsExTransparent;
        if (style != updated) _ = SetWindowLong(handle, GwlExStyle, updated);
        if (NativeMethods.IsWindowEnabled(handle) != enabled) _ = EnableWindow(handle, enabled);
    }

    private static void PositionPhysicalGridWindow(Window window, RectI bounds)
    {
        // A hit window can be on a different-DPI monitor than the desktop-wide drawing window.
        // Its input rectangle must match physical evidence, not another HWND's DIP scale.
        var previous = SetThreadDpiAwarenessContext((nint)(-4));
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (ReadPhysicalBounds(window) == bounds) return;
            _ = NativeMethods.SetWindowPos(handle, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0014);
        }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    internal static RectI ReadPhysicalBounds(Window window)
    {
        var previous = SetThreadDpiAwarenessContext((nint)(-4));
        try
        {
            _ = NativeMethods.GetWindowRect(new WindowInteropHelper(window).Handle, out var r);
            return new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    internal static RectI ResolveLiveRootBounds(WindowTarget target, bool useVisibleFrameBounds) => useVisibleFrameBounds
        ? WindowSnapshotCapture.VisibleFrameBounds(target) : target.Bounds;

    private RectI MapperRootBounds(WindowTarget target) => ResolveLiveRootBounds(target, _mapperUsesVisibleFrameBounds);

    private void RefreshMapperTarget()
    {
        if (_window is null) return;
        var visible = false;
        try
        {
            var target = WindowCatalog.Resolve(_target.Hwnd);
            if (_mapperEnabled && _mapperSurfaceHwnd != 0 && _mapperSurfaceHwnd != _target.Hwnd)
            {
                // Follow the dialog itself, including moves outside its owner's
                // rectangle. Never translate dialog controls with the main HWND.
                if (WindowCatalog.IsSameProcessWindow(_target, _mapperSurfaceHwnd) &&
                    NativeMethods.IsWindowVisible((nint)_mapperSurfaceHwnd))
                    target = WindowCatalog.Resolve(_mapperSurfaceHwnd);
                else
                {
                    ClearMapperHighlights();
                    _mapperSurfaceHwnd = _target.Hwnd;
                }
            }
            var targetBounds = MapperRootBounds(target);
            var observed = WindowSnapshotCapture.Observe(target);
            // Field IDs belong to their own sampling response. Keep their exact geometry,
            // and wait for a fresh sample after a move or resize instead of translating
            // them with an unrelated full mapper observation.
            _fieldSourceMatchesLiveSurface = _fieldSourceSurface is { } fieldSurface &&
                fieldSurface.Hwnd == target.Hwnd && fieldSurface.Bounds ==
                    ResolveLiveRootBounds(target, !string.IsNullOrEmpty(_fieldSourceFrame?.NativeEpisodeEntry));
            visible = target.ProcessId == _target.ProcessId && target.ProcessStartedUtc == _target.ProcessStartedUtc &&
                observed.IsVisible && !observed.IsMinimized && !observed.IsCloaked;
            if (!visible)
            {
                _mapperTargetVisible = false;
                RenderHighlights();
                UpdateMapperWindowVisibility();
                return;
            }
            if (_mapperCaptureRoot is { } captured &&
                (captured.Width != targetBounds.Width || captured.Height != targetBounds.Height))
            {
                Console.WriteLine($"Mapper overlay invalidated: target size changed from {captured.Width}x{captured.Height} to {targetBounds.Width}x{targetBounds.Height}.");
                ClearMapperHighlights();
                RenderHighlights();
            }
            var moved = _currentRootBounds != targetBounds;
            _currentRootBounds = targetBounds;
            // A destroyed/hidden/replaced native host invalidates its old hit region immediately.
            foreach (var item in _mapperHighlights.Where(g => g.IsGrid).ToArray())
            {
                var host = MapperGridDiscovery.HostHwnd(item.Control);
                if (host == 0 || host == _mapperSurfaceHwnd || host == _target.Hwnd) continue;
                _ = NativeMethods.GetWindowThreadProcessId((nint)host, out var process);
                if (process != _target.ProcessId || !NativeMethods.IsWindowVisible((nint)host) ||
                    !NativeMethods.GetWindowRect((nint)host, out var hostRect) ||
                    !MapperHighlightModel.Equivalent(CurrentBounds(item.Control.Bounds), new RectI(hostRect.Left, hostRect.Top,
                        hostRect.Right - hostRect.Left, hostRect.Bottom - hostRect.Top)))
                {
                    // Replacing one grid must not erase all the other controls or stop refreshes.
                    _mapperHighlights = _mapperHighlights.Where(g => g.Id != item.Id).ToArray();
                    _mapperRevision++;
                    RequestMapperRefresh();
                    if (_gridInspector?.Selection.Id == item.Id) _gridInspector.Close();
                    SyncGridHitWindows();
                    RenderHighlights();
                }
            }
            if (moved)
            {
                foreach (var grid in _mapperHighlights.Where(g => g.IsGrid))
                    if (_gridHitWindows.TryGetValue(grid.Id, out var hit)) PositionGridHitWindow(hit, CurrentBounds(grid));
                PositionInspector();
                RenderHighlights();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { ClearMapperHighlights(); }
        if (_mapperTargetVisible != visible)
        {
            _mapperTargetVisible = visible;
            RenderHighlights();
        }
        RefreshMapperOcclusion();
        UpdateMapperWindowVisibility();
    }

    private void RenderMapperHighlights()
    {
        if (_canvas is null || !_mapperTargetVisible) return;
        var sharedBounds = _mapperHighlights.Where(h => h.Kind is MapperHighlightKind.Uia or MapperHighlightKind.Msaa &&
                IsMapperKindVisible(h.Kind)).GroupBy(CurrentBounds)
            .Where(g => g.Select(h => h.Kind).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var item in _mapperHighlights)
        {
            if (!IsMapperKindVisible(item.Kind)) continue;
            if (item.Kind == MapperHighlightKind.Fields && !_fieldSourceMatchesLiveSurface) continue;
            if (!TryProjectToOverlayRect(CurrentBounds(item), out var rect)) continue;
            var brush = MapperGridInspector.Brush(item.Color);
            if (item.Kind == MapperHighlightKind.ComputerVision)
            {
                var length = Math.Min(9, Math.Min(rect.Width, rect.Height) / 3);
                foreach (var (x, y, dx, dy) in new[] { (rect.Left, rect.Top, 1, 1), (rect.Right, rect.Top, -1, 1),
                    (rect.Left, rect.Bottom, 1, -1), (rect.Right, rect.Bottom, -1, -1) })
                    _canvas.Children.Add(new Polyline { Points = [new(x + dx * length, y), new(x, y), new(x, y + dy * length)],
                        Stroke = brush, StrokeThickness = 1.5, IsHitTestVisible = false });
            }
            else
            {
                if (item.Kind == MapperHighlightKind.Fields)
                {
                    // Separate this annotation from an underlying blue UIA outline.
                    var halo = new Rectangle { Width = rect.Width, Height = rect.Height,
                        Stroke = Brushes.White, StrokeThickness = 4, RadiusX = 3, RadiusY = 3,
                        Opacity = .9, IsHitTestVisible = false };
                    Canvas.SetLeft(halo, rect.Left); Canvas.SetTop(halo, rect.Top);
                    _canvas.Children.Add(halo);
                }
                var border = new Rectangle { Width = rect.Width, Height = rect.Height, Fill = Brushes.Transparent,
                    Stroke = brush, StrokeThickness = item.IsGrid ? 2.5 : item.Kind == MapperHighlightKind.Fields ? 2 : 1.25,
                    RadiusX = item.Kind == MapperHighlightKind.Fields ? 3 : 0,
                    RadiusY = item.Kind == MapperHighlightKind.Fields ? 3 : 0, IsHitTestVisible = false };
                if (item.Kind is MapperHighlightKind.Uia or MapperHighlightKind.Msaa && sharedBounds.Contains(CurrentBounds(item)))
                {
                    border.StrokeDashArray = [3, 3];
                    border.StrokeDashOffset = item.Kind == MapperHighlightKind.Uia ? 0 : 3;
                }
                if (item.Kind == MapperHighlightKind.GridCandidate) border.StrokeDashArray = [4, 3];
                if (item.Kind == MapperHighlightKind.Fields && !item.ChangeObserved) border.StrokeDashArray = [3, 2];
                Canvas.SetLeft(border, rect.Left); Canvas.SetTop(border, rect.Top);
                _canvas.Children.Add(border);
                if (item.Kind == MapperHighlightKind.Fields && item.ChangeObserved)
                {
                    var dot = new Ellipse { Width = 6, Height = 6, Fill = brush,
                        Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
                    Canvas.SetLeft(dot, rect.Right - 3); Canvas.SetTop(dot, rect.Top - 3);
                    _canvas.Children.Add(dot);
                }
            }
            if (item.IsGrid)
            {
                var label = new Border { Background = brush, CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 3, 7, 3), MaxWidth = Math.Max(60, rect.Width),
                    Child = global::UiAtlas.Presentation.Appearance.Bind(new TextBlock { Text = "▦  " + item.Label + " · " + item.Name,
FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }, ("Foreground", "AccentTextBrush")) };
                Canvas.SetLeft(label, rect.Left + 3); Canvas.SetTop(label, rect.Top + 3);
                _canvas.Children.Add(label);
            }
        }
    }
}
