using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Presentation;
using Windows.Foundation;

namespace Neuterradise.App.Ui;

internal sealed class AnimationViewport(FrameworkElement owner, Action refresh)
{
    private readonly List<(FrameworkElement Element, long VisibilityToken)> _ancestors = [];

    public void Attach()
    {
        Detach();
        for (DependencyObject? current = owner; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not FrameworkElement element) continue;
            var token = element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => refresh());
            _ancestors.Add((element, token));
            if (!ReferenceEquals(element, owner)) element.SizeChanged += OnSizeChanged;
            if (element is ScrollViewer scroll) scroll.ViewChanged += OnViewChanged;
        }
    }

    public void Detach()
    {
        foreach (var (element, token) in _ancestors)
        {
            element.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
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
                if (element.Clip is RectangleGeometry clip && !Intersect(element, clip.Rect)) return false;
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
