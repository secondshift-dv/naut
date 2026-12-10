using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Resources;

namespace Neuterradise.App.Ui.Figure;

public sealed record FigureSource(Guid MediaId, string? RenderPath, string? SourceSha256, ImageRef? Thumbnail);

/// <summary>Immediate durable Thumbnail with a cancellable, exclusive native scene lease.</summary>
public sealed class ProfileFigureView : Grid, IDisposable
{
    private readonly FigureRuntime? _runtime;
    private readonly Window _window;
    private readonly MediaViewStates? _viewStates;
    private readonly Guid? _profileId;
    private readonly Grid _viewport = new();
    private readonly StackPanel _controls = UI.V(4);
    private readonly TextBlock _state = UI.WrappedText(string.Empty, "caption", "textSecondary");
    private readonly Button _reset;
    private readonly Button _help;
    private readonly Button _contextReset;
    private readonly FrameworkElement _buttonRow;
    private FigurePresentationPlan? _presentation;
    private readonly Flyout _controlsHelp;
    private readonly SkImageView _thumbnail = new();
    private readonly ContentControl _host = new() { Visibility = Visibility.Collapsed };
    private FigureSource? _source;
    private FigureSource? _checkedFallbackSource;
    private readonly CatalogDb? _catalog;
    private readonly CancellationTokenSource _lifetime = new();
    private FigureViewportLease? _lease;
    private CancellationTokenSource? _cameraLoad;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _qualityLoad;
    private int _requestedLod = -1;
    private int _requestedTextureDimension;
    private bool _active;
    private bool _occluded;
    private bool _controlsOpen;
    private bool _disposed;
    private FigureCamera _camera = new();
    private int _loadedLod = -1;
    private int _loadedTextureDimension;

    public ProfileFigureView(AppServices services, Guid? profileId = null)
        : this(services.Figures, services.Window, services.Catalog.MediaViewStates, profileId, services.Catalog) { }

    public ProfileFigureView(
        FigureRuntime? runtime, Window window, MediaViewStates? viewStates = null, Guid? profileId = null,
        CatalogDb? catalog = null)
    {
        _runtime = runtime;
        _catalog = catalog;
        _window = window;
        _viewStates = viewStates;
        _profileId = profileId;
        RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        _viewport.Children.Add(_thumbnail);
        _viewport.Children.Add(_host);
        Children.Add(_viewport);
        _reset = UI.Button(
            UI.T("Figure.ResetView", "Reset view"),
            () => _lease?.ResetCamera(),
            ButtonKind.Ghost,
            "icon.action.restore");
        _reset.IsEnabled = false;
        _contextReset = UI.Button(UI.T("Figure.ResetView", "Reset view"), () => _lease?.ResetCamera(), ButtonKind.Ghost, "icon.action.restore");
        _contextReset.Visibility = Visibility.Collapsed;
        _controlsHelp = new Flyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top,
            Content = UI.V(4,
                UI.WrappedText(UI.T("Figure.Control.Rotate", "Rotate · drag"), "caption"),
                UI.WrappedText(UI.T("Figure.Control.Pan", "Pan · Shift + drag"), "caption"),
                UI.WrappedText(UI.T("Figure.Control.Zoom", "Zoom · Ctrl + wheel"), "caption"), _contextReset),
        };
        _controlsHelp.Opening += (_, _) => SetControlsOpen(true);
        _controlsHelp.Closed += (_, _) => SetControlsOpen(false);
        _help = UI.Button(UI.T("Figure.Controls", "Controls"), null, ButtonKind.Ghost);
        _help.Flyout = _controlsHelp;
        _buttonRow = UI.Grid("auto", "*,*",
            _help.Align(HorizontalAlignment.Left).At(0, 0),
            _reset.Align(HorizontalAlignment.Right).At(0, 1));
        _controls.Children.Add(_buttonRow);
        _controls.Children.Add(_state);
        _controls.Margin = new Thickness(0, 6, 0, 0);
        Grid.SetRow(_controls, 1);
        Children.Add(_controls);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        _viewport.SizeChanged += OnSizeChanged;
        if (runtime is not null)
        {
            runtime.ResourcesChanged += OnResourcesChanged;
            runtime.ModelRenderChanged += OnModelRenderChanged;
        }
    }

    public void ApplyPresentation(FigurePresentationPlan? plan)
    {
        if (_presentation == plan) return;
        _presentation = plan;
        MaxWidth = plan?.Width ?? double.PositiveInfinity;
        MaxHeight = plan?.Height ?? double.PositiveInfinity;
        _help.Visibility = plan?.ShowControls == false ? Visibility.Collapsed : Visibility.Visible;
        _reset.Visibility = plan?.ShowReset == false ? Visibility.Collapsed : Visibility.Visible;
        _contextReset.Visibility = plan?.ShowReset == false ? Visibility.Visible : Visibility.Collapsed;
        ContextFlyout = plan is { ShowControls: false } or { ShowReset: false } ? _controlsHelp : null;
        _buttonRow.Visibility = plan is { ShowControls: false, ShowReset: false } ? Visibility.Collapsed : Visibility.Visible;
        var toolbarHidden = _buttonRow.Visibility == Visibility.Collapsed;
        Grid.SetRow(_controls, toolbarHidden ? 0 : 1);
        _controls.VerticalAlignment = toolbarHidden ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        _controls.Margin = toolbarHidden ? new Thickness(0) : new Thickness(0, 6, 0, 0);
        if (plan?.ShowControls == false && _controlsOpen) _controlsHelp.Hide();
        UpdateControls();
    }

    public bool IsLive => _lease is { IsDisposed: false };
    public FigureViewportLease? ActiveLease => IsLive ? _lease : null;

    public void SetSource(FigureSource? source)
    {
        if (Equals(_source, source)) return;
        var mediaChanged = _source?.MediaId != source?.MediaId;
        if (!SameSceneSource(_source, source)) Release();
        _source = source;
        _checkedFallbackSource = null;
        if (mediaChanged)
        {
            _cameraLoad?.Cancel();
            _cameraLoad = null;
            _camera = new();
        }
        _thumbnail.Source = source?.Thumbnail;
        Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        if (mediaChanged && source is not null && _viewStates is { } states && _profileId is { } profileId)
        {
            var request = new CancellationTokenSource();
            _cameraLoad = request;
            _ = RestoreCameraAsync(states, profileId, source.MediaId, request);
        }
        UpdateControls();
        EnsureLive();
    }

    private static bool SameSceneSource(FigureSource? first, FigureSource? second) =>
        first?.MediaId == second?.MediaId
        && string.Equals(first?.RenderPath, second?.RenderPath, StringComparison.OrdinalIgnoreCase)
        && string.Equals(first?.SourceSha256, second?.SourceSha256, StringComparison.OrdinalIgnoreCase);

    private async Task RestoreCameraAsync(
        MediaViewStates states, Guid profileId, Guid mediaId, CancellationTokenSource request)
    {
        try
        {
            var camera = await states.ReadFigureAsync(profileId, mediaId, request.Token);
            if (ReferenceEquals(_cameraLoad, request)) _camera = camera;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_cameraLoad, request))
            {
                _cameraLoad = null;
                EnsureLive();
            }
            request.Dispose();
        }
    }

    public void SetActive(bool active)
    {
        _active = active;
        if (!active)
        {
            _checkedFallbackSource = null;
            Release();
            return;
        }

        if (_lease is { IsDisposed: false } lease)
        {
            lease.SetActive(!IsOccluded && IsLoaded && HasUsableViewport);
            UpdateControls();
            if (lease.IsActive) EnsureQuality();
            return;
        }

        EnsureLive();
    }

    public void SetOccluded(bool occluded)
    {
        if (_occluded == occluded) return;
        _occluded = occluded;
        ApplyOcclusion();
    }

    private bool IsOccluded => _occluded || _controlsOpen;

    private void SetControlsOpen(bool open)
    {
        _controlsOpen = open;
        ApplyOcclusion();
    }

    private void ApplyOcclusion()
    {
        // XAML dialogs/customization can cover native HWND airspace only when the child HWND is
        // hidden. Keep the lease, swapchain, scene, and camera resident so closing an in-Profile
        // overlay is an instant resume rather than a release/recreate/load cycle.
        if (_lease is { IsDisposed: false } lease)
        {
            lease.SetActive(!IsOccluded && _active && IsLoaded && HasUsableViewport);
            UpdateControls();
            if (lease.IsActive) EnsureQuality();
            return;
        }

        if (!IsOccluded) EnsureLive();
    }

    private bool HasUsableViewport => ActualWidth >= 200 && _viewport.ActualHeight >= 180;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_lease is { IsDisposed: false } lease)
        {
            lease.SetActive(_active && !IsOccluded && HasUsableViewport);
            UpdateControls();
            if (lease.IsActive) EnsureQuality();
            return;
        }
        EnsureLive();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_controlsOpen) _controlsHelp.Hide();
        // Header reflow can unload this host before the first scene finishes validating.
        // Retain both the active lease and any pending load across transient reparenting;
        // route suspension and Dispose remain the authorities that cancel and release.
        if (_active)
        {
            if (_lease is { IsDisposed: false } lease) lease.SetActive(false);
            return;
        }
        Release();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_lease is { IsDisposed: false } lease)
        {
            lease.SetActive(_active && !IsOccluded && IsLoaded && HasUsableViewport);
            UpdateControls();
            if (lease.IsActive) EnsureQuality();
            return;
        }
        if (HasUsableViewport) EnsureLive();
    }

    private void EnsureLive()
    {
        if (_disposed || !_active || IsOccluded || !IsLoaded
            || _source is not { RenderPath: not null, SourceSha256: not null } source) return;
        if (_runtime is not { IsLiveAllowed: true } runtime || runtime.Snapshot.IsDisposed
            || runtime.Snapshot.ActiveDeviceCount == 0)
        {
            if (_catalog is { } catalog && !Equals(_checkedFallbackSource, source))
            {
                _checkedFallbackSource = source;
                var ct = _lifetime.Token;
                TaskObserver.Observe(Task.Run(() => catalog.MediaAssetWrites
                    .InspectModelRenderForRefreshAsync(source.MediaId, source.RenderPath, source.SourceSha256, ct), ct),
                    "Figure.FallbackModelRenderRefresh");
            }
            return;
        }
        if (!HasUsableViewport || _cameraLoad is not null || _load is not null
            || _lease is { IsDisposed: false }) return;

        _load = new CancellationTokenSource();
        UpdateControls();
        _ = LoadObservedAsync(source, runtime, _load);
    }

    private async Task LoadObservedAsync(FigureSource source, FigureRuntime runtime, CancellationTokenSource request)
    {
        try
        {
            var (lod, textureDimension) = DesiredQuality(runtime);
            var scene = await runtime.LoadSceneAsync(source.RenderPath!, source.SourceSha256!, lod, textureDimension, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (_disposed || !_active || IsOccluded || !IsLoaded || !HasUsableViewport || !runtime.IsLiveAllowed
                || !ReferenceEquals(_load, request) || !SameSceneSource(_source, source)) return;
            _host.Visibility = Visibility.Visible;
            _lease = runtime.Attach(_host, WindowChrome.GetNativeHandle(_window));
            _lease.SetCamera(_camera);
            _lease.SetScene(scene);
            runtime.QueueModelRefresh(source.MediaId, scene);
            if (_lease is not { IsDisposed: false } || !ReferenceEquals(_load, request)) return;
            _loadedLod = lod;
            _loadedTextureDimension = textureDimension;
            _lease.CameraChanged += OnCameraChanged;
            _lease.ContextRequested = ShowHiddenControls;
            UpdateControls();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!ReferenceEquals(_load, request)) return;
            _lease?.Dispose();
            _lease = null;
            _host.Visibility = Visibility.Collapsed;
            Trace.TraceWarning("Figure remains on durable Thumbnail: {0}", exception.Message);
            runtime.RecoverDeviceLoss(exception);
        }
        finally
        {
            if (ReferenceEquals(_load, request)) _load = null;
            request.Dispose();
            UpdateControls();
        }
    }

    private (int Lod, int TextureDimension) DesiredQuality(FigureRuntime runtime)
    {
        // Keep source-detail geometry at every camera distance. Reduced geometry produced by
        // vertex clustering can be structurally valid yet visibly tear thin or articulated
        // surfaces, which made a Figure appear broken until the camera crossed into LOD0.
        // Resource scaling and close-detail refinement therefore operate on texture residency only.
        if (runtime.Tier == PresentationTier.Reduced) return (0, 1024);

        // Hysteresis keeps wheel motion around the texture boundary from thrashing scene loads.
        // A cold/recreated viewport uses the midpoint. Once high-detail textures are live,
        // crossing back requires a deliberate movement beyond the wider exit threshold.
        var close = _loadedTextureDimension switch
        {
            >= 4096 => _camera.DistanceScale < 0.78f,
            2048 => _camera.DistanceScale < 0.68f,
            _ => _camera.DistanceScale < 0.72f,
        };
        return close ? (0, 4096) : (0, 2048);
    }

    private bool ShowHiddenControls()
    {
        if (_presentation is not ({ ShowControls: false } or { ShowReset: false }) || _lease is not { IsActive: true } lease)
            return false;
        return DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_disposed && IsLoaded && !_controlsOpen && ReferenceEquals(_lease, lease) && lease.IsActive
                && _presentation is ({ ShowControls: false } or { ShowReset: false }))
                _controlsHelp.ShowAt(this);
        }) == true;
    }

    private void OnCameraChanged()
    {
        if (_lease is null) return;
        _camera = _lease.Camera;
        if (_profileId is { } profileId && _source is { } source)
            _viewStates?.SaveFigure(profileId, source.MediaId, _camera);
        EnsureQuality();
    }

    private void EnsureQuality()
    {
        if (_disposed || !_active || IsOccluded || !IsLoaded || !HasUsableViewport || _load is not null
            || _lease is not { IsDisposed: false } lease
            || _source is not { RenderPath: not null, SourceSha256: not null } source
            || _runtime is not { IsLiveAllowed: true } runtime || runtime.Snapshot.IsDisposed) return;

        var (lod, textureDimension) = DesiredQuality(runtime);
        if (_loadedLod == lod && _loadedTextureDimension == textureDimension)
        {
            _qualityLoad?.Cancel();
            return;
        }
        if (_qualityLoad is not null && _requestedLod == lod && _requestedTextureDimension == textureDimension) return;

        _qualityLoad?.Cancel();
        var request = new CancellationTokenSource();
        _qualityLoad = request;
        _requestedLod = lod;
        _requestedTextureDimension = textureDimension;
        _ = SwapQualityObservedAsync(source, runtime, lease, lod, textureDimension, request);
    }

    private async Task SwapQualityObservedAsync(
        FigureSource source,
        FigureRuntime runtime,
        FigureViewportLease lease,
        int lod,
        int textureDimension,
        CancellationTokenSource request)
    {
        try
        {
            var scene = await runtime.LoadSceneAsync(
                source.RenderPath!, source.SourceSha256!, lod, textureDimension, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (_disposed || !_active || IsOccluded || !IsLoaded
                || !ReferenceEquals(_qualityLoad, request)
                || !ReferenceEquals(_lease, lease) || lease.IsDisposed
                || !SameSceneSource(_source, source)) return;

            // FigureRenderer.Upload builds the replacement GPU scene first and only then swaps
            // renderer authority, so the existing live scene remains visible until this succeeds.
            lease.SetScene(scene);
            _loadedLod = lod;
            _loadedTextureDimension = textureDimension;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.TraceWarning("Figure quality swap kept the current live scene: {0}", exception.Message);
            if (ReferenceEquals(_lease, lease)) runtime.RecoverDeviceLoss(exception);
        }
        finally
        {
            if (ReferenceEquals(_qualityLoad, request))
            {
                _qualityLoad = null;
                _requestedLod = -1;
                _requestedTextureDimension = 0;
            }
            request.Dispose();
        }
    }

    private void OnModelRenderChanged(Guid mediaId)
    {
        if (_disposed || _source?.MediaId != mediaId) return;
        _load?.Cancel();
        _load = null;
        _qualityLoad?.Cancel();
        _qualityLoad = null;
        _loadedLod = -1;
        if (IsLive) EnsureQuality();
        else EnsureLive();
    }

    private void OnResourcesChanged()
    {
        if (_disposed || _runtime is not { } runtime) return;
        if (!runtime.IsLiveAllowed)
        {
            Release();
            return;
        }
        if (IsLive) EnsureQuality();
        else EnsureLive();
    }

    private void Release()
    {
        _load?.Cancel();
        _load = null;
        _qualityLoad?.Cancel();
        _qualityLoad = null;
        _requestedLod = -1;
        _requestedTextureDimension = 0;
        if (_lease is { } lease)
        {
            _camera = lease.Camera;
            lease.CameraChanged -= OnCameraChanged;
            lease.ContextRequested = null;
            lease.Dispose();
        }
        _lease = null;
        _loadedLod = -1;
        _loadedTextureDimension = 0;
        _host.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private void UpdateControls()
    {
        // The durable preview has its own baked stage background. Keep it for fallback,
        // but remove it from the composition once the transparent live viewport is ready.
        var live = IsLive && (_presentation is null || HasUsableViewport);
        _thumbnail.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        _reset.IsEnabled = _lease is { IsDisposed: false, IsActive: true };
        _contextReset.IsEnabled = _lease is { IsDisposed: false };
        _state.Text = live ? string.Empty : _load is not null || _cameraLoad is not null
            ? UI.T("Figure.Loading", "Loading 3D...")
            : UI.T("Figure.ThumbnailFallback", "Preview image - live 3D is unavailable");
        _state.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        _controls.Visibility = _buttonRow.Visibility == Visibility.Collapsed && live ? Visibility.Collapsed : Visibility.Visible;
    }

    public new void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _cameraLoad?.Cancel();
        _cameraLoad = null;
        Release();
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        SizeChanged -= OnSizeChanged;
        _viewport.SizeChanged -= OnSizeChanged;
        if (_runtime is { } runtime)
        {
            runtime.ResourcesChanged -= OnResourcesChanged;
            runtime.ModelRenderChanged -= OnModelRenderChanged;
        }
        _thumbnail.Source = null;
    }
}
