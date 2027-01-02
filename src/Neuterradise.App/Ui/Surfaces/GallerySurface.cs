using Microsoft.UI.Xaml;
using Layout = Microsoft.UI.Xaml.Controls.Layout;
using ToggleButton = Microsoft.UI.Xaml.Controls.Primitives.ToggleButton;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Design.ProfileLayouts;
using Neuterradise.App.Gallery;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;

namespace Neuterradise.App.Ui;

/// <summary>
/// Gallery: calm premium browsing over a virtualized repeater (no ScrollViewer + WrapPanel). Only the
/// viewport plus a small buffer is realized; cards are pooled per compiled card plan and rebound on
/// reuse. Gallery Layout is only the virtualized shell; each Profile's own Profile Card remains
/// the content rendered inside that shell.
/// </summary>
public sealed class GallerySurface : Surface, ITopBarCustomizableSurface
{
    private readonly GalleryViewModel _vm;
    private readonly Grid _root = UI.Grid("auto,*,auto", "*");
    private readonly PooledElementFactory _factory;
    private readonly ItemsRepeater _repeater;
    private readonly ScrollViewer _scroll;
    private readonly Grid _field = new();
    private readonly TextBlock _count = UI.Text(string.Empty, "metadata");
    private readonly TextBlock _notice = UI.WrappedText(string.Empty, "caption", "danger");
    private readonly Grid _empty = new() { Visibility = Visibility.Collapsed };
    private readonly ProgressRing _loading = new()
    {
        Width = 28, Height = 28, Margin = new Thickness(12), IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
    };
    private readonly FrameworkElement _paginationHost;
    private PaginationBar? _pager;
    private AutoSuggestBox? _search;
    private readonly ContentControl _header = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Disposables _headerBag = new();
    private (double Min, double Max)? _aspectRange;
    private readonly Dictionary<Guid, CompiledDefinition> _cardByProfile = [];
    private readonly Dictionary<FrameworkElement, IDisposable> _cardObservers = [];
    private GalleryLayoutPlan _layout = null!;
    private BackdropView? _sceneBackground;
    private SkImageView? _viewportArtwork;
    private FrameworkElement? _viewportMotion;
    private BackdropView? _sceneForeground;
    private bool _measurePinboardByCardAspect;
    private int _presentationGeneration;
    private CompiledDefinition _defaultCard = null!;
    private bool _initialized;
    private int _activationGeneration;

    public GallerySurface(AppServices services, GalleryViewModel vm) : base(services)
    {
        _vm = vm;
        if (services.Root is { } root) _vm.RestoreOrigin(_vm.BuildOrigin() with { PageSize = root.ShellNavigation.WorkspaceGalleryPageSize });
        _root.Background = ThemeRuntime.Current.Brush("canvas");
        _factory = new PooledElementFactory(KindOf, Create, Bind, Recycle);
        (_scroll, _repeater) = Repeaters.Virtualized(_factory, Repeaters.Grid(240, 135, 16));
        _repeater.ItemsSource = _vm.Cards;
        _scroll.ViewChanged += (_, _) => HoverVideoCoordinator.Shared.NotifyScroll();
        _field.Children.Add(_scroll);
        _field.Children.Add(_empty);
        _field.Children.Add(_loading);
        _field.SizeChanged += (_, _) => { if (_layout is not null) ApplyLayout(refreshItems: false); };

        _root.Children.Add(_header.At(0));
        Bag.Add(() => _headerBag.Dispose());
        _root.Children.Add(_field.At(1));
        _paginationHost = Pagination();
        _root.Children.Add(_paginationHost.At(2));
        var galleryEffect = PresentationEffects.View(PresentationSlots.GalleryEffect, () => Context);
        Grid.SetRowSpan(galleryEffect, 3);
        _root.Children.Add(galleryEffect);

        _root.SizeChanged += (_, _) =>
        {
            ApplyPadding();
            if (_layout?.Primitive is CollectionPrimitives.Carousel or CollectionPrimitives.SingleColumn)
            {
                ApplyLayout(refreshItems: false);
            }
        };

        ResolvePlans();
        _notice.TextWrapping = TextWrapping.Wrap;
        Bag.Add(Observe.Props(
            _vm,
            UpdateState,
            nameof(GalleryViewModel.Status),
            nameof(GalleryViewModel.ErrorMessage),
            nameof(GalleryViewModel.ResultCountText),
            nameof(GalleryViewModel.ErrorNotice)));
        Bag.Add(Observe.Collection(_vm.Cards, () => { _cardByProfile.Clear(); _aspectRange = null; }));
        UpdateState();
    }

    public override FrameworkElement View => _root;

    public override Neuterradise.App.Shell.ScreenStateViewModel Model => _vm;

    public string TopBarCustomizeLabel => UI.T("Gallery.Customize", "Customize Gallery");

    public bool CanTopBarCustomize => true;

    public void OpenTopBarCustomization() =>
        Services.OpenCustomization(CustomizationCategories.Gallery, Context);

    internal bool TryFocusSearch()
    {
        if (!IsActive || _search is not { IsLoaded: true } search) return false;
        static TextBox? FindInput(DependencyObject element)
        {
            if (element is TextBox input) return input;
            for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); index++)
            {
                var found = FindInput(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, index));
                if (found is not null) return found;
            }
            return null;
        }
        return (FindInput(search) as Control ?? search).Focus(FocusState.Programmatic);
    }

    internal void SetWorkspacePageSize(int size) => _vm.SetPageSize(size);

    public GalleryOriginState CaptureOrigin() => _vm.BuildOrigin(_vm.SelectedProfileId, _scroll.VerticalOffset, _scroll.HorizontalOffset);

    /// <summary>A real loaded card for Customization previews: the requested Profile, else the first visible one.</summary>
    public Neuterradise.App.Gallery.GalleryCardViewModel? SampleCard(Guid? profileId) =>
        (profileId is { } id ? _vm.Cards.FirstOrDefault(c => c.ProfileId == id) : null) ?? _vm.Cards.FirstOrDefault();

    private PresentationContext Context => new("gallery");
    internal string CustomizePackId => ResolvePresentation(PresentationSlots.GalleryLayout, Context).Ref.PackId;
    private string? _layoutPackId;

    protected override void RefreshPreviewPresentation(string? slot = null)
    {
        if (slot is not null && slot != PresentationSlots.GalleryLayout) return;
        var horizontal = _scroll.HorizontalOffset;
        var vertical = _scroll.VerticalOffset;
        ResolvePlans();
        _scroll.DispatcherQueue.TryEnqueue(() =>
            _scroll.ChangeView(horizontal, vertical, null, disableAnimation: true));
    }

    private void ResolvePlans()
    {
        var layoutDefinition = ResolvePresentation(PresentationSlots.GalleryLayout, Context);
        _layout = layoutDefinition.PlanAs<GalleryLayoutPlan>();
        _layoutPackId = layoutDefinition.Ref.PackId;
        UpdateScene(layoutDefinition.ContentIdentity);
        _pager?.ApplyPresentation(_layout.Pager, _layout.Dropdowns?.GetValueOrDefault("pageSize"), _layout.Scene?.ViewportArtwork is not null);
        ApplyPadding();
        _measurePinboardByCardAspect = layoutDefinition.Origin == PackOrigin.BuiltIn
            && layoutDefinition.Ref.DefinitionId == "builtin.neuterradise.gallery.pinboard";
        _defaultCard = ResolvePresentation(PresentationSlots.ProfileCard, Context);
        _headerBag.Dispose();
        _headerBag = new Disposables();
        SurfaceComposer.Detach(_count);
        SurfaceComposer.Detach(_notice);
        _header.Content = Header();

        _cardByProfile.Clear();
        _aspectRange = null;
        _presentationGeneration = unchecked(_presentationGeneration + 1);
        _factory.Clear();
        ApplyLayout();
    }

    private void UpdateScene(string? contentIdentity)
    {
        void Update(ref BackdropView? view, BackdropPlan? plan, bool foreground)
        {
            if (plan is null)
            {
                if (view is not null)
                {
                    view.IsSurfaceActive = false;
                    _field.Children.Remove(view);
                    view = null;
                }
                return;
            }
            if (view is null)
            {
                view = new BackdropView { IsHitTestVisible = false };
                if (foreground) _field.Children.Insert(_field.Children.IndexOf(_empty), view);
                else _field.Children.Insert(0, view);
            }
            view.Plan = plan;
            view.IsSurfaceActive = IsActive;
        }
        if (_layout.Scene?.ViewportArtwork is { } path)
        {
            if (_viewportArtwork is null)
            {
                _viewportArtwork = new SkImageView { IsHitTestVisible = false, PlaceholderToken = "transparent",
                    Transform = MediaTransformState.Default with { Fit = "stretch" } };
                Grid.SetRowSpan(_viewportArtwork, 3);
                _root.Children.Insert(0, _viewportArtwork);
            }
            _viewportArtwork.Source = ImageRef.FromPath(path, 1920, contentIdentity);
        }
        else if (_viewportArtwork is not null)
        {
            _root.Children.Remove(_viewportArtwork);
            _viewportArtwork.Source = null;
            _viewportArtwork = null;
        }
        if (_viewportMotion is not null)
        {
            _root.Children.Remove(_viewportMotion);
            _viewportMotion = null;
        }
        if (_layout.Scene?.ViewportMotion is { } motion)
        {
            _viewportMotion = CreateViewportMotion(motion, animate: true, contentIdentity);
            Grid.SetRowSpan(_viewportMotion, 3);
            _root.Children.Insert(1, _viewportMotion);
        }
        Update(ref _sceneBackground, _layout.Scene?.Background, false);
        Update(ref _sceneForeground, _layout.Scene?.Foreground, true);
    }

    internal static FrameworkElement CreateViewportMotion(GalleryViewportMotionPlan plan, bool animate, string? contentIdentity)
    {
        var image = new SkImageView
        {
            Source = ImageRef.FromPath(plan.AssetPath, 512, contentIdentity),
            PlaceholderToken = "transparent",
            Transform = MediaTransformState.Default with { Fit = "stretch" },
            IsHitTestVisible = false,
        };
        // Rotate in source coordinates, then project to the authored viewport rectangle.
        // This keeps a side-view rotor foreshortened at every responsive window size.
        FrameworkElement visual = animate ? new SceneMotionView(image, plan.Motion, 1) : image;
        visual.Width = visual.Height = 256;
        var projection = new Viewbox { Child = visual, Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill,
            IsHitTestVisible = false };
        var canvas = new SurfaceComposer.AdaptiveCanvas(1, 1200, stretchToViewport: true) { IsHitTestVisible = false };
        canvas.Add(projection, plan.Placement);
        return canvas;
    }

    private void ApplyLayout(bool refreshItems = true)
    {
        // Gallery owns the envelope; each Profile card owns its aspect and composition.
        var viewportWidth = Math.Max(180, _field.ActualWidth > 0 ? _field.ActualWidth : _root.ActualWidth);
        var viewportHeight = Math.Max(240, _field.ActualHeight > 0 ? _field.ActualHeight : 540);
        var availableWidth = _layout.Responsive?.Proportional == true
            ? Math.Max(1, (_field.ActualWidth > 0 ? _field.ActualWidth : viewportWidth) - 2 * UI.PagePadding(_root.ActualWidth) - 12)
            : Math.Max(120, viewportWidth - 2 * UI.PagePadding(viewportWidth) - 12);
        var (columns, width) = _layout.GridGeometry(availableWidth, _vm.Cards.Count);
        var fixedSlot = _layout.Scene?.FixedSlot == true;
        if (_layout.Primitive == CollectionPrimitives.Carousel)
        {
            width = Math.Min(_layout.ItemMaxWidth, Math.Max(120, viewportWidth * 0.6));
        }
        var requestedHeight = _layout.ItemAspect is { } containerAspect
            ? width / Math.Max(0.3, containerAspect)
            : _layout.RowHeight;
        var rowHeight = (fixedSlot || _layout.Responsive?.Proportional == true && _layout.ItemAspect is not null ? requestedHeight :
            Math.Min(Math.Max(120, requestedHeight), Math.Max(160, viewportHeight * 0.52))) + VisibleCardActionHeight;

        var columnLimit = _layout.Responsive is not null ? columns : _layout.MaxColumns;
        Layout layout = fixedSlot ? Repeaters.Grid(width, rowHeight, _layout.Spacing, columns) : _layout.Primitive switch
        {
            // Uno Skia's LinedFlowLayout does not reliably realize this Gallery yet.
            // Preserve the curated semantic choices on the proven virtualized hosts.
            CollectionPrimitives.AdaptiveWall => Repeaters.Grid(width, rowHeight, _layout.Spacing, columnLimit),
            CollectionPrimitives.Shelves => Repeaters.Grid(
                width,
                rowHeight,
                _layout.Spacing,
                columnLimit),
            CollectionPrimitives.SingleColumn => Repeaters.Stack(false, _layout.Spacing),
            CollectionPrimitives.List => Repeaters.Stack(false, _layout.Spacing),
            CollectionPrimitives.Carousel => Repeaters.Stack(true, _layout.Spacing),
            _ => Repeaters.Grid(width, rowHeight, _layout.Spacing, columnLimit),
        };
        if (layout is UniformGridLayout gridLayout)
        {
            // The envelope owns row height; FitCardVisual preserves each Profile card aspect inside it.
            gridLayout.ItemsStretch = UniformGridLayoutItemsStretch.None;
        }
        _repeater.Layout = layout;
        _repeater.Width = double.NaN;
        _repeater.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (_layout.Scene?.CardSizing is "intrinsic" or "adaptive-flow" || _layout.HeightPattern is not null)
            _repeater.Layout = new MasonryLayout(_layout,
                index => (_layout.Scene?.CardSizing is "intrinsic" or "adaptive-flow" || _measurePinboardByCardAspect) && index < _vm.Cards.Count
                    ? CardFor(_vm.Cards[index]).PlanAs<CardPlan>().Aspect
                    : _layout.HeightPattern is { } pattern ? pattern[index % pattern.Count] : 1, VisibleCardActionHeight);
        else if (_layout.Primitive is not (CollectionPrimitives.SingleColumn or CollectionPrimitives.List or CollectionPrimitives.Carousel))
        {
            _repeater.Width = Math.Min(availableWidth, columns * width + (columns - 1) * _layout.Spacing);
            _repeater.HorizontalAlignment = HorizontalAlignment.Center;
        }
        foreach (var host in _cardObservers.Keys.OfType<Grid>().ToArray())
        {
            if (CardIn(host) is { } visual)
            {
                UpdateHostGeometry(host, visual);
            }
        }
        var horizontal = _layout.Primitive == CollectionPrimitives.Carousel;
        ScrollInteraction.ConfigureAxis(_scroll, horizontal);
        if (refreshItems)
        {
            _repeater.ItemsSource = null;
            _repeater.ItemsSource = _vm.Cards;
        }
    }

    private void ApplyPadding()
    {
        var padding = UI.PagePadding(_root.ActualWidth);
        _scroll.Padding = new Thickness(padding, 6, padding, 16);
        _header.Margin = new Thickness(0, _root.ActualHeight * (_layout?.Scene?.HeaderSpace ?? 0), 0, 0);
    }

    protected override void OnActivated(AppRoute route)
    {
        if (_sceneBackground is not null) _sceneBackground.IsSurfaceActive = true;
        if (_sceneForeground is not null) _sceneForeground.IsSurfaceActive = true;
        var origin = (route as GalleryRoute)?.Origin;
        if (origin is not null)
        {
            _vm.RestoreOrigin(origin);
        }

        var operation = ActivateAsync(origin, ++_activationGeneration);
        _initialized = true;
        Services.RunUserAction(operation, "GallerySurface.ActivateAsync", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
    }

    private async Task ActivateAsync(GalleryOriginState? origin, int activationGeneration)
    {
        if (_initialized)
        {
            await _vm.RefreshAsync().ConfigureAwait(true);
        }
        else
        {
            await _vm.InitializeAsync().ConfigureAwait(true);
        }

        if (origin is not null && IsActive && activationGeneration == _activationGeneration)
        {
            _scroll.DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsActive || activationGeneration != _activationGeneration) return;
                var horizontal = _layout.Primitive == CollectionPrimitives.Carousel;
                _scroll.ChangeView(horizontal ? origin.AnchorHorizontalOffsetDip : null,
                    horizontal ? null : origin.AnchorOffsetDip, null, disableAnimation: true);
                _scroll.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsActive || activationGeneration != _activationGeneration) return;
                    var index = _vm.Cards.ToList().FindIndex(card => card.ProfileId == origin.AnchorProfileId);
                    if (index >= 0 && _repeater.TryGetElement(index) is Grid host) host.Focus(FocusState.Programmatic);
                });
            });
        }
    }

    protected override void OnSuspended()
    {
        if (_sceneBackground is not null) _sceneBackground.IsSurfaceActive = false;
        if (_sceneForeground is not null) _sceneForeground.IsSurfaceActive = false;
        HoverVideoCoordinator.Shared.StopAll();
    }

    public override void OnPresentationChanged(PresentationChangedEventArgs args)
    {
        var profilePresentationChanged = args.PacksChanged
            || args.Slots.Any(s => s.StartsWith("profile.", StringComparison.Ordinal)
                || s.StartsWith("surface.card", StringComparison.Ordinal));

        if (profilePresentationChanged && _initialized)
        {
            Services.RunUserAction(
                RefreshPresentationAsync(),
                "GallerySurface.RefreshPresentationAsync",
                UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
            return;
        }

        if (profilePresentationChanged
            || args.Slots.Any(s => s.StartsWith("gallery.", StringComparison.Ordinal)
                || s.StartsWith("appearance.", StringComparison.Ordinal)))
        {
            ResolvePlans();
        }
    }

    private async Task RefreshPresentationAsync()
    {
        await _vm.RefreshAsync().ConfigureAwait(true);
        ResolvePlans();
    }

    // ---------------------------------------------------------------- toolbar

    private FrameworkElement Header()
    {
        var search = new AutoSuggestBox
        {
            PlaceholderText = UI.T("Import.SearchProfiles", "Search Profiles"),
            Text = _vm.SearchText,
            ItemsSource = _vm.Suggestions,
            TextMemberPath = nameof(GallerySearchSuggestion.Text),
        };
        search.MinWidth = 0;
        search.HorizontalAlignment = HorizontalAlignment.Stretch;
        _search = search;
        search.Tip(UI.T("SurfaceText.Search.Profile.names.tags.and.categories.A0DAD1CE", "Search Profile names, tags, and categories (Ctrl+F)"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, UI.T("Gallery.Search", "Search Profiles, categories or tags"));
        search.TextChanged += (sender, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                _vm.SearchText = sender.Text;
            }
        };
        search.SuggestionChosen += (_, args) =>
        {
            if (args.SelectedItem is GallerySearchSuggestion suggestion)
            {
                _vm.ApplySuggestion(suggestion);
            }
        };
        search.QuerySubmitted += (sender, args) =>
        {
            if (args.ChosenSuggestion is null)
            {
                _vm.SearchText = sender.Text;
                _vm.DismissSuggestions();
            }
        };
        _headerBag.Add(Observe.Props(_vm, () =>
        {
            if (!string.Equals(search.Text, _vm.SearchText, StringComparison.Ordinal))
            {
                search.Text = _vm.SearchText;
            }
            search.IsSuggestionListOpen = _vm.IsSuggestionFlyoutOpen;
        }, nameof(GalleryViewModel.SearchText), nameof(GalleryViewModel.IsSuggestionFlyoutOpen)));

        void StyleDropdown(ComboBox combo, string key)
        {
            if (_layout.Dropdowns?.GetValueOrDefault(key) is { } style)
                ThemeRuntime.Current.TrackControlFamily(combo, "input", dropdown: () => style);
        }

        ComboBox FacetFilter(bool isCategory)
        {
            var label = isCategory ? UI.T("Gallery.Category", "Category") : UI.T("Gallery.Tag", "Tag");
            var allLabel = isCategory ? UI.T("Gallery.AllCategories", "All categories") : UI.T("Gallery.AllTags", "All tags");
            var options = isCategory ? _vm.Categories : _vm.Tags;
            var combo = new ComboBox { PlaceholderText = label, MinWidth = isCategory ? 140 : 120 };
            StyleDropdown(combo, isCategory ? "category" : "tag");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(combo, label);
            var synchronizing = false;
            void SyncSelection()
            {
                synchronizing = true;
                try
                {
                    var selectedId = isCategory ? _vm.SelectedCategoryId : _vm.SelectedTagId;
                    var index = options.ToList().FindIndex(option => string.Equals(option.Id, selectedId, StringComparison.Ordinal));
                    combo.SelectedIndex = string.IsNullOrWhiteSpace(selectedId)
                        ? 0
                        : index >= 0 ? index + 1 : -1;
                }
                finally
                {
                    synchronizing = false;
                }
            }
            void FillOptions()
            {
                synchronizing = true;
                try
                {
                    combo.ItemsSource = new[] { allLabel }.Concat(options.Select(option => $"{option.Name} ({option.ProfileCount})")).ToList();
                }
                finally
                {
                    synchronizing = false;
                }
                SyncSelection();
            }
            _headerBag.Add(Observe.Collection(options, FillOptions));
            _headerBag.Add(Observe.Props(_vm, SyncSelection,
                isCategory ? nameof(GalleryViewModel.SelectedCategoryId) : nameof(GalleryViewModel.SelectedTagId)));
            FillOptions();
            combo.SelectionChanged += (_, _) =>
            {
                if (synchronizing || combo.SelectedIndex < 0 || combo.SelectedIndex > options.Count) return;
                var selectedId = combo.SelectedIndex == 0 ? null : options[combo.SelectedIndex - 1].Id;
                if (isCategory) _vm.SelectedCategoryId = selectedId;
                else _vm.SelectedTagId = selectedId;
            };
            return combo;
        }

        var category = FacetFilter(isCategory: true);
        var tag = FacetFilter(isCategory: false);

        var favorites = new ToggleButton
        {
            Content = new IconView("icon.profile.favorite", 14, "danger"),
            Width = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            IsChecked = _vm.FavoritesOnly,
        };
        favorites.Click += (_, _) => _vm.FavoritesOnly = favorites.IsChecked == true;
        favorites.Tip(UI.T("Gallery.Favorites", "Favorites"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(favorites, UI.T("Gallery.Favorites", "Favorites"));
        _headerBag.Add(Observe.Props(_vm, () =>
        {
            favorites.IsChecked = _vm.FavoritesOnly;
            favorites.Background = ThemeRuntime.Current.Brush(_vm.FavoritesOnly ? "surfaceSelected" : "transparent");
            favorites.BorderBrush = ThemeRuntime.Current.Brush(_vm.FavoritesOnly ? "borderInteractive" : "borderSubtle");
        }, nameof(GalleryViewModel.FavoritesOnly)));

        var sort = new ComboBox { ItemsSource = _vm.SortOptions.Select(o => o.DisplayName).ToList(), Width = 148 };
        StyleDropdown(sort, "order");
        sort.Tip(UI.T("Gallery.Sort", "Sort"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sort, UI.T("Gallery.Sort", "Sort"));
        sort.SelectedIndex = Math.Max(0, _vm.SortOptions.ToList().FindIndex(o => o.Order == _vm.SortOrder));
        sort.SelectionChanged += (_, _) =>
        {
            if (sort.SelectedIndex >= 0)
            {
                _vm.SortOrder = _vm.SortOptions[sort.SelectedIndex].Order;
            }
        };
        _headerBag.Add(Observe.Props(_vm, () =>
        {
            var selected = _vm.SortOptions.ToList().FindIndex(option => option.Order == _vm.SortOrder);
            sort.SelectedIndex = Math.Max(0, selected);
        }, nameof(GalleryViewModel.SortOrder)));

        ComboBox RatingFilter(Func<int?> read, Action<int?> write, string propertyName)
        {
            var combo = new ComboBox
            {
                ItemsSource = new[] { UI.T("Common.Any", "Any"), "1", "2", "3", "4", "5" },
                SelectedIndex = read() ?? 0,
                MinWidth = 74,
            };
            var synchronizing = false;
            combo.SelectionChanged += (_, _) =>
            {
                if (!synchronizing)
                {
                    write(combo.SelectedIndex <= 0 ? null : combo.SelectedIndex);
                }
            };
            _headerBag.Add(Observe.Props(_vm, () =>
            {
                synchronizing = true;
                combo.SelectedIndex = read() ?? 0;
                synchronizing = false;
            }, propertyName));
            return combo;
        }

        ToggleButton FilterToggle(string label, Func<bool> read, Action<bool> write, string propertyName)
        {
            var toggle = new ToggleButton { Content = label, IsChecked = read() };
            toggle.Click += (_, _) => write(toggle.IsChecked == true);
            _headerBag.Add(Observe.Props(_vm, () => toggle.IsChecked = read(), propertyName));
            return toggle;
        }

        FrameworkElement Field(string label, FrameworkElement control)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
            return UI.V(4, UI.Text(label, "micro", "textMuted"), control is Control native ? UI.DecoratedControl(native) : control);
        }

        var minRating = RatingFilter(() => _vm.MinRating, value => _vm.MinRating = value, nameof(GalleryViewModel.MinRating));
        var maxRating = RatingFilter(() => _vm.MaxRating, value => _vm.MaxRating = value, nameof(GalleryViewModel.MaxRating));
        StyleDropdown(minRating, "minRating");
        StyleDropdown(maxRating, "maxRating");
        var images = FilterToggle(UI.T("Gallery.HasImages", "Images"), () => _vm.HasImages, value => _vm.HasImages = value, nameof(GalleryViewModel.HasImages));
        var videos = FilterToggle(UI.T("Gallery.HasVideos", "Videos"), () => _vm.HasVideos, value => _vm.HasVideos = value, nameof(GalleryViewModel.HasVideos));
        var models = FilterToggle(UI.T("Gallery.HasModels", "3D models"), () => _vm.HasModels, value => _vm.HasModels = value, nameof(GalleryViewModel.HasModels));
        var shared = FilterToggle(UI.T("Gallery.HasSharedMedia", "Shared media"), () => _vm.HasSharedMedia, value => _vm.HasSharedMedia = value, nameof(GalleryViewModel.HasSharedMedia));

        var profileKind = new ComboBox
        {
            ItemsSource = _vm.ProfileKindOptions.Select(option => option.DisplayName).ToList(),
            MinWidth = 132,
        };
        profileKind.SelectedIndex = Math.Max(0, _vm.ProfileKindOptions.ToList().FindIndex(option => option.Kind == _vm.ProfileKindFilter));
        StyleDropdown(profileKind, "profileKind");
        var synchronizingProfileKind = false;
        profileKind.SelectionChanged += (_, _) =>
        {
            if (!synchronizingProfileKind && profileKind.SelectedIndex >= 0)
            {
                _vm.ProfileKindFilter = _vm.ProfileKindOptions[profileKind.SelectedIndex].Kind;
            }
        };
        _headerBag.Add(Observe.Props(_vm, () =>
        {
            synchronizingProfileKind = true;
            profileKind.SelectedIndex = Math.Max(0, _vm.ProfileKindOptions.ToList().FindIndex(option => option.Kind == _vm.ProfileKindFilter));
            synchronizingProfileKind = false;
        }, nameof(GalleryViewModel.ProfileKindFilter)));

        var related = UI.Button(
            _vm.RelatedToProfileButtonLabel,
            null,
            ButtonKind.Secondary,
            "icon.action.search",
            _vm.PickRelatedToProfileCommand);
        _headerBag.Add(Observe.Props(
            _vm,
            () => related.Content = _vm.RelatedToProfileButtonLabel,
            nameof(GalleryViewModel.RelatedToProfileButtonLabel),
            nameof(GalleryViewModel.RelatedToProfileName),
            nameof(GalleryViewModel.HasRelatedToProfileFilter)));

        var filterFlyout = new Flyout();
        var clear = UI.IconButton(
            "icon.action.close",
            UI.T("Gallery.ClearFilters", "Clear filters"),
            () => _vm.ClearFilters());
        var activeFilters = UI.Wrap(4);
        var activeSection = UI.V(5,
            UI.Text(UI.T("Gallery.MoreFilters", "More filters"), "micro", "textMuted"),
            activeFilters);
        var filterCount = UI.Badge("0", "accent");
        FrameworkElement? moreFiltersAnchor = null;
        var moreFilters = UI.Button(UI.T("Gallery.MoreFilters", "More filters"), () => filterFlyout.ShowAt(moreFiltersAnchor!), ButtonKind.Ghost);
        moreFiltersAnchor = moreFilters;
        moreFilters.Content = UI.H(5,
            new IconView("icon.action.more", 14, "textSecondary"),
            UI.Text(UI.T("Gallery.MoreFilters", "More filters"), "control"),
            filterCount);
        var filterFields = UI.V(12,
            UI.Grid("auto", "*,auto",
                UI.Text(UI.T("Gallery.MoreFilters", "More filters"), "section-title").At(0, 0),
                UI.IconButton("icon.action.close", UI.T("Common.Close", "Close"), () => filterFlyout.Hide()).At(0, 1)),
            activeSection,
            new ResponsiveForm(140, 8,
                Field(UI.T("Gallery.Category", "Category"), category),
                Field(UI.T("Gallery.Tag", "Tag"), tag)),
            UI.Divider(),
            Field(UI.T("Gallery.Filters.Profiles", "Profiles"), profileKind),
            related,
            new ResponsiveForm(100, 8,
                Field(UI.T("Gallery.MinRating", "Min rating"), minRating),
                Field(UI.T("Gallery.MaxRating", "Max rating"), maxRating)),
            UI.Divider(),
            UI.V(5, UI.Text(UI.T("Gallery.Filters.Media", "Media"), "micro", "textMuted"),
                UI.Wrap(5, images, videos, models, shared)));
        filterFields.Width = 360;
        var filterScroll = UI.Scroll(filterFields);
        filterScroll.MaxHeight = 440;
        filterFlyout.Content = filterScroll;
        filterFlyout.Opened += (_, _) =>
        {
            var width = _root.ActualWidth > 0 ? _root.ActualWidth : 720;
            var height = _root.ActualHeight > 0 ? _root.ActualHeight : 600;
            filterFields.Width = Math.Min(360, Math.Max(160, width - 56));
            filterScroll.MaxHeight = Math.Min(440, Math.Max(160, height - 64));
        };
        related.Click += (_, _) => filterFlyout.Hide();
        void UpdateActiveFilters()
        {
            activeFilters.Children.Clear();
            foreach (var filter in _vm.ActiveFilters)
            {
                var kind = filter.Kind;
                var chip = UI.Chip(filter.DisplayText + " ×", true, () => _vm.RemoveFilterCommand.Execute(kind));
                chip.MaxWidth = 320;
                chip.Tip(filter.DisplayText);
                activeFilters.Children.Add(chip);
            }
            var count = _vm.ActiveFilters.Count;
            activeSection.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            filterCount.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            filterCount.Child = UI.Text(count.ToString(System.Globalization.CultureInfo.CurrentCulture), "badge", "textOnAccent");
            clear.Visibility = count == 0 && !_vm.HasSearchText ? Visibility.Collapsed : Visibility.Visible;
            moreFilters.Tip(count == 0
                ? UI.T("Gallery.MoreFilters", "More filters")
                : string.Join(" · ", _vm.ActiveFilters.Select(filter => filter.DisplayText)));
        }
        _headerBag.Add(Observe.Collection(_vm.ActiveFilters, UpdateActiveFilters));
        _headerBag.Add(Observe.Props(_vm, UpdateActiveFilters, nameof(GalleryViewModel.HasSearchText)));
        var titleRow = UI.H(8);
        if (_layout.Scene?.ViewportArtwork is null)
            titleRow.Children.Add(UI.Text(UI.T("Nav.Gallery", "Gallery"), "page-title"));
        titleRow.Children.Add(_count.Align(vertical: VerticalAlignment.Center));
        var searchRow = UI.Grid("auto", "auto,*",
            new IconView("icon.action.search", 14, "textMuted").Align(vertical: VerticalAlignment.Center).Margin(0, 0, 6, 0).At(0, 0),
            UI.DecoratedControl(search).At(0, 1));
        searchRow.Width = 240;
        search.Width = double.NaN;
        search.MinWidth = 0;
        FrameworkElement toolbar;
        if (_layout.Toolbar is "feed" or "catalog")
        {
            favorites.Content = UI.T("Gallery.Favorites", "Favorites");
            favorites.Width = double.NaN;
            favorites.Padding = new Thickness(8, 4, 8, 4);
            searchRow.Width = double.NaN;
            searchRow.MaxWidth = 620;
            searchRow.HorizontalAlignment = HorizontalAlignment.Stretch;
            var inlineCategory = UI.DecoratedControl(FacetFilter(isCategory: true));
            var inlineTag = UI.DecoratedControl(FacetFilter(isCategory: false));
            SurfaceComposer.Detach(activeSection);
            toolbar = _layout.Toolbar == "feed"
                ? UI.V(8, UI.Wrap(8, titleRow, favorites, moreFilters, clear), searchRow, UI.Wrap(8, inlineCategory, inlineTag, sort), activeSection)
                : UI.V(6, UI.Wrap(8, titleRow, searchRow, sort, moreFilters, clear), UI.Wrap(8, inlineCategory, inlineTag, favorites), activeSection);
        }
        else
        {
            if (_layout.Toolbar == "drawer") searchRow.Width = 220;
            toolbar = UI.Wrap(8, titleRow, searchRow, sort, favorites, moreFilters, clear);
        }
        UpdateActiveFilters();
        var header = _layout.Scene?.ViewportArtwork is not null
            ? new Border { Child = UI.V(6, toolbar, _notice), Background = ThemeRuntime.Current.Brush("transparent") }
            : UI.Surface(UI.V(6, toolbar, _notice), Material.Grounded, 0, 0);
        if (_layout.Scene?.ViewportArtwork is not null)
        {
            foreach (var control in new Control[] { search, sort, favorites, moreFilters, clear })
                if (!ReferenceEquals(control, sort) || _layout.Dropdowns?.ContainsKey("order") != true)
                    UI.StyleOverlayControl(control);
        }
        else
        {
            header.BorderBrush = ThemeRuntime.Current.Brush("borderSubtle");
            header.BorderThickness = new Thickness(0, 0, 0, 1);
        }
        header.Padding = new Thickness(14, 8, 14, 8);
        _notice.Visibility = string.IsNullOrWhiteSpace(_notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        return header;
    }

    private FrameworkElement Pagination()
    {
        var pager = new PaginationBar(
            _vm,
            () => _vm.RangeText,
            () => _vm.PageIndex,
            () => _vm.TotalPages,
            GalleryViewModel.PageSizeOptions,
            () => _vm.PageSize,
            size =>
            {
                ResetBrowseOffset();
                _vm.SetPageSizeCommand.Execute(size);
            },
            page =>
            {
                ResetBrowseOffset();
                _ = _vm.GoToPageAsync(page);
            });
        _pager = pager;
        Bag.Add(pager);
        return pager.View.Margin(14, 4, 14, 6);
    }

    private void ResetBrowseOffset() =>
        _scroll.ChangeView(0, 0, null, disableAnimation: true);

    private void UpdateState()
    {
        _count.Text = _vm.ResultCountText;
        var notice = _vm.ErrorNotice ?? (_vm.HasError ? _vm.ErrorMessage : null);
        _notice.Text = notice ?? string.Empty;
        _notice.Visibility = string.IsNullOrWhiteSpace(notice) ? Visibility.Collapsed : Visibility.Visible;
        var loading = _vm.IsLoading;
        _loading.IsActive = loading;
        _loading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _paginationHost.Visibility = loading || !_vm.IsEmptyLibrary && !_vm.IsNoResults
            ? Visibility.Visible
            : Visibility.Collapsed;
        _empty.Children.Clear();
        if (!loading && (_vm.IsEmptyLibrary || _vm.IsNoResults))
        {
            _empty.Visibility = Visibility.Visible;
            _empty.Children.Add(UI.V(12,
                new IconView("icon.navigation.gallery", 40, "textMuted").Align(HorizontalAlignment.Center),
                UI.Text(_vm.IsEmptyLibrary ? UI.T("Gallery.Empty", "Your collection is empty.") : _vm.NoResultsText, "section-title").Align(HorizontalAlignment.Center),
                _vm.IsEmptyLibrary
                    ? UI.Button(UI.T("Home.Empty.Import", "Import media"), () => Services.Navigation.ResetToTopLevel(new ImportRoute()), ButtonKind.Primary).Align(HorizontalAlignment.Center)
                    : UI.Button(UI.T("Gallery.ClearFilters", "Clear filters"), () => _vm.ClearFilters()).Align(HorizontalAlignment.Center)).Align(HorizontalAlignment.Center, VerticalAlignment.Center));
        }
        else
        {
            _empty.Visibility = Visibility.Collapsed;
        }
    }

    // ---------------------------------------------------------------- cards

    private (double Min, double Max) CardAspectRange()
    {
        if (_aspectRange is { } cached) return cached;
        var min = .63;
        var max = 16d / 9;
        foreach (var card in _vm.Cards)
        {
            var aspect = CardFor(card).PlanAs<CardPlan>().Aspect;
            min = Math.Min(min, aspect);
            max = Math.Max(max, aspect);
        }
        _aspectRange = (min, max);
        return (min, max);
    }

    private CompiledDefinition CardFor(GalleryCardViewModel card)
    {
        if (_cardByProfile.TryGetValue(card.ProfileId, out var cached))
        {
            return cached;
        }

        var state = new ProfilePresentationState(card.ProfileId, 0, null, card.Appearance);
        var context = new PresentationContext("gallery", card.ProfileId, null, state);
        var definition = ResolvePresentation(PresentationSlots.ProfileCard, context);
        _cardByProfile[card.ProfileId] = definition;
        return definition;
    }

    private string KindOf(object? data) => data is GalleryCardViewModel card
        ? $"{_presentationGeneration}:{CardFor(card).Ref}"
        : $"{_presentationGeneration}:empty";

    private const double CardActionHeight = 34;
    private double VisibleCardActionHeight => Services.Root?.ShowsCardCustomize(_layoutPackId) == false ? 0 : CardActionHeight;

    internal void RefreshCustomizeVisibility() => ApplyLayout(refreshItems: false);

    private bool IsCatalogue => _layout.Toolbar == "feed" && _layout.Primitive == CollectionPrimitives.AdaptiveWall;

    private static CardVisual? CardIn(Grid host) => host.Children.FirstOrDefault() switch
    {
        CardVisual card => card,
        Grid slot => slot.Children.OfType<CardVisual>().FirstOrDefault(),
        _ => null,
    };

    internal static Button CreateCardAction(GalleryScenePlan? scene, Action action)
    {
        var label = UI.T("Card.Customize", "Customize Card");
        if (scene?.ActionArtwork is not { } path)
            return UI.Button(label, action, ButtonKind.Ghost, "icon.navigation.customize");

        var machine = new SkImageView { Source = ImageRef.FromPath(path, 768), PlaceholderToken = "transparent",
            Transform = MediaTransformState.Default with { Fit = "stretch" } };
        var text = UI.Text(label, "control", scene.ActionText, 1);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.VerticalAlignment = VerticalAlignment.Center;
        var content = new Grid { IsHitTestVisible = false };
        content.Children.Add(machine);
        content.Children.Add(text);
        var button = new Button
        {
            Content = content, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Height = CardActionHeight, MinHeight = 0, MinWidth = 0,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        button.Tip(label);
        button.Click += (_, _) => action();
        var hovered = false;
        void Paint()
        {
            var theme = ThemeRuntime.Current;
            text.Foreground = theme.Brush(hovered ? scene.ActionHoverText : scene.ActionText);
            machine.Opacity = hovered ? 1 : .9;
        }
        ThemeRuntime.Current.TrackControl(button, value =>
        {
            var theme = ThemeRuntime.Current;
            value.Padding = new Thickness(0);
            value.BorderThickness = new Thickness(0);
            value.Background = theme.Brush("transparent");
            value.BorderBrush = theme.Brush("transparent");
            value.FocusVisualPrimaryBrush = theme.Brush(scene.ActionHoverText);
            foreach (var suffix in new[] { "", "PointerOver", "Pressed", "Disabled" })
            {
                value.Resources["ButtonBackground" + suffix] = theme.Brush("transparent");
                value.Resources["ButtonBorderBrush" + suffix] = theme.Brush("transparent");
            }
            Paint();
        });
        button.PointerEntered += (_, _) => { hovered = true; Paint(); };
        button.PointerExited += (_, _) => { hovered = false; Paint(); };
        button.PointerCanceled += (_, _) => { hovered = false; Paint(); };
        button.Unloaded += (_, _) => { hovered = false; Paint(); };
        return button;
    }

    private bool _pinBusy;

    private async Task TogglePinAsync(Guid id)
    {
        if (_pinBusy) return;
        _pinBusy = true;
        try
        {
            var key = "gallery.pin." + id.ToString("D");
            var pinned = await Services.Catalog.SettingsReads.GetSettingValueAsync(key) == "true";
            await Services.Catalog.SettingsWrites.SetProfilePinnedAsync(id, !pinned);
            if (IsActive) await _vm.RefreshAsync();
            Services.Toast(pinned ? UI.T("Interaction.Unpinned", "Profile unpinned") : UI.T("Interaction.Pinned", "Profile pinned"));
        }
        finally { _pinBusy = false; }
    }

    private FrameworkElement Create(string kind, object? data)
    {
        var definition = data is GalleryCardViewModel card ? CardFor(card) : _defaultCard;
        var catalogue = IsCatalogue || _layout.Primitive == CollectionPrimitives.SingleColumn;
        var host = UI.Grid("*,34", catalogue ? "auto,*" : "*");
        host.IsTabStop = true;
        var open = new MenuFlyoutItem { Text = UI.T("Gallery.OpenProfile", "Open Profile") };
        var edit = new MenuFlyoutItem { Text = UI.T("Profile.Edit", "Edit details") };
        var favorite = new MenuFlyoutItem { Text = UI.T("Profile.Favorite.Add", "Add to favorites") };
        var pin = new MenuFlyoutItem { Text = UI.T("Interaction.Pin", "Pin / unpin Profile") };
        pin.Click += (_, _) =>
        {
            if (host.DataContext is GalleryCardViewModel item)
                Services.RunUserAction(TogglePinAsync(item.ProfileId), "Gallery.Pin", UI.T("Gallery.RefreshFailed", "Gallery could not be refreshed."));
        };
        var compare = new MenuFlyoutItem { Text = UI.T("Interaction.Compare", "Compare") };
        compare.Click += (_, _) =>
        {
            if (host.DataContext is GalleryCardViewModel item) Services.Root?.CompareProfile(item.ProfileId);
        };
        var customizeItem = new MenuFlyoutItem { Text = UI.T("Card.Customize", "Customize Card") };
        var galleryItem = new MenuFlyoutItem { Text = TopBarCustomizeLabel };
        var menu = new MenuFlyout();
        menu.Items.Add(open);
        menu.Items.Add(edit);
        menu.Items.Add(favorite);
        menu.Items.Add(pin);
        menu.Items.Add(compare);
        menu.Items.Add(customizeItem);
        menu.Opening += (_, _) =>
        {
            var bound = host.DataContext as GalleryCardViewModel;
            edit.IsEnabled = favorite.IsEnabled = bound?.Kind == Neuterradise.App.Profiles.ProfileKind.Normal;
            favorite.Text = bound?.IsFavorite == true
                ? UI.T("Profile.Favorite.Remove", "Remove from favorites")
                : UI.T("Profile.Favorite.Add", "Add to favorites");
        };
        edit.Click += (_, _) => OpenCard(editOnOpen: true);
        favorite.Click += (_, _) =>
        {
            if (host.DataContext is GalleryCardViewModel item)
                Services.RunUserAction(_vm.SetProfileFavoriteAsync(item.ProfileId, !item.IsFavorite),
                    "GallerySurface.SetFavorite", UI.T("Profile.FavoriteFailed", "The favorite state could not be saved."));
        };
        menu.Items.Add(galleryItem);
        host.ContextFlyout = menu;
        galleryItem.Click += (_, _) => OpenTopBarCustomization();
        open.Click += (_, _) => OpenCard();
        void OpenCard(bool editOnOpen = false)
        {
            if (host.DataContext is not GalleryCardViewModel item) return;
            HoverVideoCoordinator.Shared.StopAll();
            _vm.SelectProfile(item.ProfileId);
            _vm.OpenProfile(item.ProfileId, CaptureOrigin(), editOnOpen);
        }
        void CustomizeCard()
        {
            if (host.DataContext is not GalleryCardViewModel item) return;
            HoverVideoCoordinator.Shared.StopAll();
            var state = new ProfilePresentationState(item.ProfileId, 0, null, item.Appearance);
            Services.OpenCustomization(CustomizationCategories.Profile,
                PresentationContext.ForProfile(state, "gallery"), PresentationSlots.ProfileCard);
        }
        customizeItem.Click += (_, _) => CustomizeCard();
        var visual = new CardVisual(definition)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var customize = CreateCardAction(_layout.Scene, CustomizeCard);
        customize.Height = CardActionHeight;
        customize.MinHeight = 0;
        customize.HorizontalAlignment = _layout.Scene?.ActionArtwork is not null ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        customize.Tapped += (_, args) => args.Handled = true;
        if (_layout.Scene is { } scene)
        {
            var slot = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            if (scene.ItemOverlay is { } overlay && scene.OverlayPlacement == "behind")
                slot.Children.Add(new SkImageView { Source = ImageRef.FromPath(overlay, 960), PlaceholderToken = "transparent", IsHitTestVisible = false });
            visual.VerticalAlignment = VerticalAlignment.Center;
            if (scene.CardRotation != 0 || scene.CardSkew != 0)
            {
                visual.RenderTransformOrigin = new Windows.Foundation.Point(.5, .5);
                var geometry = new Microsoft.UI.Xaml.Media.CompositeTransform { Rotation = scene.CardRotation, SkewX = scene.CardSkew };
                visual.RenderTransform = new Microsoft.UI.Xaml.Media.TransformGroup { Children = { visual.RenderTransform, geometry } };
            }
            slot.Children.Add(visual);
            if (scene.ItemOverlay is { } front && scene.OverlayPlacement == "front")
                slot.Children.Add(new SkImageView { Source = ImageRef.FromPath(front, 960), PlaceholderToken = "transparent", IsHitTestVisible = false });
            host.Children.Add(slot);
            slot.SizeChanged += (_, _) => FitCardVisual(host, visual);
        }
        else host.Children.Add(visual);
        if (catalogue)
        {
            var details = UI.Grid("*,*,*,*", "*");
            details.RowSpacing = 6;
            details.Margin = new Thickness(12, 0, 8, 0);
            details.Children.Add(CatalogueInfo(UI.T("Profile.Overview", "Overview")).At(0));
            details.Children.Add(CatalogueInfo(UI.T("Profile.Related", "Related")).At(1));
            details.Children.Add(CatalogueInfo(UI.F("Gallery.Catalogue.Updated", "Updated {0}", string.Empty).Trim()).At(2));
            details.Children.Add(CatalogueInfo(UI.F("Gallery.Catalogue.Created", "Created {0}", string.Empty).Trim()).At(3));
            host.Children.Add(details.At(0, 1));
            customize.HorizontalAlignment = HorizontalAlignment.Left;
            customize.Margin = new Thickness(20, 0, 0, 0);
            host.Children.Add(customize.At(1, 1));
        }
        else
        {
            host.Children.Add(customize.At(1));
        }
        host.SizeChanged += (_, _) => FitCardVisual(host, visual);
        UpdateHostGeometry(host, visual);

        host.Tapped += (_, _) => OpenCard();
        host.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Enter && ReferenceEquals(args.OriginalSource, host))
            {
                args.Handled = true;
                OpenCard();
            }
        };
        host.PointerEntered += (_, _) =>
        {
            if (visual.Plan.HoverRoot is null && host.DataContext is GalleryCardViewModel { HasBannerHover: true } item
                && (visual.Plan.UsesBanner || visual.Plan.Hover is "spotlight" or "banner")
                && visual.BannerMediaHost is { } mediaHost)
            {
                HoverVideoCoordinator.Shared.Play(mediaHost, item.BannerHoverPath, visual.BannerHoverTransform, visual.BannerMediaAperture);
            }
        };
        host.PointerExited += (_, _) =>
        {
            if (visual.Plan.HoverRoot is null && visual.BannerMediaHost is { } mediaHost)
            {
                HoverVideoCoordinator.Shared.Release(mediaHost);
            }
        };
        return host;
    }

    private static Border CatalogueInfo(string title) => new()
    {
        Child = UI.V(2,
            UI.Text(title, "micro", "textMuted", 1),
            UI.Text(string.Empty, "caption", "textSecondary", 2)),
        Background = ThemeRuntime.Current.Brush("surface2"),
        BorderBrush = ThemeRuntime.Current.Brush("borderSubtle"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(9, 5, 9, 5),
    };

    private void Bind(FrameworkElement element, object? data)
    {
        if (data is not GalleryCardViewModel card || element is not Grid host || CardIn(host) is not { } visual)
        {
            return;
        }

        if (_cardObservers.Remove(host, out var previousObserver))
        {
            previousObserver.Dispose();
        }
        host.DataContext = card;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, card.DisplayName);
        UpdateHostGeometry(host, visual);
        Services.ProfileSnapshots.Warm(card.ProfileId);
        void UpdateCard() => ApplyCardData(host, visual, card);
        _cardObservers[host] = Observe.Props(
            card,
            UpdateCard,
            nameof(GalleryCardViewModel.IsSelected),
            nameof(GalleryCardViewModel.DisplayName),
            nameof(GalleryCardViewModel.CategoryName),
            nameof(GalleryCardViewModel.Tags),
            nameof(GalleryCardViewModel.Rating),
            nameof(GalleryCardViewModel.IsFavorite),
            nameof(GalleryCardViewModel.MediaCount),
            nameof(GalleryCardViewModel.RelatedProfileCount),
            nameof(GalleryCardViewModel.Overview),
            nameof(GalleryCardViewModel.CreatedAtUtc),
            nameof(GalleryCardViewModel.UpdatedAtUtc),
            nameof(GalleryCardViewModel.Appearance),
            nameof(GalleryCardViewModel.CoverAppearance),
            nameof(GalleryCardViewModel.CoverSource),
            nameof(GalleryCardViewModel.BannerImageSource),
            nameof(GalleryCardViewModel.BannerHoverPath));
        UpdateCard();
    }

    private void ApplyCardData(Grid host, CardVisual visual, GalleryCardViewModel card)
    {
        var plan = visual.Plan;
        var coverWidth = (int)Math.Clamp(_layout.ItemMinWidth * 1.5, 160, 720);
        var data = CardDataFactory.From(card, Services.Presentation, coverWidth, plan.UsesBanner ? coverWidth * 2 : coverWidth);
        visual.Bind(data);
        visual.IsSelected = card.IsSelected;
        if ((IsCatalogue || _layout.Primitive == CollectionPrimitives.SingleColumn)
            && host.Children.Count > 2 && host.Children[1] is Grid details)
        {
            static void SetInfo(Grid panel, int index, string value)
            {
                var border = (Border)panel.Children[index];
                var text = (StackPanel)border.Child;
                ((TextBlock)text.Children[1]).Text = value;
                ((TextBlock)text.Children[1]).Tip(value);
            }

            SetInfo(details, 0, string.IsNullOrWhiteSpace(card.Overview)
                ? UI.T("Profile.Overview.EmptyTitle", "No Overview yet")
                : card.Overview);
            SetInfo(details, 1, data.RelatedCount > 0
                ? data.TextFor(SemanticSlots.ProfileRelatedCount)
                : UI.T("Gallery.Catalogue.NoConnections", "No related Profiles"));
            SetInfo(details, 2, card.UpdatedAtUtc.ToLocalTime().ToString(
                "d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture));
            SetInfo(details, 3, card.CreatedAtUtc.ToLocalTime().ToString(
                "d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    private void UpdateHostGeometry(Grid host, CardVisual visual)
    {
        var actionHeight = VisibleCardActionHeight;
        host.RowDefinitions[1].Height = new GridLength(actionHeight);
        if (host.Children.OfType<Button>().FirstOrDefault() is { } customize)
            customize.Visibility = actionHeight > 0 ? Visibility.Visible : Visibility.Collapsed;
        host.Width = double.NaN;
        host.Height = double.NaN;
        host.HorizontalAlignment = HorizontalAlignment.Stretch;

        if (IsCatalogue)
        {
            host.Height = _layout.RowHeight + VisibleCardActionHeight;
        }
        else if (_layout.Primitive == CollectionPrimitives.SingleColumn)
        {
            var viewportWidth = Math.Max(180, _field.ActualWidth > 0 ? _field.ActualWidth : _root.ActualWidth);
            var viewportHeight = Math.Max(160, _field.ActualHeight > 0 ? _field.ActualHeight : 720);
            var availableWidth = Math.Max(180, viewportWidth - (2 * UI.PagePadding(viewportWidth)) - 8);
            var visualHeight = Math.Min(320, Math.Max(160, viewportHeight * 0.46));
            host.Width = availableWidth;
            host.Height = visualHeight + VisibleCardActionHeight;
            host.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else if (_layout.Primitive == CollectionPrimitives.List)
        {
            host.Height = _layout.RowHeight + VisibleCardActionHeight;
        }
        else if (_layout.Primitive == CollectionPrimitives.Carousel)
        {
            var viewportWidth = Math.Max(180, _field.ActualWidth > 0 ? _field.ActualWidth : _root.ActualWidth);
            var viewportHeight = Math.Max(240, _field.ActualHeight > 0 ? _field.ActualHeight : 540);
            host.Width = Math.Min(_layout.ItemMaxWidth, Math.Max(120, viewportWidth * 0.6));
            host.Height = Math.Min(Math.Max(120, _layout.RowHeight), Math.Max(160, viewportHeight * 0.52)) + VisibleCardActionHeight;
        }

        FitCardVisual(host, visual);
    }

    private void FitCardVisual(Grid host, CardVisual visual)
    {
        // Recycled ItemsRepeater hosts may receive a final tiny arrange while unbound.
        if (host.DataContext is not GalleryCardViewModel) return;
        var width = host.ActualWidth;
        var height = Math.Max(0, host.ActualHeight - VisibleCardActionHeight);
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (host.Children.OfType<Button>().FirstOrDefault() is { } action) action.MaxWidth = width;
        var aspect = Math.Max(0.3, visual.Plan.Aspect);
        if (_layout.Scene is { } scene && host.Children[0] is Grid slot)
        {
            var slotWidth = IsCatalogue || _layout.Primitive == CollectionPrimitives.SingleColumn
                ? width * .38 : width;
            var slotHeight = height;
            // Keep native details/actions outside the clipped artwork slot.
            if (IsCatalogue || _layout.Primitive == CollectionPrimitives.SingleColumn)
            {
                slot.Width = slotWidth;
                slot.HorizontalAlignment = HorizontalAlignment.Left;
            }
            var range = scene.CardSizing == "equal-area" ? CardAspectRange() : (aspect, aspect);
            var (cardWidth, cardHeight) = scene.FitCard(slotWidth * (1 - 2 * scene.ItemInset),
                slotHeight * (1 - 2 * scene.ItemInset), aspect, range.Item1, range.Item2);
            visual.Width = cardWidth;
            visual.Height = cardHeight;
            if (scene.CardSizing == "crop")
            {
                if (slot.Clip is not Microsoft.UI.Xaml.Media.RectangleGeometry clip)
                    slot.Clip = clip = new Microsoft.UI.Xaml.Media.RectangleGeometry();
                clip.Rect = new Windows.Foundation.Rect(slotWidth * scene.ItemInset, slotHeight * scene.ItemInset,
                    slotWidth * (1 - 2 * scene.ItemInset), slotHeight * (1 - 2 * scene.ItemInset));
            }
            else slot.Clip = null;
            return;
        }
        if (IsCatalogue || _layout.Primitive == CollectionPrimitives.SingleColumn)
        {
            visual.Width = Math.Min(width * 0.38, height * aspect);
            visual.Height = Math.Min(height, visual.Width / aspect);
            visual.HorizontalAlignment = HorizontalAlignment.Left;
            return;
        }
        if (width / height > aspect)
        {
            visual.Height = height;
            visual.Width = height * aspect;
        }
        else
        {
            visual.Width = width;
            visual.Height = width / aspect;
        }

        if (host.Children.OfType<Button>().FirstOrDefault() is { } customize)
        {
            var y = _layout.Scene is null ? Math.Min(0, visual.Height - height) : 0;
            if (customize.RenderTransform is not Microsoft.UI.Xaml.Media.TranslateTransform translate)
                customize.RenderTransform = translate = new Microsoft.UI.Xaml.Media.TranslateTransform();
            if (translate.Y != y) translate.Y = y;
        }
    }

    public override void Dispose()
    {
        if (_sceneBackground is not null) _sceneBackground.IsSurfaceActive = false;
        if (_sceneForeground is not null) _sceneForeground.IsSurfaceActive = false;
        foreach (var observer in _cardObservers.Values.ToList())
        {
            observer.Dispose();
        }
        _cardObservers.Clear();
        HoverVideoCoordinator.Shared.StopAll();
        _factory.Clear();
        base.Dispose();
    }
    private void Recycle(FrameworkElement element)
    {
        if (element is not Grid host)
        {
            return;
        }

        if (CardIn(host) is { } visual)
        {
            visual.ResetHover();
            if (visual.BannerMediaHost is { } mediaHost) HoverVideoCoordinator.Shared.Release(mediaHost);
        }
        if (_cardObservers.Remove(host, out var observer))
        {
            observer.Dispose();
        }
        host.DataContext = null;
    }
}

/// <summary>A simple wrapping row for toolbars (few, fixed children — not for collections).</summary>
public sealed class VariableWrap : Panel
{
    private readonly double _spacing;

    public VerticalAlignment LineVerticalAlignment { get; set; } = VerticalAlignment.Center;

    public VariableWrap(double spacing, params UIElement[] children)
    {
        _spacing = spacing;
        foreach (var child in children)
        {
            Children.Add(child);
        }
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        double x = 0, y = 0, row = 0, width = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Windows.Foundation.Size(availableSize.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            var childWidth = Math.Min(size.Width, availableSize.Width);
            var gap = x > 0 ? _spacing : 0;
            if (x > 0 && x + gap + childWidth > availableSize.Width)
            {
                x = 0;
                y += row + _spacing;
                row = 0;
                gap = 0;
            }
            x += gap + childWidth;
            row = Math.Max(row, size.Height);
            width = Math.Max(width, x);
        }
        // Intrinsic width lets nested filter groups share a row instead of each taking the viewport.
        return new Windows.Foundation.Size(width, y + row);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        double x = 0, y = 0, row = 0;
        var line = new List<(UIElement Child, double X, double Width, double Height)>();
        void ArrangeLine()
        {
            foreach (var item in line)
            {
                var offset = LineVerticalAlignment switch
                {
                    VerticalAlignment.Bottom => row - item.Height,
                    VerticalAlignment.Center => (row - item.Height) / 2,
                    _ => 0,
                };
                item.Child.Arrange(new Windows.Foundation.Rect(item.X, y + offset, item.Width, item.Height));
            }
            line.Clear();
        }
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            var childWidth = Math.Min(size.Width, finalSize.Width);
            var gap = x > 0 ? _spacing : 0;
            if (x > 0 && x + gap + childWidth > finalSize.Width)
            {
                ArrangeLine();
                x = 0;
                y += row + _spacing;
                row = 0;
                gap = 0;
            }
            x += gap;
            line.Add((child, x, childWidth, size.Height));
            x += childWidth;
            row = Math.Max(row, size.Height);
        }
        ArrangeLine();
        return finalSize;
    }
}
