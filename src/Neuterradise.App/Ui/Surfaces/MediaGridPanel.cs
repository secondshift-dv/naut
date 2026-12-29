using Microsoft.UI.Xaml;
using ToggleButton = Microsoft.UI.Xaml.Controls.Primitives.ToggleButton;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Design.MediaLayouts;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;

namespace Neuterradise.App.Ui;

public sealed class MediaGridPanel : IDisposable
{
    private readonly AppServices _services;
    private readonly MediaGridViewModel _vm;
    private readonly Func<PresentationContext> _context;
    private readonly Func<string, PresentationContext, CompiledDefinition> _resolve;
    private readonly Grid _root = UI.Grid("auto,auto,auto", "*");
    private readonly ItemsRepeater _repeater;
    private readonly PooledElementFactory _factory;
    private readonly TextBlock _state = UI.WrappedText(string.Empty, "body-muted");
    private readonly Border _stateHost = new();
    private readonly IconView _stateIcon = new("icon.media.image", 28, "textMuted")
    {
        HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly ProgressRing _loading = new()
    {
        Width = 24, Height = 24, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center,
    };
    private readonly Disposables _bag = new();
    private readonly HashSet<MediaCardView> _views = [];
    private MediaLayoutDefinition _layout;
    private string _browse = "wall";
    private MediaCollectionPlan? _collection;
    private ComboBox? _relationDropdown;
    private ComboBox? _orderDropdown;
    private PaginationBar? _pager;

    public MediaGridPanel(AppServices services, MediaGridViewModel vm, Func<PresentationContext> context, Func<string, PresentationContext, CompiledDefinition>? resolve = null, Action? bringMediaIntoView = null)
    {
        _services = services;
        _vm = vm;
        _context = context;
        _resolve = resolve ?? ((slot, current) => _services.Presentation.ResolveCompiled(slot, current));
        _layout = ResolveLayout();
        _factory = new PooledElementFactory(KindOf, Create, Bind, Recycle, Discard);
        _repeater = new ItemsRepeater { Name = "ProfileMedia", ItemTemplate = _factory };
        ApplyBrowse();
        var stage = new Grid { MinHeight = 96 };
        stage.Children.Add(_repeater);
        _stateHost.Child = UI.V(8,
            _loading, _stateIcon,
            _state.Align(HorizontalAlignment.Center));
        _stateHost.Padding = new Thickness(16);
        _stateHost.CornerRadius = new CornerRadius(10);
        _stateHost.Background = ThemeRuntime.Current.Brush("surface1");
        _stateHost.HorizontalAlignment = HorizontalAlignment.Center;
        _stateHost.VerticalAlignment = VerticalAlignment.Center;
        _stateHost.MaxWidth = 360;
        _stateHost.IsHitTestVisible = false;
        stage.Children.Add(_stateHost);
        _root.Children.Add(Toolbar().At(0));
        _root.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape && _vm.Selection.Count > 0)
            {
                _vm.Selection.Clear();
                args.Handled = true;
            }
        };
        _root.Children.Add(stage.At(1));

        var pager = new PaginationBar(
            _vm,
            () => MediaSurfaceText.Range(_vm),
            () => _vm.CurrentPage,
            () => _vm.TotalPages,
            MediaGridViewModel.PageSizeOptions,
            () => _vm.PageSize,
            size => { _vm.PageSize = size; _root.DispatcherQueue.TryEnqueue(() => bringMediaIntoView?.Invoke()); },
            page => { if (page == _vm.CurrentPage) return; _vm.GoToPage(page); _root.DispatcherQueue.TryEnqueue(() => bringMediaIntoView?.Invoke()); });
        _pager = pager;
        pager.ApplyPresentation(_layout.Pager, _layout.Dropdowns?.GetValueOrDefault("pageSize"), false);
        _bag.Add(pager);
        _root.Children.Add(pager.View.Margin(0, 8, 0, 0).At(2));

        _repeater.ItemsSource = _vm.Cards;
        _bag.Add(Observe.Props(
            _vm,
            UpdateState,
            nameof(MediaGridViewModel.State),
            nameof(MediaGridViewModel.RangeText)));
        UpdateState();
        _root.SizeChanged += (_, _) => RefreshLayout();
        _repeater.SizeChanged += (_, _) => RefreshLayout();

    }

    public FrameworkElement View => _root;

    /// <summary>
    /// Re-reads only this Profile's durable Media Layout. The card tree and media ItemsSource remain intact.
    /// </summary>
    public void RefreshLayout()
    {
        var previousBrowse = _browse;
        var previousCollection = _collection;
        var next = ResolveLayout();
        if (next == _layout && previousBrowse == _browse && previousCollection == _collection)
        {
            return;
        }

        HoverVideoCoordinator.Shared.StopAll();
        var dropdownChanged = _layout.Dropdowns != next.Dropdowns;
        var pagerChanged = _layout.Pager != next.Pager || dropdownChanged;
        _layout = next;
        if (dropdownChanged)
        {
            if (_relationDropdown is not null) ThemeRuntime.Current.RefreshRegisteredControl(_relationDropdown);
            if (_orderDropdown is not null) ThemeRuntime.Current.RefreshRegisteredControl(_orderDropdown);
        }
        if (pagerChanged) _pager?.ApplyPresentation(next.Pager, next.Dropdowns?.GetValueOrDefault("pageSize"), false);
        ApplyBrowse();
        foreach (var view in _views)
        {
            view.ApplyLayout(_layout);
        }
    }

    private MediaLayoutDefinition ResolveLayout()
    {
        var plan = _resolve(PresentationSlots.ProfileMediaLayout, _context() with { Surface = "media" }).PlanAs<ProfileMediaLayoutPlan>();
        _browse = plan.Browse;
        _collection = plan.Collection;
        var width = _repeater is { ActualWidth: > 0 } ? _repeater.ActualWidth
            : _root.ActualWidth > 0 ? _root.ActualWidth : plan.Layout.CardWidth;
        if (_collection is not null)
            return plan.Layout with { CardWidth = Math.Min(Math.Max(1, width), plan.Layout.CardWidth) };
        var maxWidth = _browse == "workbench" ? 320 : _browse == "editorial" ? 260 : 220;
        var target = _browse == "workbench" && width >= 620
            ? Math.Min(maxWidth, (width - 44) / 3)
            : plan.Layout.CardWidth;
        return plan.Layout with { CardWidth = Math.Min(Math.Max(1, width), Math.Clamp(target, 120, maxWidth)) };
    }

    private void ApplyBrowse()
    {
        if (_collection is { } authored)
        {
            _repeater.Layout = CreateAuthoredLayout(_layout, authored);
            return;
        }
        _repeater.Layout = _browse switch
        {
            "editorial" => new EditorialGridLayout(_layout.CardWidth, _layout.CardHeight, 14),
            "workbench" => CompactGrid(8),
            _ => CompactGrid(10),
        };
    }

    internal static VirtualizingLayout CreateAuthoredLayout(MediaLayoutDefinition layout, MediaCollectionPlan authored) =>
        authored.Layout == "editorial"
            ? new EditorialGridLayout(layout.CardWidth, layout.CardHeight, authored.ColumnSpacing,
                authored.MaxColumns, authored.RowSpacing, authoredSizing: true, justification: authored.Justification)
            : new UniformGridLayout
            {
                MinItemWidth = layout.CardWidth, MinItemHeight = layout.CardHeight,
                MinColumnSpacing = authored.ColumnSpacing, MinRowSpacing = authored.RowSpacing,
                ItemsStretch = UniformGridLayoutItemsStretch.None, MaximumRowsOrColumns = authored.MaxColumns,
                ItemsJustification = authored.Justification switch
                {
                    "center" => UniformGridLayoutItemsJustification.Center,
                    "end" => UniformGridLayoutItemsJustification.End,
                    _ => UniformGridLayoutItemsJustification.Start,
                },
            };

    private UniformGridLayout CompactGrid(double spacing) => new()
    {
        MinItemWidth = _layout.CardWidth, MinItemHeight = _layout.CardHeight,
        MinColumnSpacing = spacing, MinRowSpacing = spacing,
        ItemsStretch = UniformGridLayoutItemsStretch.None,
        MaximumRowsOrColumns = _browse == "workbench" ? 3 : int.MaxValue,
    };

    private FrameworkElement Toolbar()
    {
        var types = UI.Wrap(4);
        var typeButtons = new Dictionary<MediaTypeFilter, Button>();
        foreach (var value in Enum.GetValues<MediaTypeFilter>())
        {
            var choice = value;
            var button = UI.Button(MediaSurfaceText.TypeFilter(value), () => _vm.TypeFilter = choice, ButtonKind.Ghost);
            typeButtons.Add(value, button);
            types.Children.Add(button);
        }
        _bag.Add(Observe.Props(_vm, () =>
        {
            foreach (var (value, button) in typeButtons)
            {
                DetailLayout.Select(button, _vm.TypeFilter == value);
            }
        }, nameof(MediaGridViewModel.TypeFilter)));

        var relationValues = Enum.GetValues<MediaRelationFilter>();
        var relation = new ComboBox
        {
            ItemsSource = relationValues.Select(MediaSurfaceText.RelationFilter).ToList(),
            SelectedIndex = (int)_vm.RelationFilter,
        };
        var synchronizingRelation = false;
        relation.SelectionChanged += (_, _) =>
        {
            if (!synchronizingRelation && relation.SelectedIndex >= 0)
            {
                _vm.RelationFilter = (MediaRelationFilter)relation.SelectedIndex;
            }
        };
        _bag.Add(Observe.Props(_vm, () =>
        {
            synchronizingRelation = true;
            relation.SelectedIndex = (int)_vm.RelationFilter;
            synchronizingRelation = false;
        }, nameof(MediaGridViewModel.RelationFilter)));

        var sortValues = Enum.GetValues<MediaGridSort>();
        var sort = new ComboBox
        {
            ItemsSource = sortValues.Select(MediaSurfaceText.Sort).ToList(),
            SelectedIndex = (int)_vm.Sort,
        };
        var synchronizingSort = false;
        sort.SelectionChanged += (_, _) =>
        {
            if (!synchronizingSort && sort.SelectedIndex >= 0)
            {
                _vm.Sort = (MediaGridSort)sort.SelectedIndex;
            }
        };
        _bag.Add(Observe.Props(_vm, () =>
        {
            synchronizingSort = true;
            sort.SelectedIndex = (int)_vm.Sort;
            synchronizingSort = false;
        }, nameof(MediaGridViewModel.Sort)));

        var favorites = new ToggleButton
        {
            Content = UI.T("Gallery.Favorites", "Favorites"),
            IsChecked = _vm.IsFavoriteOnly,
        };
        favorites.Click += (_, _) => _vm.IsFavoriteOnly = favorites.IsChecked == true;
        _bag.Add(Observe.Props(
            _vm,
            () => favorites.IsChecked = _vm.IsFavoriteOnly,
            nameof(MediaGridViewModel.IsFavoriteOnly)));
        relation.MinWidth = 120;
        sort.MinWidth = 136;
        _relationDropdown = relation;
        _orderDropdown = sort;
        ThemeRuntime.Current.TrackControlFamily(relation, "input", contrastComboBox: true, dropdown: () => _layout.Dropdowns?.GetValueOrDefault("relation"));
        ThemeRuntime.Current.TrackControlFamily(sort, "input", contrastComboBox: true, dropdown: () => _layout.Dropdowns?.GetValueOrDefault("order"));
        relation.Tip(UI.T("Inspector.Associations", "Associations"));
        sort.Tip(UI.T("Gallery.Sort", "Sort"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(relation, UI.T("Inspector.Associations", "Associations"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sort, UI.T("Gallery.Sort", "Sort"));
        var filters = UI.Wrap(6, relation, sort, favorites, UI.Button(UI.T("Interaction.Slideshow", "Slideshow"), () => _services.Root?.OpenSlideshow(_context().ProfileId, _vm), ButtonKind.Ghost));
        var count = UI.Text(string.Empty, "caption");
        var add = UI.Button(UI.T("Media.Selection.Favorite", "Favorite selected"), () => _services.RunUserAction(
            _vm.SetSelectedFavoritesAsync(true), "MediaGridPanel.FavoriteSelected", UI.T("Profile.FavoriteFailed", "The favorite state could not be saved.")));
        var remove = UI.Button(UI.T("Media.Selection.Unfavorite", "Unfavorite selected"), () => _services.RunUserAction(
            _vm.SetSelectedFavoritesAsync(false), "MediaGridPanel.UnfavoriteSelected", UI.T("Profile.FavoriteFailed", "The favorite state could not be saved.")));
        var compare = UI.Button(UI.T("Interaction.Compare", "Compare"), () =>
        {
            if (_vm.Selection.Count != 2) return;
            var pair = _vm.Cards.Where(card => _vm.Selection.IsSelected(card.MediaId)).Take(2).ToArray();
            if (pair.Length == 2) _services.Root?.CompareMedia(pair[0].MediaId, pair[1].MediaId);
        }, ButtonKind.Ghost);
        var selection = UI.Wrap(6, count, compare, add, remove, UI.Button(UI.T("Common.Clear", "Clear"), _vm.Selection.Clear, ButtonKind.Ghost));
        void UpdateSelection(object? sender, EventArgs args)
        {
            count.Text = UI.F("Media.Selection.Count", "{0} selected", _vm.Selection.Count);
            compare.Visibility = _vm.Selection.Count == 2 ? Visibility.Visible : Visibility.Collapsed;
            add.Visibility = remove.Visibility = _vm.Selection.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            selection.Visibility = _vm.Selection.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = remove.IsEnabled = !_vm.IsBulkFavoriteBusy;
        }
        _bag.Add(Observe.Props(_vm, () => UpdateSelection(null, EventArgs.Empty), nameof(MediaGridViewModel.IsBulkFavoriteBusy)));
        _vm.Selection.Changed += UpdateSelection;
        _bag.Add(() => _vm.Selection.Changed -= UpdateSelection);
        UpdateSelection(null, EventArgs.Empty);
        return UI.V(6, UI.Wrap(8, types, filters), selection).Margin(0, 0, 0, 10);
    }

    private void UpdateState()
    {
        _loading.IsActive = _vm.State == MediaGridState.Loading;
        _loading.Visibility = _loading.IsActive ? Visibility.Visible : Visibility.Collapsed;
        _stateIcon.Visibility = _loading.IsActive ? Visibility.Collapsed : Visibility.Visible;
        _state.Text = _vm.State == MediaGridState.Ready
            ? string.Empty
            : MediaSurfaceText.State(_vm.State);
        _stateHost.Visibility = string.IsNullOrEmpty(_state.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private static string KindOf(object? data) =>
        data is MediaGridCardViewModel card
            ? card.MediaType.ToString()
            : "empty";

    private FrameworkElement Create(string kind, object? data)
    {
        var view = new MediaCardView(
            _layout,
            card => _services.RunUserAction(
                _vm.ToggleFavoriteAsync(card),
                "ProfileSurface.ToggleFavoriteAsync",
                UI.T("Profile.FavoriteFailed", "The favorite state could not be saved.")),
            card => _vm.HandleCardPointerDown(card),
            card => _vm.HandleInspect(card),
            (card, range) => _vm.SelectCard(card, range));
        view.IsTabStop = true;
        var menu = new MenuFlyout();
        void Add(string label, Action<MediaGridCardViewModel> action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => { if (view.DataContext is MediaGridCardViewModel card) action(card); };
            menu.Items.Add(item);
        }
        Add(UI.T("Inspector.Open", "Open with default app"), _vm.HandleCardClick);
        Add(UI.T("Inspector.Title", "Media info"), _vm.HandleInspect);
        Add(UI.T("Interaction.Preview", "Quick preview"), card => _services.Root?.OpenMediaPreview(_context().ProfileId, _vm, card.MediaId));
        Add(UI.T("Interaction.Compare", "Compare"), card => _services.Root?.CompareMedia(card.MediaId));
        view.KeyDown += (_, args) =>
        {
            if (args.Handled || args.Key != Windows.System.VirtualKey.Space || view.DataContext is not MediaGridCardViewModel card || !ReferenceEquals(args.OriginalSource, view)) return;
            _services.Root?.OpenMediaPreview(_context().ProfileId, _vm, card.MediaId);
            args.Handled = true;
        };
        Add(UI.T("Card.Favorite", "Favorite"), card => _services.RunUserAction(
            _vm.ToggleFavoriteAsync(card), "MediaGridPanel.Favorite", UI.T("Profile.FavoriteFailed", "The favorite state could not be saved.")));
        var favorite = (MenuFlyoutItem)menu.Items[^1];
        menu.Opening += (_, _) => favorite.Text = view.DataContext is MediaGridCardViewModel { IsFavorite: true }
            ? UI.T("Media.Favorite.Remove", "Remove from favorites") : UI.T("Media.Favorite.Add", "Mark as favorite");
        Add(UI.T("Media.Selection.Toggle", "Select / deselect"), card => _vm.SelectCard(card, false));
        view.ContextFlyout = menu;
        _views.Add(view);

        return view;
    }

    private void Bind(FrameworkElement element, object? data)
    {
        if (element is not MediaCardView view || data is not MediaGridCardViewModel card)
        {
            return;
        }

        view.ApplyLayout(_layout);
        view.Bind(card);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(view, card.DisplayFileName ?? string.Empty);
    }

    private static void Recycle(FrameworkElement element)
    {
        if (element is MediaCardView view)
        {
            view.Unbind();
        }
    }

    private void Discard(FrameworkElement element)
    {
        if (element is MediaCardView view && _views.Remove(view)) view.Dispose();
    }

    public void Dispose()
    {
        HoverVideoCoordinator.Shared.StopAll();
        // Uno detaches its loaded collection subscription through ItemsSourceView; keep an empty view available.
        _repeater.ItemsSource = Array.Empty<MediaGridCardViewModel>();
        _factory.Clear();
        foreach (var view in _views)
        {
            view.Dispose();
        }
        _views.Clear();
        _bag.Dispose();
    }
}
