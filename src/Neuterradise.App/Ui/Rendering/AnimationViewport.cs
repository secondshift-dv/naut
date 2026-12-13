using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Presentation;
using Windows.Foundation;

namespace Neuterradise.App.Ui;

internal sealed class AnimationViewport(FrameworkElement owner, Action refresh)
{
    private sealed class Ancestor(FrameworkElement element)
    {
        public FrameworkElement Element { get; } = element;
        public long VisibilityToken, ClipToken, RectToken;
        public RectangleGeometry? Geometry;
    }

    private readonly List<Ancestor> _ancestors = [];
    private int _generation;
    private bool _clipRefreshQueued;

    private void QueueClipRefresh()
    {
        if (_clipRefreshQueued) return;
        var generation = _generation;
        _clipRefreshQueued = true;
        // Clip setters can run during arrange and initialize Rect after assigning Clip.
        if (owner.DispatcherQueue?.TryEnqueue(() =>
            {
                if (generation != _generation) return;
                _clipRefreshQueued = false;
                if (owner.IsLoaded) refresh();
            }) != true)
            _clipRefreshQueued = false;
    }

    private void TrackGeometry(Ancestor ancestor)
    {
        if (ancestor.Geometry is { } old)
            old.UnregisterPropertyChangedCallback(RectangleGeometry.RectProperty, ancestor.RectToken);
        ancestor.Geometry = ancestor.Element.Clip as RectangleGeometry;
        if (ancestor.Geometry is { } geometry)
            ancestor.RectToken = geometry.RegisterPropertyChangedCallback(RectangleGeometry.RectProperty, (_, _) => QueueClipRefresh());
    }

    public void Attach()
    {
        Detach();
        for (DependencyObject? current = owner; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not FrameworkElement element) continue;
            var ancestor = new Ancestor(element);
            ancestor.VisibilityToken = element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => refresh());
            ancestor.ClipToken = element.RegisterPropertyChangedCallback(UIElement.ClipProperty, (_, _) =>
            {
                TrackGeometry(ancestor);
                QueueClipRefresh();
            });
            TrackGeometry(ancestor);
            _ancestors.Add(ancestor);
            if (!ReferenceEquals(element, owner)) element.SizeChanged += OnSizeChanged;
            if (element is ScrollViewer scroll) scroll.ViewChanged += OnViewChanged;
        }
    }

    public void Detach()
    {
        _generation++;
        _clipRefreshQueued = false;
        foreach (var ancestor in _ancestors)
        {
            var element = ancestor.Element;
            element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, ancestor.VisibilityToken);
            element.UnregisterPropertyChangedCallback(UIElement.ClipProperty, ancestor.ClipToken);
            if (ancestor.Geometry is { } geometry)
                geometry.UnregisterPropertyChangedCallback(RectangleGeometry.RectProperty, ancestor.RectToken);
            if (!ReferenceEquals(element, owner)) element.SizeChanged -= OnSizeChanged;
            if (element is ScrollViewer scroll) scroll.ViewChanged -= OnViewChanged;
        }
        _ancestors.Clear();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args) => refresh();
    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args) => refresh();

    public bool IsVisible()
    {
        if (!owner.IsLoaded || owner.ActualWidth <= 0 || owner.ActualHeight <= 0 || !PresentationEffects.IsTreeActive(owner))
            return false;
        var visible = new AnimationBounds(0, 0, owner.ActualWidth, owner.ActualHeight);
        try
        {
            for (DependencyObject? current = owner; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is not FrameworkElement element) continue;
                if (element.Visibility != Visibility.Visible || element.Opacity <= 0) return false;
                if (element is ScrollViewer || ReferenceEquals(element, owner.XamlRoot?.Content))
                    if (!Intersect(element, new Rect(0, 0, element.ActualWidth, element.ActualHeight))) return false;
                if (element.Clip is RectangleGeometry clip)
                {
                    if (element is ArtworkCompositionView.MaskSourceHost source && source.OutputFor(clip) is { } output)
                    {
                        // The source suppression clip is not the visible composition's boundary.
                        if (!output.IsLoaded || !Intersect(output, new Rect(0, 0, output.ActualWidth, output.ActualHeight))) return false;
                    }
                    else if (!Intersect(element, clip.Rect)) return false;
                }
            }
            return visible.HasArea;
        }
        catch (InvalidOperationException) { return false; }

        bool Intersect(FrameworkElement element, Rect clip)
        {
            var bounds = ReferenceEquals(element, owner) ? clip : element.TransformToVisual(owner).TransformBounds(clip);
            visible = visible.Intersect(new AnimationBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            return visible.HasArea;
        }
    }
}
