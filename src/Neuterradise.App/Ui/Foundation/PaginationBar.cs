using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Neuterradise.App.Presentation;

namespace Neuterradise.App.Ui;

/// <summary>A shared, surface-centred pager for Gallery and Profile Media.</summary>
public sealed class PaginationBar : IDisposable
{
    private readonly INotifyPropertyChanged _source;
    private readonly Func<string> _range;
    private readonly Func<int> _page;
    private readonly Func<int> _pages;
    private readonly Func<int> _readPageSize;
    private readonly Action<int> _goToPage;
    private readonly StackPanel _navigation = UI.H(4);
    private readonly StackPanel _pageNumbers = UI.H(4);
    private Button _first = null!;
    private Button _previous = null!;
    private Button _next = null!;
    private Button _last = null!;
    private (int Current, int Total, bool Compact)? _navigationState;
    private readonly TextBlock _rangeText = UI.Text(string.Empty, "metadata");
    private readonly ComboBox _pageSize;
    private readonly Border _balancer = new();
    private bool _syncing;
    private bool _compact;
    private bool _overlayStyle;
    private PagerPresentationPlan? _presentation;
    private DropdownPresentationPlan? _dropdown;
    private readonly FrameworkElement _left;
    private double _width;

    public PaginationBar(
        INotifyPropertyChanged source,
        Func<string> range,
        Func<int> page,
        Func<int> pages,
        IReadOnlyList<int> pageSizes,
        Func<int> pageSize,
        Action<int> setPageSize,
        Action<int> goToPage)
    {
        _source = source;
        _range = range;
        _page = page;
        _pages = pages;
        _readPageSize = pageSize;
        _goToPage = goToPage;
        _pageSize = new ComboBox
        {
            ItemsSource = pageSizes,
            SelectedItem = pageSize(),
            Width = 64,
            MinHeight = 28,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_pageSize, UI.T("Pager.PageSize", "Per page"));
        _pageSize.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _pageSize.SelectedItem is int value)
            {
                setPageSize(value);
            }
        };

        var left = UI.Wrap(
            10,
            _rangeText.Align(vertical: VerticalAlignment.Center),
            UI.Text(UI.T("Pager.PageSize", "Per page"), "caption", "textMuted").Align(vertical: VerticalAlignment.Center),
            _pageSize);
        _left = left;
        left.VerticalAlignment = VerticalAlignment.Center;
        _navigation.VerticalAlignment = VerticalAlignment.Center;
        left.SizeChanged += (_, _) =>
        {
            if (_balancer.Visibility == Visibility.Visible) _balancer.Width = left.ActualWidth;
        };
        RebuildNavigationShell();
        View = UI.Grid("auto,auto", "*,auto,*",
            left.At(0, 0),
            _navigation.At(0, 1),
            _balancer.Align(HorizontalAlignment.Right, VerticalAlignment.Center).At(0, 2));
        View.SizeChanged += (_, args) => Layout(args.NewSize.Width);
        _source.PropertyChanged += OnChanged;
        Refresh();
    }

    private void Layout(double width)
    {
        _width = width;
        var left = _left;
        var narrow = width < 800 || _presentation is { } p
            && (p.Alignment != "center" || width < p.CompactWidth() + 2 * Math.Max(150, left.ActualWidth));
        left.At(0, 0, columnSpan: narrow ? 3 : 1);
        _navigation.At(narrow ? 1 : 0, narrow ? 0 : 1, columnSpan: narrow ? 3 : 1);
        left.HorizontalAlignment = narrow ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        _navigation.HorizontalAlignment = _presentation?.Alignment switch
        {
            "left" => HorizontalAlignment.Left,
            "right" => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        _balancer.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        if (!narrow) _balancer.Width = left.ActualWidth;
        var compact = width < (_presentation?.CompactWidth() ?? 450);
        if (_compact != compact)
        {
            _compact = compact;
            Refresh();
        }
    }

    public FrameworkElement View { get; }

    public void ApplyPresentation(PagerPresentationPlan? presentation, DropdownPresentationPlan? dropdown, bool overlay)
    {
        if (_presentation == presentation && _dropdown == dropdown && _overlayStyle == overlay) return;
        var previousDropdown = _dropdown;
        var previousOverlay = _overlayStyle;
        _presentation = presentation;
        _dropdown = dropdown;
        _overlayStyle = overlay;
        if (previousOverlay && previousDropdown is null && (dropdown is not null || !overlay))
            UI.ClearOverlayControl(_pageSize);
        if (previousDropdown is not null)
            ThemeRuntime.Current.RefreshRegisteredControl(_pageSize);
        if (dropdown is not null && previousDropdown is null)
            ThemeRuntime.Current.TrackControlFamily(_pageSize, "input", dropdown: () => _dropdown);
        else if (dropdown is null && (previousDropdown is not null || previousOverlay != overlay))
        {
            if (overlay) UI.StyleOverlayControl(_pageSize);
            else ThemeRuntime.Current.TrackControlFamily(_pageSize, "input");
        }
        _navigation.Spacing = _pageNumbers.Spacing = presentation?.Gap ?? 4;
        RebuildNavigationShell();
        if (_width > 0) Layout(_width);
        Refresh();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs args) => UiDispatch.Run(Refresh);

    private void Refresh()
    {
        _syncing = true;
        try
        {
            var range = _range();
            if (_rangeText.Text != range) _rangeText.Text = range;
            var desiredSize = _readPageSize();
            if (_pageSize.SelectedItem is not int selectedSize || selectedSize != desiredSize)
            {
                _pageSize.SelectedItem = desiredSize;
            }
        }
        finally
        {
            _syncing = false;
        }

        var total = Math.Max(1, _pages());
        var current = Math.Clamp(_page(), 1, total);
        var state = (current, total, _compact);
        if (_navigationState == state) return;
        _navigationState = state;
        _first.IsEnabled = _previous.IsEnabled = current > 1;
        _next.IsEnabled = _last.IsEnabled = current < total;
        _pageNumbers.Children.Clear();

        foreach (var value in (_compact ? new[] { current } : VisiblePages(current, total)))
        {
            if (value == 0)
            {
                var ellipsis = UI.Text("…", "control");
                ellipsis.Width = _presentation?.ButtonSize ?? 28;
                ellipsis.TextAlignment = TextAlignment.Center;
                ellipsis.HorizontalAlignment = HorizontalAlignment.Center;
                ellipsis.VerticalAlignment = VerticalAlignment.Center;
                _pageNumbers.Children.Add(ellipsis);
                continue;
            }

            if (value == current)
            {
                var selectedText = UI.Text(
                    _compact ? UI.F("Customize.MediaPage", "{0} / {1}", current, total)
                        : current.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    "control",
                    _presentation?.SelectedForeground ?? "textOnAccent");
                if (_presentation?.Style?.FontSize is { } fontSize)
                    ThemeRuntime.Current.ApplyType(selectedText, "control", _presentation.SelectedForeground ?? "textOnAccent",
                        Math.Min(fontSize, _presentation.ButtonSize - 6));
                selectedText.TextAlignment = TextAlignment.Center;
                selectedText.HorizontalAlignment = HorizontalAlignment.Center;
                selectedText.VerticalAlignment = VerticalAlignment.Center;
                _pageNumbers.Children.Add(new Border
                {
                    Child = selectedText,
                    MinWidth = _presentation?.ButtonSize ?? 28,
                    Padding = new Thickness(5, 0, 5, 0),
                    Height = _presentation?.ButtonSize ?? 28,
                    CornerRadius = new CornerRadius(_presentation?.Style?.Radius ?? 8),
                    Background = ThemeRuntime.Current.Brush(_presentation?.Style?.SelectedFill ?? (_overlayStyle ? "#FFDB2B8D" : "accent")),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                _pageNumbers.Children.Add(PageButton(
                    value.ToString(System.Globalization.CultureInfo.CurrentCulture),
                    UI.F("Pager.GoTo", "Go to page {0}", value),
                    () => value));
            }
        }
    }

    private void RebuildNavigationShell()
    {
        _navigationState = null;
        _navigation.Children.Clear();
        _first = PageButton("«", UI.T("Pager.First", "First"), () => 1);
        _previous = PageButton("‹", UI.T("Pager.Previous", "Previous"), () => _page() - 1);
        _next = PageButton("›", UI.T("Pager.Next", "Next"), () => _page() + 1);
        _last = PageButton("»", UI.T("Pager.Last", "Last"), _pages);
        _navigation.Children.Add(_first);
        _navigation.Children.Add(_previous);
        _navigation.Children.Add(_pageNumbers);
        _navigation.Children.Add(_next);
        _navigation.Children.Add(_last);
    }

    private Button PageButton(string text, string tooltip, Func<int> page)
    {
        var button = UI.Button(text, () => _goToPage(page()), ButtonKind.Ghost);
        if (_presentation?.Style is { } style)
        {
            ThemeRuntime.Current.SetButtonScope(button, style);
            ThemeRuntime.Current.TrackControlFamily(button, "button", neutral: false, compact: true, kind: ButtonKind.Ghost);
            ThemeRuntime.Current.RefreshButtonContent(button);
        }
        else if (_overlayStyle) UI.StyleOverlayControl(button);
        button.MinWidth = _presentation?.ButtonSize ?? 28;
        button.Height = _presentation?.ButtonSize ?? 28;
        button.MinHeight = _presentation?.ButtonSize ?? 28;
        button.Padding = new Thickness(_presentation?.Style?.HorizontalPadding ?? 4, _presentation?.Style?.VerticalPadding ?? 0,
            _presentation?.Style?.HorizontalPadding ?? 4, _presentation?.Style?.VerticalPadding ?? 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(button, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static IReadOnlyList<int> VisiblePages(int current, int total)
    {
        if (total <= 7)
        {
            return Enumerable.Range(1, total).ToArray();
        }

        var values = new List<int> { 1 };
        var start = Math.Max(2, current - 1);
        var end = Math.Min(total - 1, current + 1);
        if (start > 2) values.Add(0);
        for (var page = start; page <= end; page++) values.Add(page);
        if (end < total - 1) values.Add(0);
        values.Add(total);
        return values;
    }

    public void Dispose() => _source.PropertyChanged -= OnChanged;
}
