using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Gallery;
using Neuterradise.App.Localization;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices;
using Neuterradise.App.SystemServices.Database;
using Neuterradise.App.SystemServices.Database.Reads;
using static Neuterradise.App.SystemServices.Database.Reads.InsightMetric;

namespace Neuterradise.App.Ui;

internal sealed class InsightsSurface : Surface, ITopBarCustomizableSurface
{
    private readonly Grid _root = new();
    private readonly BackdropView _background = new();
    private readonly StackPanel _page = UI.V(20);
    private readonly StackPanel _results = UI.V(16);
    private readonly ScrollViewer _scroll;
    private readonly InsightsReads _reads;
    private readonly PresentationContext _context = new("insights");
    private InsightFilter _filter = new(InsightTab.Overview, Months, 12);
    private InsightResult? _result;
    private CancellationTokenSource? _request;
    private InsightsLayoutPlan _layout = null!;
    private InsightsPodiumPlan _podium = null!;
    private InsightsLeaderboardPlan _board = null!;
    private InsightsChartsPlan _charts = null!;
    private bool _compact;
    private bool _vocabularyLoaded;
    private double _offset;
    private int _period;
    private DateTime _start = DateTime.Today.AddMonths(-1);
    private DateTime _end = DateTime.Today;
    private (string Id, string Name)[] _categories = [];
    private (string Id, string Name)[] _tags = [];

    public InsightsSurface(AppServices services) : base(services)
    {
        _reads = new(services.Catalog);
        _root.Children.Add(_background);
        _root.Children.Add(PresentationEffects.View(PresentationSlots.InsightsEffect, () => _context));
        _scroll = UI.Scroll(_page);
        _root.Children.Add(_scroll);
        _root.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < (_layout?.Breakpoint ?? 840);
            if (_compact == compact) return;
            _compact = compact;
            if (IsActive && _result != null) Render();
        };
    }

    public override FrameworkElement View => _root;
    public bool CanTopBarCustomize => true;
    public string TopBarCustomizeLabel => L("Customize");
    public void OpenTopBarCustomization() => Services.OpenCustomization(CustomizationCategories.Insights, _context);
    private static string L(string key) => SurfaceText.Get("Insights." + key);
    private static string Label(InsightMetric metric) => L(metric.ToString());
    private static string Number(long? n) => n?.ToString("N0") ?? "—";
    private static string FormatValue(long? n, InsightMetric metric)
    {
        if (n is not long value) return "—";
        if (metric is Added or Created or Latest) return DbTime.Parse(value).ToLocalTime().ToString("d");
        if (metric is InsightMetric.Size or CategorySize)
        {
            var size = (double)value;
            var unit = 0;
            while (size >= 1024 && unit < 4) { size /= 1024; unit++; }
            return $"{size:0.##} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[unit]}";
        }
        if (metric == InsightMetric.Duration)
        {
            var span = TimeSpan.FromMilliseconds(value);
            return $"{(long)span.TotalHours:N0}:{span.Minutes:00}:{span.Seconds:00}";
        }
        return metric == Pixels ? $"{value / 1e6:0.###} MP" : Number(value);
    }

    protected override void OnActivated(AppRoute route)
    {
        _background.IsSurfaceActive = true;
        _result = null;
        ApplyPlans();
        Reload(restore: true);
    }

    protected override void OnSuspended()
    {
        if (_result != null) _offset = _scroll.VerticalOffset;
        _vocabularyLoaded = false;
        _categories = [];
        _tags = [];
        _page.Children.Clear();
        _background.IsSurfaceActive = false;
        _request?.Cancel();
        _result = null;
        _results.Children.Clear();
    }

    public override void Dispose()
    {
        _request?.Cancel();
        _background.IsSurfaceActive = false;
        base.Dispose();
    }

    public override void OnPresentationChanged(PresentationChangedEventArgs args) => RefreshPreviewPresentation();
    protected override void RefreshPreviewPresentation(string? slot = null)
    {
        if (!IsActive) return;
        ApplyPlans();
        Header();
        if (_result != null) Render();
    }

    private void ApplyPlans()
    {
        _layout = ResolvePresentation(PresentationSlots.InsightsLayout, _context).PlanAs<InsightsLayoutPlan>();
        _board = ResolvePresentation(PresentationSlots.InsightsLeaderboard, _context).PlanAs<InsightsLeaderboardPlan>();
        _podium = ResolvePresentation(PresentationSlots.InsightsPodium, _context).PlanAs<InsightsPodiumPlan>();
        _charts = ResolvePresentation(PresentationSlots.InsightsCharts, _context).PlanAs<InsightsChartsPlan>();
        _background.Plan = ResolvePresentation(PresentationSlots.InsightsBackdrop, _context).PlanAs<BackdropPlan>();
        _compact = _root.ActualWidth < _layout.Breakpoint;
        _page.MaxWidth = _layout.MaxWidth;
        _page.Margin = new Thickness(_layout.Spacing);
        _page.Spacing = _results.Spacing = _layout.Spacing;
    }

    private void Reload(bool restore = false)
    {
        _request?.Cancel();
        _result = null;
        if (!restore) { _offset = 0; _scroll.ChangeView(null, 0, null, true); }
        Header();
        _results.Children.Clear();
        _results.Children.Add(UI.Text(L("Loading"), "caption"));
        var request = new CancellationTokenSource();
        _request = request;
        Services.RunUserAction(LoadAsync(_filter, request, restore), "Insights.Read", L("Error"));
    }

    private async Task LoadAsync(InsightFilter query, CancellationTokenSource request, bool restore)
    {
        using (request)
        try
        {
            var token = request.Token;
            var refreshOptions = !_vocabularyLoaded && query.Tab is InsightTab.Profiles or InsightTab.Media;
            var data = await Task.Run(async () =>
            {
                var categories = refreshOptions ? (await Services.Catalog.SettingsReads.GetAllCategoriesAsync(token).ConfigureAwait(false))
                    .Select(c => (c.CategoryId, c.Name)).ToArray() : null;
                var tags = refreshOptions ? (await Services.Catalog.SettingsReads.GetAllTagsAsync(token).ConfigureAwait(false))
                    .Select(t => (t.TagId, t.Name)).ToArray() : null;
                var effective = categories != null && tags != null
                    ? query.ReconcileVocabulary(categories, tags) : query;
                return (categories, tags, effective, result: await _reads.ReadAsync(effective, token).ConfigureAwait(false));
            }, token).ConfigureAwait(true);
            if (request != _request || token.IsCancellationRequested || !IsActive) return;
            if (data.categories != null && data.tags != null)
            {
                _vocabularyLoaded = true;
                _filter = data.effective;
                _categories = data.categories;
                _tags = data.tags;
                Header();
            }
            _result = data.result;
            Render();
            if (restore && _offset > 0) _scroll.DispatcherQueue.TryEnqueue(() =>
            {
                if (IsActive && _result == data.result) _scroll.ChangeView(null, _offset, null, true);
            });
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch
        {
            if (request == _request && IsActive)
            {
                _results.Children.Clear();
                _results.Children.Add(UI.Button(UI.T("Common.Retry", "Retry"), () => Reload()));
            }
            throw;
        }
        finally { if (_request == request) _request = null; }
    }

    private static InsightMetric[] Metrics(InsightTab tab) => tab switch
    {
        InsightTab.Profiles => [Count, Images, Videos, Models, Favorites, Rating, InsightMetric.Size, InsightMetric.Duration, Tags, Connections, Shared, Created, Latest],
        InsightTab.Media => [InsightMetric.Size, Pixels, Width, Height, InsightMetric.Duration, Added, Associations, Meshes, Materials, Components],
        InsightTab.Taxonomy => [Tags, Categories, CategoryMedia, CategorySize, Pairs, Unused, SingleUse, Untagged, Uncategorized],
        _ => [Months, Days, Years]
    };

    private void Header()
    {
        _page.Children.Clear();
        _page.Children.Add(Title(UI.T("Nav.Insights", "Insights"), 34));
        var tabs = UI.Wrap(8);
        foreach (var tab in Enum.GetValues<InsightTab>())
            tabs.Children.Add(UI.Chip(L(tab.ToString()), _filter.Tab == tab, () =>
            {
                if (tab == _filter.Tab) return;
                _period = 0;
                _filter = new(tab, Metrics(tab)[0], tab == InsightTab.Overview ? 12 : 25);
                Reload();
            }));
        _page.Children.Add(tabs);
        if (_filter.Tab != InsightTab.Overview) _page.Children.Add(Filters());
        _page.Children.Add(_results);
    }

    private static bool SupportsType(InsightMetric metric, string? type) => type is null || metric switch
    {
        Meshes or Materials or Components => type == "MODEL",
        InsightMetric.Duration => type == "VIDEO",
        Pixels or Width or Height => type != "MODEL",
        _ => true
    };

    private FrameworkElement Filters()
    {
        var panel = UI.Wrap(8);
        void Choose(string name, string[] labels, int selected, Action<int> set)
        {
            var box = new ComboBox { Header = L(name), ItemsSource = labels, SelectedIndex = Math.Max(0, selected), MaxWidth = 260, MinWidth = 100 };
            box.SelectionChanged += (_, _) =>
            {
                if (!box.IsLoaded || box.SelectedIndex < 0 || box.SelectedIndex == selected) return;
                set(box.SelectedIndex);
                Reload();
            };
            panel.Children.Add(box);
        }
        var metrics = Metrics(_filter.Tab);
        if (_filter.Tab == InsightTab.Media)
            metrics = metrics.Where(metric => SupportsType(metric, _filter.Type)).ToArray();
        Choose("Rank", metrics.Select(Label).ToArray(), Array.IndexOf(metrics, _filter.Metric),
            i => _filter = _filter with { Metric = metrics[i], Ascending = metrics[i] == Created });
        if (_filter.Tab == InsightTab.Media)
        {
            string?[] types = [null, "IMAGE", "VIDEO", "MODEL"];
            Choose("Media", [L("All"), Label(Images), Label(Videos), Label(Models)], Array.IndexOf(types, _filter.Type),
                i => _filter = _filter with { Type = types[i],
                    Metric = SupportsType(_filter.Metric, types[i]) ? _filter.Metric : InsightMetric.Size });
        }
        if (_filter.Tab is InsightTab.Profiles or InsightTab.Media)
        {
            void Vocabulary(string label, (string Id, string Name)[] values, string? current, Action<string?> apply)
            {
                if (values.Length != 0)
                    Choose(label, [L("All"), ..values.Select(v => v.Name)], Array.FindIndex(values,v => v.Id == current)+1,
                        i => apply(i == 0 ? null : values[i-1].Id));
            }
            Vocabulary("Categories", _categories, _filter.Category, id => _filter = _filter with { Category = id });
            Vocabulary("Tags", _tags, _filter.Tag, id => _filter = _filter with { Tag = id });
            var favorite = new CheckBox { Content = L(_filter.Tab == InsightTab.Media ? "Favorites" : "FavoriteProfiles"), IsChecked = _filter.Favorites };
            favorite.Click += (_, _) => { _filter = _filter with { Favorites = favorite.IsChecked == true }; Reload(); };
            panel.Children.Add(favorite);
        }
        if (_filter.Tab != InsightTab.Taxonomy)
        {
            Choose(_filter.Tab == InsightTab.Profiles ? "Created" : "Period",
                [L("All"), L("ThisMonth"), L("ThisYear"), L("Custom")], _period, i =>
                {
                    _period = i;
                    var today = DateTime.Today;
                    var from = i == 3 ? _start : new DateTime(today.Year, i == 1 ? today.Month : 1, 1);
                    SetDates(i == 0 ? null : from, i == 0 ? null : i == 3 ? _end : today);
                });
            if (_period == 3)
            {
                var start = new CalendarDatePicker { Date = _start, Header = L("From"), MaxDate = _end };
                var end = new CalendarDatePicker { Date = _end, Header = L("Until"), MinDate = _start };
                void ApplyDates()
                {
                    if (start.Date is not { } a || end.Date is not { } b || a.Date > b.Date) return;
                    SetDates(_start = a.Date, _end = b.Date);
                    Reload();
                }
                start.DateChanged += (_, _) => ApplyDates();
                end.DateChanged += (_, _) => ApplyDates();
                panel.Children.Add(start);
                panel.Children.Add(end);
            }
        }
        int[] limits = [10,25,50,100];
        Choose("Top", limits.Select(x => x.ToString()).ToArray(), Array.IndexOf(limits, _filter.Limit),
            i => _filter = _filter with { Limit = limits[i] });
        panel.Children.Add(UI.Button(_filter.Ascending ? "↑ " + L("Ascending") : "↓ " + L("Descending"), () =>
        {
            _filter = _filter with { Ascending = !_filter.Ascending };
            Reload();
        }, ButtonKind.Ghost));
        return panel;
    }

    private void SetDates(DateTime? first, DateTime? last) => _filter = _filter with
    {
        From = first.HasValue ? new DateTimeOffset(first.Value.Date).ToUnixTimeMilliseconds() : null,
        Until = last.HasValue ? new DateTimeOffset(last.Value.Date.AddDays(1)).ToUnixTimeMilliseconds() : null
    };

    private static TextBlock Title(string text, double size)
    {
        var block = UI.Text(text, "section-title", maxLines: 1);
        block.FontSize = size;
        return block;
    }

    private void Render()
    {
        if (_result is not { } data) return;
        _results.Children.Clear();
        if (_filter.Tab == InsightTab.Overview) Overview(data);
        else if (_filter.Tab == InsightTab.Timeline) History(data);
        else if (data.Rows.Count > 0) Ranking(data);
        if (_results.Children.Count == 0) _results.Children.Add(UI.Text(L("Empty"), "body-muted"));
    }

    private void Overview(InsightResult data)
    {
        var t = data.Totals;
        var cells = UI.Wrap(12);
        void Stat(string label, string value)
        {
            var card = UI.V(4, UI.Text(label, "caption", "textSecondary"), Title(value, 23));
            card.MinWidth = _layout.StatWidth;
            cells.Children.Add(_layout.Tiles ? UI.Surface(card, Material.Grounded, 12, 12) : card);
        }
        Stat(L("Profiles"), Number(t.Profiles));
        Stat(Label(Images), Number(t.Images));
        Stat(Label(Videos), Number(t.Videos));
        Stat(Label(Models), Number(t.Models));
        Stat(Label(InsightMetric.Size), FormatValue(t.Bytes, InsightMetric.Size));
        Stat(Label(InsightMetric.Duration), FormatValue(t.Duration, InsightMetric.Duration));
        Stat(Label(Favorites), Number(t.Favorites));
        Stat(L("FavoriteProfiles"), Number(t.FavoriteProfiles));
        Stat(Label(Tags), Number(t.Tags));
        _results.Children.Add(UI.Surface(cells, Material.Raised, 18, 22));
        var records = UI.Wrap(12);
        foreach (var (metric, row) in data.Records)
        {
            var content = UI.V(8, UI.Text(Label(metric), "caption", "textSecondary"), Portrait(row, 84),
                UI.Text(row.Name, "body-strong", maxLines: 1), Title(FormatValue(row.Value,metric), 18));
            content.Width = _layout.RecordWidth;
            records.Children.Add(Link(row, metric, content));
        }
        void ShowRecords()
        {
            if (records.Children.Count == 0) return;
            _results.Children.Add(Title(L("Records"), 22));
            _results.Children.Add(records);
        }
        if (_layout.RecordsFirst) ShowRecords();
        if (t.Images + t.Videos + t.Models > 0)
        {
            var ring = new InsightsChart([t.Images,t.Videos,t.Models], _charts, true) { Width = _charts.Diameter, Height = _charts.Diameter };
            var legend = UI.V(8, UI.Text(L("Media"), "section-title"),
                UI.Text($"{Label(Images)}   {Number(t.Images)}"), UI.Text($"{Label(Videos)}   {Number(t.Videos)}"),
                UI.Text($"{Label(Models)}   {Number(t.Models)}"));
            var distribution = UI.Surface(UI.Wrap(16, ring, legend), Material.Grounded, 16, 16);
            if (data.Periods.Count > 0)
            {
                var graph = Trend(data.Periods);
                _results.Children.Add(_compact || _layout.Stacked ? UI.V(12, graph, distribution)
                    : UI.Grid("auto","3*,12,2*", graph.At(0,0), distribution.At(0,2)));
            }
            else _results.Children.Add(distribution);
        }
        if (!_layout.RecordsFirst) ShowRecords();
    }

    private FrameworkElement Trend(IReadOnlyList<InsightPeriod> periods)
    {
        var series = periods.OrderBy(p => p.Label, StringComparer.Ordinal).ToArray();
        var graph = new InsightsChart(series.Select(p => p.Count).ToArray(), _charts, false) { Height = _charts.Height };
        var caption = $"{series[0].Label}   —   {series[^1].Label}     ·     {Number(series.Sum(p => p.Count))}";
        return UI.Surface(UI.V(8, UI.Text(L("Growth"), "section-title"), graph, UI.Text(caption, "caption")), Material.Grounded, 16, 16);
    }

    private void History(InsightResult data)
    {
        if (data.Periods.Count == 0) return;
        _results.Children.Add(UI.WrappedText(L("Coverage"), "caption", "textSecondary"));
        _results.Children.Add(Trend(data.Periods));
        foreach (var period in data.Periods)
        {
            var details = $"{L("Profiles")}  {Number(period.Profiles)}    ·    {Label(Images)}  {Number(period.Images)}    ·    {Label(Videos)}  {Number(period.Videos)}    ·    {Label(Models)}  {Number(period.Models)}";
            var storage = $"{Label(InsightMetric.Size)}  {FormatValue(period.Bytes, InsightMetric.Size)}    ·    {L("Cumulative")}  {FormatValue(period.CumulativeBytes, InsightMetric.Size)}";
            _results.Children.Add(UI.Surface(UI.V(5, Title(period.Label + "    /    " + Number(period.Count),18),
                UI.WrappedText(details,"body"), UI.WrappedText(storage,"caption","textSecondary")), Material.Grounded, 12, 14));
        }
    }

    private FrameworkElement Portrait(InsightRow row, double size) => row.Artwork is { } path
        ? new SkImageView { Source = ImageRef.FromPath(path, (int)(size * 2)), Width = size, Height = size, CornerRadiusValue = size * .16 }
        : new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * .16),
            Background = ThemeRuntime.Current.Brush("surface2"), Child = Title(row.Name.Length == 0 ? "·" :
                System.Globalization.StringInfo.GetNextTextElement(row.Name), Math.Min(32,size*.45))
                .Align(HorizontalAlignment.Center, VerticalAlignment.Center) };

    private Button Link(InsightRow row, InsightMetric metric, FrameworkElement child)
    {
        var button = UI.Button(row.Name, () => Open(row,metric), ButtonKind.Ghost);
        button.Content = child;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button.Tip(row.Name);
    }

    private void Ranking(InsightResult data)
    {
        var metric = _filter.Metric;
        var rows = data.Rows;
        var people = _filter.Tab is InsightTab.Profiles or InsightTab.Media;
        if (metric == Pairs) _results.Children.Add(UI.WrappedText(L("PairsHint"),"caption"));
        var showShare = metric is Tags or Categories or Pairs or SingleUse && _filter.Tab == InsightTab.Taxonomy;
        if (showShare && data.Totals.Profiles > 0)
            _results.Children.Add(UI.Text($"{L("Profiles")}   ·   {Number(data.Totals.Profiles)} = {1d:P0}", "caption"));
        var start = 0;
        if (people && _podium.Style != "list" && !_compact && rows.Count >= 3)
        {
            var elevated = _podium.Style == "podium";
            var stage = UI.Grid("auto", "*,*,*");
            foreach (var i in new[] { 0, 1, 2 })
            {
                var row = rows[i];
                var leader = elevated && i == 0;
                var badge = Title((i+1).ToString("00"), leader ? 30 : 23);
                var metal = i == 0 ? _podium.Gold : i == 1 ? _podium.Silver : _podium.Bronze;
                var ink = UI.Solid(ThemeRuntime.Current.Tokens.Resolve(metal));
                var tile = UI.V(8, badge, Portrait(row, _podium.PortraitSize * (leader ? _podium.LeaderScale : 1)),
                    UI.Text(row.Name,"body-strong",maxLines:1), Title(FormatValue(row.Value,metric), leader ? 23 : 19));
                foreach (var child in tile.Children.OfType<FrameworkElement>()) child.HorizontalAlignment = HorizontalAlignment.Center;
                var frame = UI.Surface(tile, Material.Raised, _podium.FrameRadius, 16);
                if (elevated)
                    frame.Padding = new Thickness(16, 16, 16, 16 + (2 - i) * 18);
                frame.BorderBrush = ink;
                frame.BorderThickness = new Thickness(1,3,1,1);
                var button = Link(row,metric,frame);
                button.VerticalAlignment = VerticalAlignment.Bottom;
                stage.Children.Add(button.At(0, elevated && i < 2 ? 1-i : i));
            }
            if (_podium.Stage is { } art)
            {
                var backdrop = new SkImageView { Source = ImageRef.FromPath(art, 1024), IsHitTestVisible = false };
                _results.Children.Add(UI.Grid("auto", "*", backdrop, stage));
            }
            else _results.Children.Add(stage);
            start = 3;
        }

        var max = rows.Max(r => r.Value);
        var list = UI.V(3);
        for (var i = start; i < rows.Count; i++)
        {
            var row = rows[i];
            var value = FormatValue(row.Value,metric);
            if (showShare && data.Totals.Profiles > 0) value += $"   ·   {(double)row.Value/data.Totals.Profiles:P1}";
            if (metric is Untagged or Uncategorized) value = "›";
            var label = UI.Grid("auto", "*,auto",
                UI.Text(row.Name, "body-strong", maxLines: 1).At(0, 0),
                UI.Text(value, "control").Margin(14, 0, 0, 0).At(0, 1));
            var details = UI.V(5, label);
            if (_board.Bars && max > 0 && metric is not (Created or Added or Latest or Untagged or Uncategorized))
            {
                // The value label must not reduce the width used to compare different rows.
                var fraction = Math.Clamp((double)row.Value / max, 0, 1);
                var bar = new Grid { Height = _board.BarHeight, HorizontalAlignment = HorizontalAlignment.Stretch };
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fraction, GridUnitType.Star) });
                var track = new Border { Background = ThemeRuntime.Current.Brush("textPrimary"), Opacity = .20 };
                Grid.SetColumnSpan(track, 2);
                bar.Children.Add(track);
                if (fraction > 0)
                    bar.Children.Add(new Border { Background = UI.Solid(ThemeRuntime.Current.Tokens.Resolve(_charts.Accent)) });
                details.Children.Add(bar);
            }
            var line = UI.Grid("auto", "44,auto,*", UI.Text((i+1).ToString("00"), "caption").At(0,0),
                people ? Portrait(row, _board.ThumbnailSize).Margin(0,0,14,0).At(0,1) : null,
                details.Align(vertical: VerticalAlignment.Center).At(0,2));
            if (_board.Stripes && i % 2 == 1) line.Background = ThemeRuntime.Current.Brush("surface2");
            if (metric == Pairs) list.Children.Add(line.Margin(12,8,12,8));
            else list.Children.Add(Link(row, metric, line));
        }
        if (list.Children.Count > 0) _results.Children.Add(UI.Surface(list,Material.Grounded,16,10));
    }

    private void Open(InsightRow row, InsightMetric metric)
    {
        if (row.Owner is not null)
            Services.Navigation.Navigate(new ProfileRoute(DbGuid.Parse(row.Owner), InspectMediaId: DbGuid.Parse(row.Id)));
        else if (_filter.Tab == InsightTab.Taxonomy && metric is not (Untagged or Uncategorized) ||
                 _filter.Tab == InsightTab.Overview && metric == Tags)
        {
            var category = metric is Categories or CategoryMedia or CategorySize;
            Services.Navigation.Navigate(new GalleryRoute(new GalleryOriginState(null, category ? row.Id : null,
                category ? null : row.Id, false, null, null, false, false, false, null, null, false,
                GalleryProfileKindFilter.All, GallerySortOrder.DisplayNameAsc, 1, GalleryPageSizes.Default)));
        }
        else Services.Navigation.Navigate(new ProfileRoute(DbGuid.Parse(row.Id)));
    }
}
