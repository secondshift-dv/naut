using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Input;
using Neuterradise.App.Faces;
using Neuterradise.App.Gallery;
using Neuterradise.App.Home;
using Neuterradise.App.Import;
using Neuterradise.App.Import.Intake;
using Neuterradise.App.Localization;
using Neuterradise.App.Maintenance;
using Neuterradise.App.Presentation;
using Neuterradise.App.Profiles;
using Neuterradise.App.Settings;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Resources;
using Neuterradise.App.SystemServices.Storage;
using Neuterradise.App.SystemServices.Cache;
using Neuterradise.App.Trash;
using Windows.System;

namespace Neuterradise.App.Ui;

/// <summary>
/// The product shell below the native Windows title bar: primary navigation (Home, Gallery, Import,
/// Settings — no global
/// sidebar), a content host that keeps the four top-level surfaces warm, a bounded LRU for contextual
/// surfaces, and the overlay / Customization / toast layers. Interaction feeds the ResourceGovernor.
/// </summary>
public sealed partial class ProductRoot : Grid
{
    private const int ContextualCapacity = 3;

    private readonly AppServices _services;
    private readonly Grid _content = new();
    private readonly Grid _presentationWorkspace = new();
    private readonly Grid _overlayLayer = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _toasts = new() { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 20, 20), IsHitTestVisible = false };
    private readonly Dictionary<Border, DispatcherTimer> _toastTimers = [];
    private readonly Dictionary<Type, Surface> _topLevel = [];
    private readonly LinkedList<(AppRoute Route, Surface Surface)> _contextual = new();
    private readonly ConditionalWeakTable<Surface, NativeControlScan> _nativeControlScans = new();

    private sealed class NativeControlScan
    {
        public AppRoute? Route;
        public ThemeRuntime? Theme;
    }
    private readonly List<(AppRoute Route, LivingNavigationButton Button, string LabelKey, string Fallback)> _navButtons = [];
    private readonly Grid _customizationLayer = new() { Visibility = Visibility.Collapsed };
    private LivingNavigationButton? _vaultButton;
    private LivingNavigationButton? _customizeButton;
    private FrameworkElement? _primaryNavigationHost;
    private readonly Grid _shell = UI.Grid("auto,auto,*,auto", "auto,*,auto");
    private readonly Grid _navigationContainer = new();
    private Grid? _legacyNavigation;
    private StackPanel? _legacyNavGroup;
    private StackPanel? _legacyUtilities;
    private FrameworkElement? _authoredNavigation;
    private NavigationScenePlan? _activeNavigation;
    private bool _authoredCustomizeVisible;
    private bool _navigationFitRejected, _navigationValidationPending, _navigationValidationQueued, _applyingNavigation;
    private NavigationOverlayPlacement? _effectiveOverlay;
    private bool _customAvailable;
    private ShellNavigationConfiguration _shellNavigation;
    private bool _revealChrome, _navigatorEdge, _breadcrumbEdge, _savingShellNavigation;
    private readonly SemaphoreSlim _shellNavigationGate = new(1, 1);
    private int _pendingShellNavigation;
    private string _navigatorDock = "top";
    public ShellNavigationConfiguration ShellNavigation => _shellNavigation;
    private Button? _navigationRecovery;
    private readonly StackPanel _breadcrumb = UI.H(4);
    private readonly Border _breadcrumbHost = new();
    private Surface? _current;
    private ProfileDetailViewModel? _breadcrumbProfile;
    private CustomizationCenter? _customization;
    private TextBlock? _activityHeadline;
    private Border? _activityPill;
    private ProgressBar? _activityProgress;
    private IconView? _activityIcon;
    private bool _activityWasRunning;
    private bool _languageRefreshQueued;
    private readonly Timer _dispatcherPulse;
    private int _dispatcherPulsePending;

    public ProductRoot(AppServices services, ShellNavigationConfiguration? shellNavigation = null)
    {
        _shellNavigation = (shellNavigation ?? new()).Normalize();
        _dispatcherPulse = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _dispatcherPulsePending, 1) != 0) return;
            var posted = Stopwatch.GetTimestamp();
            UiDispatch.Run(() =>
            {
                ResourceGovernor.Shared.ReportDispatcherLatency(Stopwatch.GetElapsedTime(posted));
                Volatile.Write(ref _dispatcherPulsePending, 0);
            });
        }, null, Timeout.Infinite, Timeout.Infinite);
        _services = services;
        PresentationEffects.Runtime = services.Presentation;
        services.Root = this;
        Dialogs = new DialogService(this);
        Dialogs.Changed += RefreshFigureOcclusion;
        Overlays = new OverlayPresenter(services, this);
        Background = ThemeRuntime.Current.Brush("canvas");
        ApplyNativeTheme();
        ThemeRuntime.Current.Changed += OnThemeChanged;
        Loaded += (_, _) =>
        {
            _dispatcherPulse.Change(250, 250);
            ThemeRuntime.Current.TrackNativeControls(this);
            ThemeRuntime.Current.Changed -= OnThemeChanged;
            ThemeRuntime.Current.Changed += OnThemeChanged;
            ApplyNativeTheme();
            ObserveBreadcrumbProfile();
        };
        Unloaded += (_, _) =>
        {
            _dispatcherPulse.Change(Timeout.Infinite, Timeout.Infinite);
            foreach (var timer in _toastTimers.Values) timer.Stop();
            _toastTimers.Clear();
            _toasts.Children.Clear();
            ThemeRuntime.Current.Changed -= OnThemeChanged;
            if (_breadcrumbProfile is not null) _breadcrumbProfile.PropertyChanged -= OnBreadcrumbProfileChanged;
            _breadcrumbProfile = null;
        };
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        WindowChrome.UseNativeTitleBar(services.Window);

        _primaryNavigationHost = BuildPrimaryNavigation();
        _shell.Children.Add(_primaryNavigationHost.At(0, 1));
        _shell.Children.Add(BuildBreadcrumb().At(1, 1));
        _presentationWorkspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _presentationWorkspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        _presentationWorkspace.Children.Add(_content.At(0, 0));
        _presentationWorkspace.Children.Add(_customizationLayer.At(0, 1));
        _shell.Children.Add(_presentationWorkspace.At(2, 1));
        _shell.Children.Remove(_primaryNavigationHost);
        _shell.Children.Add(_primaryNavigationHost);
        _presentationWorkspace.SizeChanged += (_, _) => ApplyNavigationScene();
        _navigationContainer.LayoutUpdated += (_, _) => QueueNavigationValidation();
        foreach (var item in _navButtons) item.Button.SizeChanged += (_, _) => _navigationValidationPending = true;
        if (_vaultButton is not null) _vaultButton.SizeChanged += (_, _) => _navigationValidationPending = true;
        if (_customizeButton is not null) _customizeButton.SizeChanged += (_, _) => _navigationValidationPending = true;
        if (_activityPill is not null) _activityPill.SizeChanged += (_, _) => _navigationValidationPending = true;
        _navigationContainer.SizeChanged += (_, args) =>
        {
            UpdateNavigationClip();
            _navigationValidationPending = true;
        };
        Children.Add(_shell);
        ApplyNavigationScene();

        Children.Add(_overlayLayer);
        Children.Add(_toasts);
        services.Navigation.Navigated += OnNavigated;
        services.Overlay.PropertyChanged += (_, _) => UiDispatch.Run(Overlays.Sync);
        services.Status.PropertyChanged += (_, _) => UiDispatch.Run(UpdateActivity);
        services.Presentation.Changed += (_, args) => UiDispatch.Run(() => OnPresentationChanged(args));
        SurfaceText.LanguageChanged += (_, _) => QueueLanguageRefresh();

        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => ResourceGovernor.Shared.NotifyInteraction(InteractionSignal.Pointer)), true);
        SidebarDismissal.Observe(this, point =>
        {
            return _customization is { IsEditor: false } customization
                && _overlayLayer.Visibility != Visibility.Visible && !customization.ContainsPointer(point, this);
        }, () => _customization?.RequestClose());
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnChromePointerMoved), true);
        PointerExited += (_, _) => SetChromeEdges(false, false);
        SizeChanged += (_, _) =>
        {
            ResourceGovernor.Shared.NotifyInteraction(InteractionSignal.Resize);
            _navigationFitRejected = false;
            UpdateCustomizationLayout();
            ApplyNavigationScene();
        };

        RegisterAccelerators();
        UpdateActivity();
        Show(services.Navigation.CurrentRoute);
    }

    public AppServices Services => _services;

    public DialogService Dialogs { get; }

    public OverlayPresenter Overlays { get; }

    internal Grid OverlayLayer => _overlayLayer;

    private void OnThemeChanged() => UiDispatch.Run(() =>
    {
        _navigationFitRejected = false;
        ApplyNativeTheme();
        ApplyNavigationScene();
        UpdateNavSelection();
        UpdateContextualAction();
    });

    private void ApplyNativeTheme() => RequestedTheme = ThemeRuntime.Current.NativeElementTheme;

    private FrameworkElement BuildPrimaryNavigation()
    {
        var theme = ThemeRuntime.Current;
        var height = theme.Tokens.Number("chromeHeight", 50);
        var navigation = UI.Grid("*", "auto,*,auto");
        _legacyNavigation = navigation;
        theme.TrackThemeElement(navigation, nav =>
        {
            var current = ThemeRuntime.Current;
            var chrome = current.ControlSkin?.Families.GetValueOrDefault("chrome");
            var buttons = current.ControlSkin?.Families.GetValueOrDefault("navigation");
            nav.Height = Math.Max(chrome?.Height ?? current.Tokens.Number("chromeHeight", height),
                buttons is null ? 0 : Math.Max(buttons.Height, 28 + 2 * buttons.VerticalPadding) + 8);
            nav.Background = chrome is null ? current.Brush("chromeBackground") : current.ControlFill(chrome, chrome.Fill);
            nav.BorderBrush = current.Brush(chrome?.Border ?? "chromeBorder");
            nav.BorderThickness = chrome is null
                ? new Thickness(0, 0, 0, current.Tokens.Number("chromeBorderThickness", 1))
                : ThemeRuntime.ControlEdge(chrome);
            // The workspace overlay owns its background independently of docked chrome.
            if (Grid.GetRow(_navigationContainer) != 2) _navigationContainer.Background = nav.Background;
        });

        var vaultName = Path.GetFileName(_services.Paths.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _vaultButton = new LivingNavigationButton(
            LivingNavigationRole.Vault,
            "Vault",
            () => NavigateTop(new SettingsRoute(SettingsSection.Vault)),
            secondaryLabel: vaultName)
        {
            MinWidth = 0,
            MaxWidth = 280,
            Margin = new Thickness(12, 0, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _vaultButton.Tip(_services.Paths.Root);
        RefreshVaultLogo();
        navigation.Children.Add(_vaultButton.At(0, 0));

        var nav = UI.H(4);
        _legacyNavGroup = nav;
        nav.VerticalAlignment = VerticalAlignment.Center;
        foreach (var (route, key, fallback, role) in new (AppRoute, string, string, LivingNavigationRole)[]
        {
            (new HomeRoute(), "Nav.Home", "Home", LivingNavigationRole.Home),
            (new GalleryRoute(), "Nav.Gallery", "Gallery", LivingNavigationRole.Gallery),
            (new InsightsRoute(), "Nav.Insights", "Insights", LivingNavigationRole.Insights),
            (new ImportRoute(), "Nav.Import", "Import", LivingNavigationRole.Import),
            (new SettingsRoute(), "Nav.Settings", "Settings", LivingNavigationRole.Settings),
        })
        {
            var button = new LivingNavigationButton(
                role,
                UI.T(key, fallback),
                () => NavigateTop(route));
            _navButtons.Add((route, button, key, fallback));
            nav.Children.Add(button);
        }

        navigation.Children.Add(nav.At(0, 1));

        _activityHeadline = UI.Text(string.Empty, "caption", "textSecondary", 1);
        _activityProgress = new ProgressBar { Width = 72, Height = 3, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 4, 0, 0) };
        _activityIcon = new IconView("icon.status.activity", 14, "accent");
        _activityPill = UI.Surface(UI.H(8, _activityIcon, UI.V(0, _activityHeadline, _activityProgress)), Material.Frost, 8, 6);
        _activityPill.Padding = new Thickness(10, 4, 10, 4);
        _activityPill.MaxWidth = 260;
        _activityPill.VerticalAlignment = VerticalAlignment.Center;
        UI.DisableTextSelection(_activityPill);
        _activityPill.Tapped += (_, _) => NavigateTop(new ImportRoute());

        _customizeButton = new LivingNavigationButton(
            LivingNavigationRole.Customize,
            UI.T("Home.Customize", "Customize Home"),
            OpenCurrentCustomization,
            signature: true)
        {
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var utilities = UI.H(6, _activityPill, _customizeButton);
        _legacyUtilities = utilities;
        utilities.VerticalAlignment = VerticalAlignment.Center;
        utilities.Margin = new Thickness(0, 0, 8, 0);
        navigation.Children.Add(utilities.At(0, 2));

        navigation.SizeChanged += (_, _) =>
        {
            if (_authoredNavigation is null) UpdateResponsiveTopBar(navigation.ActualWidth);
        };
        _navigationContainer.Children.Add(navigation);
        return _navigationContainer;
    }

    private void ToggleNativeNavigation()
    {
        if (_navigationContainer.Visibility == Visibility.Collapsed)
        {
            _revealChrome = true;
            ApplyNavigationScene();
        }
        else if (_customAvailable)
            _services.RunUserAction(UpdateShellNavigationAsync(current => current with { Native = !current.Native }, preserveReveal: true),
                "ProductRoot.SetShellNavigation", UI.T("Customize.ApplyFailed", "Could not apply. Nothing was changed."));
    }

    public Task SetShellNavigationAsync(ShellNavigationConfiguration configuration, bool preserveReveal = false) =>
        UpdateShellNavigationAsync(_ => configuration, preserveReveal);

    public async Task UpdateShellNavigationAsync(Func<ShellNavigationConfiguration, ShellNavigationConfiguration> change, bool preserveReveal = false)
    {
        _pendingShellNavigation++;
        _savingShellNavigation = true;
        await _shellNavigationGate.WaitAsync();
        try
        {
            var configuration = change(_shellNavigation).Normalize();
            if (configuration == _shellNavigation) return;
            var result = await _services.Configuration.UpdateAsync(current => current with { ShellNavigation = configuration });
            if (!result.IsSaved) throw new InvalidOperationException(result.SafeErrorDetail);
            var cardVisibilityChanged = _shellNavigation.ShowsCardCustomize != configuration.ShowsCardCustomize
                || !ReferenceEquals(_shellNavigation.PackCustomize, configuration.PackCustomize)
                || _shellNavigation.ShowCustomizeButtons != configuration.ShowCustomizeButtons;
            var pageSizeChanged = _shellNavigation.WorkspaceGalleryPageSize != configuration.WorkspaceGalleryPageSize;
            var figureButtonsChanged = _shellNavigation.ShowFigureControls != configuration.ShowFigureControls
                || _shellNavigation.ShowFigureReset != configuration.ShowFigureReset;
            _shellNavigation = configuration;
            if (figureButtonsChanged && _current is ProfileSurface profile) profile.RefreshFigureButtons();
            _navigationFitRejected = false;
            if (pageSizeChanged)
                foreach (var gallery in _topLevel.Values.OfType<GallerySurface>()) gallery.SetWorkspacePageSize(configuration.WorkspaceGalleryPageSize);
            if (cardVisibilityChanged)
                foreach (var gallery in _topLevel.Values.OfType<GallerySurface>()) gallery.RefreshCustomizeVisibility();
            if (!preserveReveal) _revealChrome = false;
            _navigatorEdge = _breadcrumbEdge = false;
            UpdateContextualAction();
        }
        finally
        {
            _pendingShellNavigation--;
            _savingShellNavigation = _pendingShellNavigation != 0;
            _shellNavigationGate.Release();
            if (!_savingShellNavigation && _current is SettingsSurface settings) settings.RefreshShellNavigation();
        }
    }

    private void OnChromePointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_shellNavigation.Navigator != ShellVisibility.AutoHide && _shellNavigation.Breadcrumb != ShellVisibility.AutoHide) return;
        var point = args.GetCurrentPoint(this).Position;
        var navigator = _navigatorDock switch
        {
            "left" => point.X <= 12,
            "right" => point.X >= ActualWidth - 12,
            "bottom" => point.Y >= ActualHeight - 12,
            _ => point.Y <= 12,
        };
        bool Contains(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
            var origin = element.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point());
            return point.X >= origin.X && point.X <= origin.X + element.ActualWidth
                && point.Y >= origin.Y && point.Y <= origin.Y + element.ActualHeight;
        }
        // A stage overlay may be inset from the window edge. Keep its approach corridor open.
        if (_effectiveOverlay is { } position && _navigatorDock == "top")
        {
            var width = position.Width ?? ActualWidth;
            var top = (_breadcrumbHost.Visibility == Visibility.Visible ? _breadcrumbHost.ActualHeight : 0) + position.Top;
            navigator |= point.X >= position.Left && point.X <= position.Left + width && point.Y <= top + (_activeNavigation?.Extent ?? 0);
        }
        var breadcrumbTop = _navigatorDock == "top" && _effectiveOverlay is null && _navigationContainer.Visibility == Visibility.Visible
            ? _navigationContainer.ActualHeight : 0;
        var breadcrumbEdge = point.Y >= Math.Max(0, breadcrumbTop - 12) && point.Y <= breadcrumbTop + 12;
        SetChromeEdges(navigator || Contains(_navigationContainer), breadcrumbEdge || Contains(_breadcrumbHost));
    }

    private void SetChromeEdges(bool navigator, bool breadcrumb)
    {
        if (_navigatorEdge == navigator && _breadcrumbEdge == breadcrumb) return;
        _navigatorEdge = navigator;
        _breadcrumbEdge = breadcrumb;
        ApplyNavigationScene();
    }

    private void RestoreLegacyNavigation()
    {
        if (_authoredNavigation is not null)
        {
            _navigationContainer.Children.Remove(_authoredNavigation);
            _authoredNavigation = null;
        }
        if (_legacyNavigation is null || _legacyNavGroup is null || _legacyUtilities is null) return;
        foreach (var item in _navButtons)
        {
            if (_legacyNavGroup.Children.Contains(item.Button)) continue;
            SurfaceComposer.Detach(item.Button);
            _legacyNavGroup.Children.Add(item.Button);
        }
        if (_vaultButton is not null && !_legacyNavigation.Children.Contains(_vaultButton))
        {
            SurfaceComposer.Detach(_vaultButton);
            _legacyNavigation.Children.Insert(0, _vaultButton.At(0, 0));
        }
        foreach (var item in new FrameworkElement?[] { _activityPill, _customizeButton })
            if (item is not null && !_legacyUtilities.Children.Contains(item))
            {
                SurfaceComposer.Detach(item);
                _legacyUtilities.Children.Add(item);
            }
        _legacyNavigation.Visibility = Visibility.Visible;
    }

    private void ApplyNavigationScene()
    {
        if (_applyingNavigation || _legacyNavigation is null || _navigationRecovery is null) return;
        _applyingNavigation = true;
        try { ApplyNavigationSceneCore(); }
        finally { _applyingNavigation = false; }
    }

    private void ApplyNavigationSceneCore()
    {
        var authored = ThemeRuntime.Current.ControlSkin?.Navigation;
        var showCustomize = ShowsContextualCustomize();
        if (!ReferenceEquals(_activeNavigation, authored) || _authoredCustomizeVisible != showCustomize)
        {
            _activeNavigation = authored;
            _authoredCustomizeVisible = showCustomize;
            _navigationFitRejected = false;
            RestoreLegacyNavigation();
        }
        var route = _services.Navigation.CurrentRoute;
        var plan = authored?.SelectForRoute(route, false, ActualWidth);
        var stageAspect = (_current as HomeSurface)?.StageAspect;
        var crumbHeight = BreadcrumbShouldBeVisible(route, plan is not null && !_shellNavigation.HideSwitch)
            ? Math.Max(0, _breadcrumbHost.Height) : 0;
        var availableHeight = Math.Max(0, ActualHeight - crumbHeight);
        var placement = plan?.ResolveOverlay(route, _customization is not null, stageAspect, ActualWidth, availableHeight, ActualWidth);
        _customAvailable = plan is not null && !_navigationFitRejected && plan.FitsViewport(route, placement, ActualWidth, availableHeight);
        if (!_customAvailable || _shellNavigation.Native) { plan = null; placement = null; }
        _effectiveOverlay = placement;
        if (plan is null)
        {
            RestoreLegacyNavigation();
        }
        else if (_authoredNavigation is null)
        {
            FrameworkElement Destinations(bool overflow)
            {
                var group = new StackPanel
                {
                    Orientation = plan.Dock is "left" or "right" ? Orientation.Vertical : Orientation.Horizontal,
                    Spacing = plan.Scene.Spacing,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                foreach (var item in _navButtons)
                {
                    if (overflow && plan.Scene.HasRegion(item.LabelKey[4..].ToLowerInvariant())) continue;
                    SurfaceComposer.Detach(item.Button);
                    group.Children.Add(item.Button);
                }
                return group;
            }
            FrameworkElement? Region(string id) => id switch
            {
                "destinations" => Destinations(false),
                "overflow" => Destinations(true),
                "insights" => _navButtons.First(item => item.Route is InsightsRoute).Button,
                "vault" => _vaultButton,
                "home" => _navButtons.First(item => item.Route is HomeRoute).Button,
                "gallery" => _navButtons.First(item => item.Route is GalleryRoute).Button,
                "import" => _navButtons.First(item => item.Route is ImportRoute).Button,
                "settings" => _navButtons.First(item => item.Route is SettingsRoute).Button,
                "activity" => _activityPill,
                "customize" => showCustomize ? _customizeButton : null,
                _ => null,
            };
            _legacyNavigation!.Visibility = Visibility.Collapsed;
            _authoredNavigation = SurfaceComposer.Build(plan.Scene, Region, plan.Dock is "left" or "right" ? plan.Extent : ActualWidth);
            _navigationContainer.Children.Add(_authoredNavigation);
            _navigationValidationPending = true;
        }

        var side = plan?.Dock is "left" or "right";
        var overlay = placement.HasValue;
        foreach (var item in _navButtons) item.Button.SetArtworkContrast(overlay && route is HomeRoute);
        _vaultButton?.SetArtworkContrast(overlay && route is HomeRoute);
        _customizeButton?.SetArtworkContrast(overlay && route is HomeRoute);
        _navigatorDock = plan?.Dock ?? "top";
        var hidden = !NavigationScenePlan.ChromeVisible(route, _shellNavigation.Navigator, _navigatorEdge, _revealChrome, _focusMode, _customization is not null);
        _navigationContainer.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        _navigationContainer.Height = plan is not null && !side ? plan.Extent : double.NaN;
        _navigationContainer.Width = placement?.Width ?? (side ? plan!.Extent : double.NaN);
        Grid.SetRow(_navigationContainer, overlay ? 2 : plan?.Dock == "bottom" ? 3 : 0);
        Grid.SetColumn(_navigationContainer, plan?.Dock == "left" ? 0 : plan?.Dock == "right" ? 2 : 1);
        Grid.SetRowSpan(_navigationContainer, side ? 4 : 1);
        _navigationContainer.Background = overlay ? null : _legacyNavigation!.Background;
        _navigationContainer.HorizontalAlignment = placement?.Width is not null ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        _navigationContainer.VerticalAlignment = overlay ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        _navigationContainer.Margin = placement is { } position ? new Thickness(position.Left, position.Top, 0, 0) : new Thickness(0);
        var inset = hidden ? 0 : placement?.ContentInset ?? 0;
        var contentMargin = new Thickness(0, inset, 0, 0);
        if (_content.Margin != contentMargin) _content.Margin = contentMargin;
        UpdateNavigationClip();
        var allocationWidth = placement?.Width ?? (side ? plan!.Extent : ActualWidth);
        UpdateResponsiveTopBar(allocationWidth, custom: plan is not null);
        _navigationValidationPending |= plan is not null && !hidden;
        _navigationRecovery!.Visibility = _customAvailable && _customization is null && !_focusMode && !_shellNavigation.HideSwitch
            ? Visibility.Visible : Visibility.Collapsed;
        var label = plan is null
            ? UI.T("Nav.CustomNavigation", "Custom navigation") : UI.T("Nav.Recovery", "Native navigation");
        if (!Equals(_navigationRecovery!.Content, label)) _navigationRecovery.Content = label;
        UpdateBreadcrumbVisibility();
    }

    private void UpdateNavigationClip()
    {
        if (_authoredNavigation is null)
        {
            if (_navigationContainer.Clip is not null) _navigationContainer.Clip = null;
            return;
        }
        if (_navigationContainer.Clip is not RectangleGeometry clip)
            _navigationContainer.Clip = clip = new RectangleGeometry();
        var rect = new Windows.Foundation.Rect(0, 0, _navigationContainer.ActualWidth, _navigationContainer.ActualHeight);
        if (!clip.Rect.Equals(rect)) clip.Rect = rect;
    }

    private void QueueNavigationValidation()
    {
        if (!_navigationValidationPending || _navigationValidationQueued || _authoredNavigation is null
            || _navigationContainer.Visibility != Visibility.Visible || _navigationContainer.ActualWidth <= 0 || _navigationContainer.ActualHeight <= 0) return;
        _navigationValidationPending = false;
        _navigationValidationQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _navigationValidationQueued = false;
            ValidateNavigationAllocation();
        })) _navigationValidationQueued = false;
    }

    private void ValidateNavigationAllocation()
    {
        if (_authoredNavigation is null || !_navigationContainer.IsLoaded || _navigationContainer.Visibility != Visibility.Visible) return;
        var allocation = new AnimationBounds(0, 0, _navigationContainer.ActualWidth, _navigationContainer.ActualHeight);
        var controls = new List<AnimationBounds>();
        void Add(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible || !element.IsLoaded) { controls.Add(default); return; }
            var rect = element.TransformToVisual(_navigationContainer).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            var bounds = new AnimationBounds(rect.X, rect.Y, rect.Width, rect.Height);
            for (DependencyObject? parent = element; parent is not null && !ReferenceEquals(parent, _navigationContainer); parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not FrameworkElement ancestor) continue;
                if (ancestor.Visibility != Visibility.Visible || ancestor.Opacity <= 0) { bounds = default; break; }
                if (ancestor.Clip is RectangleGeometry clip)
                {
                    var clipped = ancestor.TransformToVisual(_navigationContainer).TransformBounds(clip.Rect);
                    var intersection = bounds.Intersect(new(clipped.X, clipped.Y, clipped.Width, clipped.Height));
                    if (intersection.Width < bounds.Width - 2 || intersection.Height < bounds.Height - 2) { bounds = default; break; }
                }
            }
            controls.Add(bounds);
        }
        foreach (var item in _navButtons) Add(item.Button);
        if (_vaultButton is not null) Add(_vaultButton);
        if (_authoredCustomizeVisible && _customizeButton is not null) Add(_customizeButton);
        if (_activityPill is { Visibility: Visibility.Visible }) Add(_activityPill);
        if (NavigationScenePlan.FitsControls(allocation, controls)) return;
        _navigationFitRejected = true;
        ApplyNavigationScene();
    }

    private FrameworkElement BuildBreadcrumb()
    {
        var theme = ThemeRuntime.Current;
        var stripes = new BreadcrumbStripeView { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        var stage = UI.Grid("*", "*,auto");
        Grid.SetColumnSpan(stripes, 2);
        stage.Children.Add(stripes);
        stage.Children.Add(_breadcrumb.At(0, 0));
        _navigationRecovery = new Button
        {
            Content = UI.T("Nav.Recovery", "Native navigation"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            MinHeight = 24,
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 11,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _navigationRecovery.Click += (_, _) => ToggleNativeNavigation();
        _navigationRecovery.Tip("F10");
        stage.Children.Add(_navigationRecovery.At(0, 1));
        _breadcrumbHost.Child = stage;
        _breadcrumb.Visibility = Visibility.Collapsed;
        _breadcrumbHost.Visibility = Visibility.Collapsed;
        theme.TrackControlBorder(_breadcrumbHost, host =>
        {
            var current = ThemeRuntime.Current;
            var skin = current.ControlSkin?.Families.GetValueOrDefault("breadcrumb");
            host.Padding = skin is null ? new Thickness(10, 0, 10, 0)
                : new Thickness(skin.HorizontalPadding, skin.VerticalPadding, skin.HorizontalPadding, skin.VerticalPadding);
            host.Height = skin is null ? Math.Max(36, current.Tokens.Number("breadcrumbHeight", 36))
                : Math.Max(skin.Height, 24 + 2 * skin.VerticalPadding + 2 * skin.BorderWidth);
            host.CornerRadius = new CornerRadius(skin?.Radius ?? 0);
            host.Background = skin is null ? current.Brush("surface2") : current.ControlFill(skin, skin.Fill);
            host.BorderBrush = current.Brush(skin?.Border ?? "borderSubtle");
            host.BorderThickness = skin is null ? new Thickness(0, 0, 0, 1) : ThemeRuntime.ControlEdge(skin);
            _breadcrumb.Spacing = skin?.HorizontalPadding ?? 4;
            stripes.SetPattern(current.ControlSkin?.BreadcrumbStripeOpacity ?? 0);
        });
        _breadcrumb.SizeChanged += (_, _) => FitBreadcrumb();
        return _breadcrumbHost;
    }

    private void UpdateBreadcrumb(AppRoute route)
    {
        _breadcrumb.Children.Clear();
        var items = NavigationContextResolver.Breadcrumb(route);
        for (var index = 0; index < items.Count; index++)
        {
            if (index > 0)
            {
                _breadcrumb.Children.Add(UI.Text("/", "caption", "textMuted").Align(vertical: VerticalAlignment.Center));
            }

            var item = items[index];
            if (route is ProfileRoute && index == items.Count - 1 && _current?.Model is ProfileDetailViewModel profile
                && !string.IsNullOrWhiteSpace(profile.DisplayName))
            {
                item = item with { Label = profile.DisplayName };
            }
            if (item.Target is null)
            {
                _breadcrumb.Children.Add(UI.Text(item.Label, "caption", "textPrimary", 1).Tip(item.Label).Align(vertical: VerticalAlignment.Center));
            }
            else
            {
                var link = UI.Button(item.Label, () => _services.Navigation.Navigate(item.Target), ButtonKind.Ghost);
                if (link.Content is TextBlock label) { label.MaxLines = 1; label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis; }
                link.Tip(item.Label);
                _breadcrumb.Children.Add(link);
            }
        }
        UpdateBreadcrumbVisibility();
        FitBreadcrumb();
    }

    private void UpdateBreadcrumbVisibility()
    {
        var visible = BreadcrumbShouldBeVisible(_services.Navigation.CurrentRoute, _navigationRecovery?.Visibility == Visibility.Visible);
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_breadcrumbHost.Visibility != visibility) _breadcrumbHost.Visibility = visibility;
        if (_breadcrumb.Visibility != visibility) _breadcrumb.Visibility = visibility;
    }

    private bool BreadcrumbShouldBeVisible(AppRoute route, bool recoveryVisible) =>
        (_breadcrumb.Children.Count > 1 || recoveryVisible)
        && NavigationScenePlan.ChromeVisible(route, _shellNavigation.Breadcrumb, _breadcrumbEdge, _revealChrome, _focusMode, _customization is not null);

    private void FitBreadcrumb()
    {
        if (_breadcrumb.ActualWidth <= 0) return;
        var items = _breadcrumb.Children.OfType<FrameworkElement>().Where(child => child is Button || child is TextBlock { Text: not "/" }).ToArray();
        if (items.Length == 0) return;
        var separators = _breadcrumb.Children.OfType<TextBlock>().Where(child => child.Text == "/").Sum(child => child.ActualWidth);
        var available = Math.Max(0, _breadcrumb.ActualWidth - separators - Math.Max(0, _breadcrumb.Children.Count - 1) * _breadcrumb.Spacing - 4);
        var share = available / items.Length;
        foreach (var item in items)
            if (item.MaxWidth != share) item.MaxWidth = share;
    }

    private void ObserveBreadcrumbProfile()
    {
        var profile = _current?.Model as ProfileDetailViewModel;
        if (ReferenceEquals(profile, _breadcrumbProfile)) return;
        if (_breadcrumbProfile is not null) _breadcrumbProfile.PropertyChanged -= OnBreadcrumbProfileChanged;
        _breadcrumbProfile = profile;
        if (_breadcrumbProfile is not null) _breadcrumbProfile.PropertyChanged += OnBreadcrumbProfileChanged;
    }

    private void OnBreadcrumbProfileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or nameof(ProfileDetailViewModel.DisplayName))
            UiDispatch.Run(() => UpdateBreadcrumb(_services.Navigation.CurrentRoute));
    }

    private void UpdateShellLanguage()
    {
        foreach (var (_, button, key, fallback) in _navButtons)
        {
            button.Label = UI.T(key, fallback);
        }

        UpdateBreadcrumb(_services.Navigation.CurrentRoute);
        UpdateContextualAction();
    }

    private void QueueLanguageRefresh()
    {
        if (_languageRefreshQueued)
        {
            return;
        }

        _languageRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(RefreshLanguage))
        {
            _languageRefreshQueued = false;
            UiDispatch.Run(RefreshLanguage);
        }
    }

    private void RefreshLanguage()
    {
        _languageRefreshQueued = false;
        UpdateShellLanguage();

        var route = _services.Navigation.CurrentRoute;
        if (_customization is not null)
        {
            _customization.Close(apply: false);
        }

        _current?.Suspend();
        _current = null;

        foreach (var surface in _topLevel.Values)
        {
            _content.Children.Remove(surface.View);
            surface.Dispose();
        }
        _topLevel.Clear();

        foreach (var (_, surface) in _contextual)
        {
            _content.Children.Remove(surface.View);
            surface.Dispose();
        }
        _contextual.Clear();
        _content.Children.Clear();

        Show(route);
        Overlays.Sync();
        UpdateActivity();
    }

    private void UpdateActivity()
    {
        var status = _services.Status;
        if (_activityPill is null || _activityHeadline is null || _activityProgress is null)
        {
            return;
        }

        var visibility = status.HasVisibleStatus ? Visibility.Visible : Visibility.Collapsed;
        var visibilityChanged = _activityPill.Visibility != visibility;
        _activityPill.Visibility = visibility;
        _activityHeadline.Text = status.Headline;
        _activityPill.Tip(status.HeadlineDetail);
        _activityProgress.IsIndeterminate = status.IsProgressIndeterminate;
        _activityProgress.Value = status.Progress ?? 0;
        _activityProgress.Visibility = status.HasRunningWork ? Visibility.Visible : Visibility.Collapsed;
        if (status.HasRunningWork && !_activityWasRunning && _activityIcon is not null)
        {
            UI.AnimateStatusIcon(_activityIcon, "activity");
        }

        _activityWasRunning = status.HasRunningWork;
        if (visibilityChanged) { _navigationFitRejected = false; ApplyNavigationScene(); }
    }

    public void RefreshContextualActions() => UiDispatch.Run(UpdateContextualAction);

    private void OpenCurrentCustomization()
    {
        if (_current is ITopBarCustomizableSurface customizable && customizable.CanTopBarCustomize)
        {
            customizable.OpenTopBarCustomization();
        }
    }

    private bool ShowsContextualCustomize() =>
        _current is ITopBarCustomizableSurface { CanTopBarCustomize: true }
        && (_current switch
        {
            HomeSurface home => _shellNavigation.ShowsCustomize(CustomizeSurface.Home, home.CustomizePackId),
            GallerySurface gallery => _shellNavigation.ShowsCustomize(CustomizeSurface.Gallery, gallery.CustomizePackId),
            ProfileSurface profile => _shellNavigation.ShowsCustomize(CustomizeSurface.Profile, profile.CustomizePackId),
            _ => _shellNavigation.ShowCustomizeButtons,
        });

    private void UpdateContextualAction()
    {
        ApplyNavigationScene();
        if (_customizeButton is null)
        {
            return;
        }

        if (_current is ITopBarCustomizableSurface customizable && customizable.CanTopBarCustomize)
        {
            var customizationOpen = _customization is not null;
            _customizeButton.Label = customizable.TopBarCustomizeLabel;
            _customizeButton.IsEnabled = !customizationOpen;
            _customizeButton.Visibility = ShowsContextualCustomize() ? Visibility.Visible : Visibility.Collapsed;
            _customizeButton.SetSelected(customizationOpen);
        }
        else
        {
            _customizeButton.IsEnabled = false;
            _customizeButton.Visibility = Visibility.Collapsed;
            _customizeButton.SetSelected(false);
        }
    }

    private void UpdateResponsiveTopBar(double width, bool custom = false)
    {
        if (width <= 0)
        {
            return;
        }

        var compactUtilities = width < 980;
        if (_activityHeadline is not null)
        {
            var visibility = compactUtilities ? Visibility.Collapsed : Visibility.Visible;
            if (_activityHeadline.Visibility != visibility)
                _activityHeadline.Visibility = visibility;
        }

        if (_activityProgress is not null)
        {
            var progressWidth = compactUtilities ? 44 : 72;
            if (_activityProgress.Width != progressWidth)
                _activityProgress.Width = progressWidth;
        }

        foreach (var item in _navButtons) item.Button.SetCompact(width < (custom ? 900 : 820));
        _customizeButton?.SetCompact(width < 900);
        _vaultButton?.SetCompact(width < (custom ? 900 : 700));
        _vaultButton?.SetSecondaryMaxWidth(width < 920 ? 82 : 150);
    }

    public void RefreshVaultLogo() =>
        _vaultButton?.SetVaultLogo(VaultLogoStore.Read(_services.Paths));

    private void NavigateTop(AppRoute route)
    {
        ResourceGovernor.Shared.NotifyInteraction(InteractionSignal.Navigation);
        if (_customization is not null)
        {
            _customization.RequestClose();
            return;
        }
        if (_current is GallerySurface gallery && _services.Navigation.CurrentRoute is GalleryRoute)
        {
            _services.Navigation.UpdateCurrentRoute(new GalleryRoute(gallery.CaptureOrigin()));
        }

        _services.Navigation.ResetToTopLevel(route);
    }

    private bool IsSelectedNav(AppRoute route) =>
        NavigationContextResolver.OwningTopLevel(_services.Navigation.CurrentRoute)?.GetType() == route.GetType();

    private void UpdateNavSelection()
    {
        foreach (var (route, button, _, _) in _navButtons)
        {
            button.SetSelected(IsSelectedNav(route));
        }

        var currentRoute = _services.Navigation.CurrentRoute;
        _vaultButton?.SetSelected(
            currentRoute is SettingsRoute { Section: SettingsSection.Vault }
            or VaultHealthRoute);
    }

    private void OnNavigated(object? sender, NavigationChangedEventArgs e) => UiDispatch.Run(() => Show(e.Current));

    private void Show(AppRoute route)
    {
        _navigationFitRejected = false;
        _navigatorEdge = _breadcrumbEdge = false;
        CloseMediaViewer();
        HoverVideoCoordinator.Shared.StopAll();
        if (_focusMode && !NavigationScenePlan.AllowsChromeHiding(route))
        {
            _focusMode = false;
            foreach (var gallery in _topLevel.Values.OfType<GallerySurface>()) gallery.RefreshCustomizeVisibility();
        }
        var next = ResolveSurface(route);
        var surfaceChanged = !ReferenceEquals(next, _current);
        if (surfaceChanged)
        {
            _current?.Suspend();
            foreach (UIElement child in _content.Children)
            {
                child.Visibility = Visibility.Collapsed;
            }

            if (!_content.Children.Contains(next.View))
            {
                _content.Children.Add(next.View);
            }

            next.View.Visibility = Visibility.Visible;
            AnimateEntrance(next.View);
            _current = next;
        }

        if (surfaceChanged || next.LastRoute != route)
        {
            next.Activate(route);
        }
        if (next is ITopBarCustomizableSurface customizable && next.View.ContextFlyout is null)
        {
            var menu = new MenuFlyout();
            var customize = new MenuFlyoutItem { Text = customizable.TopBarCustomizeLabel };
            customize.Click += (_, _) =>
            {
                if (ReferenceEquals(_current, next) && _customization is null && customizable.CanTopBarCustomize)
                    customizable.OpenTopBarCustomization();
            };
            menu.Items.Add(customize);
            AddInteractionActions(menu);
            if (next is ProfileSurface profile) profile.AddContextActions(menu);
            menu.Opening += (_, _) => customize.IsEnabled = customizable.CanTopBarCustomize && _customization is null;
            next.View.ContextFlyout = menu;
        }
        ObserveBreadcrumbProfile();
        UpdateBreadcrumb(route);
        UpdateNavSelection();
        UpdateContextualAction();
        // A cached Surface returns to the shell repeatedly without replacing its
        // native controls. Re-scan only on first mount, a changed route (which can
        // replace child controls), or a new ThemeRuntime registration authority.
        var theme = ThemeRuntime.Current;
        var scan = _nativeControlScans.GetOrCreateValue(next);
        if (scan.Route != route || !ReferenceEquals(scan.Theme, theme))
        {
            theme.TrackNativeControls(next.View);
            scan.Route = route;
            scan.Theme = theme;
        }
        RefreshFigureOcclusion();
    }

    public string? CurrentSurfaceName => _current?.GetType().Name;

    public bool IsCurrentSurfaceRendered => _current is { View: { ActualWidth: > 0, ActualHeight: > 0 } };

    public ScreenStatus? CurrentContentStatus => _current?.Model?.Status;

    private Surface ResolveSurface(AppRoute route)
    {
        try
        {
            return ResolveSurfaceCore(route);
        }
        catch (Exception exception)
        {
            Trace.TraceError("Surface for route {0} could not be created: {1}", route, exception);
            return new RouteFailureSurface(_services, route, () => Show(route));
        }
    }

    private Surface ResolveSurfaceCore(AppRoute route)
    {
        if (route is HomeRoute or GalleryRoute or InsightsRoute or ImportRoute or SettingsRoute)
        {
            var key = route.GetType();
            if (!_topLevel.TryGetValue(key, out var surface))
            {
                surface = route switch
                {
                    HomeRoute => new HomeSurface(_services, CreateModel<HomeViewModel>(route)),
                    InsightsRoute => new InsightsSurface(_services),
                    GalleryRoute => new GallerySurface(_services, CreateModel<GalleryViewModel>(route)),
                    ImportRoute => new ImportSurface(_services, CreateModel<ImportViewModel>(route)),
                    _ => new SettingsSurface(_services, CreateModel<SettingsViewModel>(route)),
                };
                _topLevel[key] = surface;
            }

            return surface;
        }

        if (route is TrashRoute or VaultHealthRoute)
        {
            var settings = ResolveSurface(new SettingsRoute());
            return settings;
        }

        for (var node = _contextual.First; node is not null; node = node.Next)
        {
            if (SameContext(node.Value.Route, route))
            {
                node.Value = (route, node.Value.Surface);
                _contextual.Remove(node);
                _contextual.AddFirst(node);
                return node.Value.Surface;
            }
        }

        Surface created = route switch
        {
            ProfileRoute profile => new ProfileSurface(_services, CreateModel<ProfileDetailViewModel>(profile)),
            FaceReviewRoute face => new PeopleSurface(_services, CreateModel<FaceReviewViewModel>(face)),
            _ => throw new NotSupportedException($"No surface for {route.GetType().Name}."),
        };
        _contextual.AddFirst((route, created));
        while (_contextual.Count > ContextualCapacity)
        {
            var candidate = _contextual.Last;
            while (candidate is not null && ReferenceEquals(candidate.Value.Surface, _current))
            {
                candidate = candidate.Previous;
            }

            if (candidate is null)
            {
                break;
            }

            var evicted = candidate.Value;
            _contextual.Remove(candidate);
            _content.Children.Remove(evicted.Surface.View);
            evicted.Surface.Dispose();
        }

        return created;
    }

    private T CreateModel<T>(AppRoute route) where T : class
    {
        var model = _services.Factory.Create(route);
        return model as T ?? throw new InvalidOperationException(
            model is RouteErrorViewModel error
                ? $"{route.GetType().Name} view model creation failed: {error.Reason}"
                : $"{route.GetType().Name} resolved an incompatible view model.");
    }

    private static bool SameContext(AppRoute a, AppRoute b) => (a, b) switch
    {
        (ProfileRoute x, ProfileRoute y) => x.ProfileId == y.ProfileId,
        (FaceReviewRoute x, FaceReviewRoute y) => x.ProfileId == y.ProfileId,
        _ => false,
    };

    private void AnimateEntrance(FrameworkElement view)
    {
        var theme = ThemeRuntime.Current;
        var duration = theme.Duration("normal");
        if (duration <= 0 || !_shellNavigation.AnimateNavigation)
        {
            view.RenderTransform = null;
            view.Opacity = 1;
            return;
        }

        var transform = new TranslateTransform();
        view.RenderTransform = transform;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(duration)) };
        Storyboard.SetTarget(fade, view);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var slide = new DoubleAnimation
        {
            From = theme.Tokens.Number("motionPageTranslate", 12),
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");
        storyboard.Children.Add(slide);

        storyboard.Begin();
    }

    public void ShowCustomization(string category, PresentationContext context, string? slot, object? subject)
    {
        if (_customization is not null)
        {
            _customization.RequestClose();
            return;
        }
        if (_current is ProfileSurface profileSurface)
            profileSurface.CloseInspectorForCustomization();
        _customization = new CustomizationCenter(_services, category, context, slot, subject, () => HideCustomization(),
            () => _current is ProfileSurface profile ? profile.RefreshCommittedAppearanceAsync() : Task.CompletedTask);
        _customizationLayer.Children.Clear();
        _customizationLayer.Children.Add(_customization.View);
        _customizationLayer.Visibility = Visibility.Visible;
        _navigationFitRejected = false;
        SetCustomizationChromeLocked(true);
        _customization.EditorChanged += _ => UpdateCustomizationLayout();
        _customization.ViewportChanged += UpdateCustomizationLayout;
        _customization.PreviewMediaChanged += UpdatePreviewMedia;
        _current?.SetPreviewSession(_customization.Session);
        _customization.PublishPreviewMedia();
        UpdateCustomizationLayout();
        ApplyNavigationScene();
    }

    public void HideCustomization()
    {
        if (_customizationLayer.Visibility == Visibility.Collapsed)
        {
            return;
        }

        _customizationLayer.Visibility = Visibility.Collapsed;
        _customizationLayer.Children.Clear();
        var closing = _customization;
        _customization = null;
        closing?.Dispose();
        _current?.SetPreviewSession(null);
        _navigationFitRejected = false;
        SetCustomizationChromeLocked(false);
        UpdateCustomizationLayout();
        UpdateContextualAction();
    }

    private void SetCustomizationChromeLocked(bool locked)
    {
        if (_primaryNavigationHost is not null)
        {
            _primaryNavigationHost.IsHitTestVisible = !locked;
        }

        foreach (var item in _navButtons)
        {
            item.Button.IsEnabled = !locked;
        }

        if (_vaultButton is not null) _vaultButton.IsEnabled = !locked;
        if (_customizeButton is not null)
        {
            _customizeButton.IsEnabled = !locked;
            _customizeButton.SetSelected(locked);
        }

        if (_activityPill is not null) _activityPill.IsHitTestVisible = !locked;
        _breadcrumbHost.IsHitTestVisible = !locked;
        if (_navigationRecovery is not null) _navigationRecovery.IsEnabled = !locked;
    }

    private void UpdatePreviewMedia(ImageRef? cover, string? bannerPath, ImageRef? bannerPoster)
    {
        if (_current is ProfileSurface profile) profile.SetPreviewMedia(cover, bannerPath, bannerPoster);
    }

    private void RefreshFigureOcclusion()
    {
        // Native children occupy HWND airspace; XAML modal scrims cannot cover them.
        if (_current is ProfileSurface profile)
        {
            profile.SetFigureOccluded(Dialogs.HasOpenDialog || _customization is not null && (_customization.IsEditor || ActualWidth < 900));
            profile.SetCustomizeEditorOccluded(_customization?.IsEditor == true);
        }
        _customization?.SetFigureOccluded(Dialogs.HasOpenDialog);
    }

    private void UpdateCustomizationLayout()
    {
        RefreshFigureOcclusion();
        var viewportWidth = _customization is { IsEditor: false } center ? center.PreviewViewportWidth : 0;
        _content.MaxWidth = viewportWidth > 0 ? viewportWidth : double.PositiveInfinity;
        _content.MaxHeight = viewportWidth > 0 ? _customization!.PreviewViewportHeight : double.PositiveInfinity;
        _content.HorizontalAlignment = viewportWidth > 0 ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        _content.VerticalAlignment = viewportWidth > 0 ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        if (_customization is null)
        {
            _presentationWorkspace.ColumnDefinitions[1].Width = new GridLength(0);
            Grid.SetColumn(_customizationLayer, 1);
            Grid.SetColumnSpan(_customizationLayer, 1);
            return;
        }

        var inspectorWidth = 320d;
        if (ActualWidth > 0)
        {
            inspectorWidth = ActualWidth < 900
                ? Math.Max(1, Math.Min(420, ActualWidth - 24))
                : Math.Min(inspectorWidth, Math.Max(280, ActualWidth * 0.42));
        }

        Grid.SetColumn(_customizationLayer, 0);
        Grid.SetColumnSpan(_customizationLayer, 2);
        _customization.SetInspectorWidth(inspectorWidth);
        _presentationWorkspace.ColumnDefinitions[1].Width = new GridLength(_customization.IsCardOnly || ActualWidth < 900 ? 0 : inspectorWidth);
    }

    public Neuterradise.App.Gallery.GalleryCardViewModel? SampleCard(Guid? profileId) =>
        _topLevel.Values.OfType<GallerySurface>().FirstOrDefault()?.SampleCard(profileId);

    public CardData? SampleHomeCard() =>
        _topLevel.Values.OfType<HomeSurface>().FirstOrDefault()?.SampleCard();

    public Task ImportAsync(
        IEnumerable<string> paths,
        Guid? destinationProfileId,
        IntakeOrigin origin = IntakeOrigin.Picker)
    {
        var import = (ImportSurface)ResolveSurface(new ImportRoute());
        if (origin != IntakeOrigin.ProfileAddMedia)
            _services.Navigation.ResetToTopLevel(new ImportRoute());
        return import.IntakeAsync(paths, destinationProfileId, origin);
    }

    public void ShowClosingOverlay()
    {
        // Stop the active surface before the durability drain. Closing may legitimately wait for a
        // safe mutation boundary, but animation/video/native presentation must become cold
        // immediately instead of keeping the laptop hot behind the closing overlay.
        CloseMediaViewer();
        _current?.Suspend();
        _customization?.SetFigureOccluded(true);
        HoverVideoCoordinator.Shared.StopAll();
        SkVideoView.StopAllPlayback();

        var panel = UI.Surface(
            UI.V(
                8,
                UI.Text(UI.T("Shutdown.Title", "Closing naut…"), "section-title"),
                UI.Text(
                    UI.T(
                        "Shutdown.Detail",
                        "Finishing safe Vault operations. Unfinished background work will resume next time."),
                    "body-muted",
                    maxLines: 3)),
            Material.Deep,
            ThemeRuntime.Current.Tokens.Number("radiusHero", 20),
            24);
        panel.MaxWidth = 520;
        panel.HorizontalAlignment = HorizontalAlignment.Center;
        panel.VerticalAlignment = VerticalAlignment.Center;

        var scrim = new Grid
        {
            Background = ThemeRuntime.Current.Brush("scrimStrong"),
            IsHitTestVisible = true,
        };
        scrim.Children.Add(panel);

        _customizationLayer.Visibility = Visibility.Collapsed;
        _overlayLayer.Children.Clear();
        _overlayLayer.Children.Add(scrim);
        _overlayLayer.Visibility = Visibility.Visible;
    }

    public void ShowToast(string message, string tone)
    {
        var icon = tone switch
        {
            "success" => "icon.status.success",
            "warning" => "icon.status.warning",
            "error" => "icon.status.error",
            _ => "icon.status.info",
        };
        var statusIcon = new IconView(icon, 18, tone switch { "success" => "success", "warning" => "warning", "error" => "danger", _ => "info" });
        if (_toasts.Children.OfType<Border>().Any(item => Equals(item.Tag, (message, tone)))) return;
        var body = UI.Grid("auto", "auto,*", statusIcon.At(0, 0), UI.WrappedText(message, "body").Margin(10, 0, 0, 0).At(0, 1));
        var toast = UI.Surface(body, Material.Deep, 10, 12);
        toast.Tag = (message, tone);
        toast.MaxWidth = Math.Max(120, Math.Min(420, ActualWidth - 40));
        while (_toasts.Children.Count >= 3 && _toasts.Children[0] is Border oldest)
        {
            if (_toastTimers.Remove(oldest, out var oldTimer)) oldTimer.Stop();
            _toasts.Children.Remove(oldest);
        }
        _toasts.Children.Add(toast);
        UI.AnimateStatusIcon(statusIcon, tone);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(tone == "error" ? 8 : 4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _toastTimers.Remove(toast);
            _toasts.Children.Remove(toast);
        };
        _toastTimers[toast] = timer;
        timer.Start();
    }

    private void OnPresentationChanged(PresentationChangedEventArgs args)
    {
        if (args.PacksChanged || args.Slots.Any(s => s.StartsWith("appearance.", StringComparison.Ordinal)))
        {
            PresentationBinder.ApplyGlobal(_services.Presentation);
        }

        _services.RaisePresentationChanged(args);
        foreach (var surface in _topLevel.Values.Concat(_contextual.Select(c => c.Surface)))
        {
            surface.OnPresentationChanged(args);
        }
        UpdateContextualAction();
    }

    private void RegisterAccelerators()
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            if (key == VirtualKey.None
                || !Enum.IsDefined(key)
                || modifiers == VirtualKeyModifiers.None)
            {
                return;
            }

            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                action();
                args.Handled = true;
            };
            KeyboardAccelerators.Add(accelerator);
        }

        Add(VirtualKey.Left, VirtualKeyModifiers.Menu, () =>
        {
            if (_customization is not null)
            {
                _customization.RequestClose();
                return;
            }

            _services.Navigation.GoBack();
        });
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        ResourceGovernor.Shared.NotifyInteraction(InteractionSignal.Keyboard);
        if (e.Handled) return;
        if (e.Key == VirtualKey.F10 && (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) return;
        if (TryHandleShellShortcut(e.Key, settingsShortcut: false)) e.Handled = true;
    }

    internal bool TryShowContextMenu()
    {
        if (_customization is not null || Dialogs.HasOpenDialog || _services.Overlay.HasOverlay || _current is null) return false;
        for (var element = (XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null) as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is TextBox or RichEditBox or PasswordBox) return false;
            if (element is FrameworkElement { ContextFlyout: MenuFlyout menu } anchor)
            {
                menu.ShowAt(anchor);
                return true;
            }
            if (ReferenceEquals(element, this)) break;
        }
        if (_current.View.ContextFlyout is not MenuFlyout surfaceMenu) return false;
        surfaceMenu.ShowAt(_current.View);
        return true;
    }

    internal bool TryHandleShellShortcut(VirtualKey key, bool settingsShortcut, bool searchShortcut = false)
    {
        if (key == VirtualKey.Escape && !settingsShortcut)
        {
            if (Dialogs.TryDismissTop()) return true;
            if (Dialogs.HasOpenDialog) return false;
            if (_services.Overlay.HasOverlay)
            {
                _services.Overlay.RequestEscapeClose();
                return true;
            }
            if (_customization is not null)
            {
                _customization.RequestClose();
                return true;
            }
            if (_focusMode) { ToggleFocusMode(); return true; }
            if (NavigationScenePlan.AllowsChromeHiding(_services.Navigation.CurrentRoute)
                && (_shellNavigation.Navigator != ShellVisibility.Visible || _shellNavigation.Breadcrumb != ShellVisibility.Visible))
            {
                _revealChrome = !_revealChrome;
                ApplyNavigationScene();
                return true;
            }
            return false;
        }

        if (_customization is not null || Dialogs.HasOpenDialog || _services.Overlay.HasOverlay) return false;
        if (searchShortcut) return _current is GallerySurface gallery && gallery.TryFocusSearch();
        if (settingsShortcut)
        {
            NavigateTop(new SettingsRoute(SettingsSection.Appearance));
            return true;
        }
        if (key != VirtualKey.F10) return false;
        if (_focusMode) { ToggleFocusMode(); return true; }

        if (NavigationScenePlan.AllowsChromeHiding(_services.Navigation.CurrentRoute)
            && (_navigationContainer.Visibility == Visibility.Collapsed
                || _shellNavigation.Breadcrumb != ShellVisibility.Visible && !_revealChrome))
        {
            _revealChrome = true;
            ApplyNavigationScene();
        }
        else ToggleNativeNavigation();
        return true;
    }
}

internal sealed class RouteFailureSurface : Surface
{
    private readonly Grid _view;

    public RouteFailureSurface(AppServices services, AppRoute route, Action retry) : base(services)
    {
        _view = UI.Grid("*", "*");
        _view.Children.Add(UI.V(12,
            UI.Text(UI.T("Route.Error.Title", "This page couldn't be opened."), "section-title"),
            UI.Text(UI.T("Route.Error.Description", "The page failed to initialize. Retry, or return to the previous page."), "body", "textSecondary", 3),
            UI.H(8,
                UI.Button(UI.T("Common.Retry", "Retry"), retry, ButtonKind.Primary),
                UI.Button(UI.T("Common.Back", "Back"), () => services.Navigation.GoBack(), ButtonKind.Secondary)))
            .Align(HorizontalAlignment.Center, VerticalAlignment.Center));
    }

    public override FrameworkElement View => _view;
}
