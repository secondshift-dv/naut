using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Neuterradise.App.Media;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices;
using Windows.System;

namespace Neuterradise.App.Ui;

internal sealed class MediaViewer : IDisposable
{
    private readonly AppServices _services;
    private readonly MediaResourceAuthority _resources;
    private readonly List<Guid> _original;
    private readonly List<Guid> _ids;
    private readonly bool _slideshow;
    private readonly MediaOriginState? _origin;
    private readonly MediaGridProvider _provider;
    private (Guid? PreviousMediaId, Guid? NextMediaId) _adjacent;
    private readonly Button _previous;
    private readonly Button _next;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Grid _view = UI.Grid("*", "*");
    private readonly Grid _stage = new();
    private readonly Grid _chrome = UI.Grid("auto,*,auto", "*");
    private readonly TextBlock _title = UI.WrappedText(string.Empty, "control");
    private readonly TextBlock _status = UI.WrappedText(string.Empty, "body");
    private readonly Button _play;
    private readonly Button _favorite;
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly ComboBox _interval;
    private readonly ComboBox _transition;
    private readonly ToggleSwitch _shuffle;
    private readonly ToggleSwitch _loop;
    private readonly ToggleSwitch _fill;
    private readonly ToggleSwitch _skipModels;
    private SkVideoView? _video;
    private FrameworkElement? _visual;
    private Storyboard? _animation;
    private ViewerMedia? _current;
    private CancellationTokenSource? _load;
    private bool _playing;
    private bool _disposed;
    private bool _loading;
    private bool _favoriteBusy;
    private bool _finishedVideo;
    private int _index;
    private int _generation;
    private int _unavailable;

    public FrameworkElement View => _view;

    public MediaViewer(AppServices services, List<Guid> ids, int initial, bool slideshow, Action close, MediaOriginState? origin = null)
    {
        _services = services;
        _resources = new MediaResourceAuthority(services.Catalog);
        _provider = new MediaGridProvider(services.Catalog);
        _origin = origin;
        _original = [.. ids];
        _ids = [.. ids];
        _index = initial;
        _slideshow = slideshow;
        _playing = slideshow;
        _close = close;
        _view.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        _view.RequestedTheme = ElementTheme.Dark;
        _view.IsTabStop = true;
        _view.Children.Add(_stage);
        _status.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _stage.Children.Add(_status);
        _play = UI.Button(UI.T("Interaction.PlayPause", "Play / pause"), TogglePlayback);
        _favorite = UI.Button(UI.T("Gallery.Favorites", "Favorites"), () => Run(FavoriteAsync(), "Viewer.Favorite"));
        _interval = new ComboBox { Header = UI.T("Interaction.Interval", "Seconds"), ItemsSource = new[] { 3, 5, 10, 30 }, SelectedIndex = 1 };
        _transition = new ComboBox { Header = UI.T("Interaction.Transition", "Transition"), ItemsSource = new[] {
            UI.T("Interaction.None", "None"), UI.T("Interaction.Fade", "Fade"), UI.T("Interaction.Crossfade", "Crossfade") }, SelectedIndex = 1 };
        _shuffle = new ToggleSwitch { Header = UI.T("Interaction.Shuffle", "Shuffle") };
        _loop = new ToggleSwitch { Header = UI.T("Interaction.Loop", "Loop") };
        _fill = new ToggleSwitch { Header = UI.T("Interaction.Fill", "Fill") };
        _skipModels = new ToggleSwitch { Header = UI.T("Interaction.SkipModels", "Skip 3D models") };
        _interval.SelectionChanged += (_, _) => ResetTimer();
        _shuffle.Toggled += (_, _) =>
        {
            var id = _ids[_index];
            _ids.Clear();
            _ids.AddRange(_original);
            if (_shuffle.IsOn)
            {
                _ids.Remove(id);
                for (var i = _ids.Count - 1; i > 0; i--)
                {
                    var j = Random.Shared.Next(i + 1);
                    (_ids[i], _ids[j]) = (_ids[j], _ids[i]);
                }
                _ids.Insert(0, id);
            }
            _index = _ids.IndexOf(id);
            UpdateControls();
        };
        _loop.Toggled += (_, _) => UpdateControls();
        _fill.Toggled += (_, _) => ApplyFit();
        _skipModels.Toggled += (_, _) => { if (_loading || _current is null || _current.Type == MediaType.Model) Load(); };
        _timer.Tick += (_, _) => { _timer.Stop(); Advance(1, automatic: true); };
        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            if (_slideshow && _playing && _interval.IsDropDownOpen == false && _transition.IsDropDownOpen == false)
            {
                _view.Focus(FocusState.Programmatic);
                _chrome.Visibility = Visibility.Collapsed;
            }
        };
        var top = UI.Grid("auto", "*,auto", _title.At(0, 0), UI.Button(UI.T("Common.Close", "Close"), close).At(0, 1));
        var previousLabel = UI.T("Interaction.Previous", "Previous");
        var nextLabel = UI.T("Interaction.Next", "Next");
        _previous = UI.Button(slideshow ? "←" : previousLabel, () => Advance(-1)).Tip($"{previousLabel} (←)");
        _next = UI.Button(slideshow ? "→" : nextLabel, () => Advance(1)).Tip($"{nextLabel} (→)");
        var buttons = slideshow
            ? UI.Wrap(6, _play, _favorite, _fill)
            : UI.Wrap(6, _previous, _play, _next, _favorite, _fill);
        if (slideshow)
        {
            void PlaceArrow(Button button, HorizontalAlignment side)
            {
                button.MinWidth = 44;
                button.MinHeight = 44;
                button.Margin = new Thickness(8);
                button.HorizontalAlignment = side;
                button.VerticalAlignment = VerticalAlignment.Center;
                _chrome.Children.Add(button.At(1));
            }
            PlaceArrow(_previous, HorizontalAlignment.Left);
            PlaceArrow(_next, HorizontalAlignment.Right);
            buttons.Children.Add(_interval);
            buttons.Children.Add(_shuffle);
            buttons.Children.Add(_loop);
            buttons.Children.Add(_transition);
            buttons.Children.Add(_skipModels);
        }
        _chrome.Children.Add(UI.Surface(top, Material.Deep, 8, 8).Margin(8, 8, 8, 0).At(0));
        _chrome.Children.Add(UI.Surface(buttons, Material.Deep, 8, 8).Margin(8, 0, 8, 8).At(2));
        _chrome.Background = null;
        _view.Children.Add(_chrome);
        _view.PointerMoved += (_, _) => RevealControls();
        _view.PointerPressed += (_, _) => RevealControls();
        _view.KeyDown += OnKeyDown;
        _view.Unloaded += (_, _) => Dispose();
    }

    public void Start()
    {
        _view.Focus(FocusState.Programmatic);
        Load();
    }

    private void RevealControls()
    {
        _chrome.Visibility = Visibility.Visible;
        _hide.Stop();
        if (_slideshow && _playing) _hide.Start();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.OriginalSource is ComboBox or ToggleSwitch or TextBox) return;
        RevealControls();
        if (args.Key == VirtualKey.Space && args.OriginalSource is not Button) { TogglePlayback(); args.Handled = true; }
        else if (args.Key == VirtualKey.Left) { Advance(-1); args.Handled = true; }
        else if (args.Key == VirtualKey.Right) { Advance(1); args.Handled = true; }
        else if (args.Key == VirtualKey.Escape) { _close(); args.Handled = true; }
    }

    private void Run(Task operation, string context) => _services.RunUserAction(operation, context,
        UI.T("Inspector.PreviewUnavailable", "Preview unavailable"));

    private void Advance(int delta, bool automatic = false)
    {
        if (_disposed || _loading) return;
        if (automatic && (!_slideshow || !_playing)) return;
        if (_origin is not null)
        {
            if (_favoriteBusy) return;
            var adjacent = delta < 0 ? _adjacent.PreviousMediaId : _adjacent.NextMediaId;
            if (adjacent is not { } id) return;
            _ids[0] = id;
            Load();
            return;
        }
        var next = _index + delta;
        if (next < 0 || next >= _ids.Count)
        {
            if (!_loop.IsOn)
            {
                if (automatic) { _playing = false; _timer.Stop(); RevealControls(); UpdateControls(); }
                return;
            }
            next = (next + _ids.Count) % _ids.Count;
        }
        _index = next;
        Load(delta);
    }

    private void Load(int direction = 1)
    {
        _load?.Cancel();
        _adjacent = default;
        StopPlayback();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _load = cancellation;
        Run(LoadAsync(++_generation, cancellation, direction), "Viewer.Load");
    }

    private async Task LoadAsync(int generation, CancellationTokenSource cancellation, int direction)
    {
        using (cancellation)
        {
            try
            {
                _loading = true;
                _current = null;
                _status.Text = UI.T("Interaction.Loading", "Loading media...");
                _status.Visibility = Visibility.Visible;
                UpdateControls();
                ViewerMedia? media = null;
                var skipped = false;
                for (var examined = 0; examined < _ids.Count; examined++)
                {
                    media = await _resources.ResolveViewerMediaAsync(_ids[_index], cancellation.Token);
                    if (_disposed || generation != _generation || cancellation.IsCancellationRequested) return;
                    if (media?.Type != MediaType.Model || !_skipModels.IsOn) { skipped = false; break; }
                    skipped = true;
                    media = null;
                    var next = _index + direction;
                    if (next < 0 || next >= _ids.Count)
                    {
                        if (!_loop.IsOn) break;
                        next = (next + _ids.Count) % _ids.Count;
                    }
                    if (examined + 1 < _ids.Count) _index = next;
                }
                _current = media;
                UpdateTitle();
                if (media is null ||
                    media.Thumbnail is null && (media.Type != MediaType.Video || media.Original is null))
                {
                    RemoveVisual();
                    _status.Text = skipped ? UI.T("Interaction.NoMedia", "No matching media.") : UI.T("Inspector.PreviewUnavailable", "Preview unavailable");
                    if (skipped || _slideshow && _playing && ++_unavailable >= _ids.Count)
                    {
                        _playing = false;
                        RevealControls();
                    }
                    if (_origin is not null) await UpdateAdjacencyAsync(generation, cancellation.Token);
                    return;
                }
                _unavailable = 0;
                _finishedVideo = false;
                _status.Visibility = Visibility.Collapsed;
                if (media.Type == MediaType.Video && media.Original is { } path)
                {
                    var poster = new SkImageView { Source = ImageRef.FromPath(media.Thumbnail, 1600), Transform = Transform };
                    var video = new SkVideoView { Purpose = VideoPurpose.Playback };
                    _video = video;
                    video.SetPresentation(Transform);
                    var composite = new Grid();
                    composite.Children.Add(poster);
                    composite.Children.Add(video);
                    video.FrameReady += () => poster.Visibility = Visibility.Collapsed;
                    video.Ended += () =>
                    {
                        if (_disposed || generation != _generation) return;
                        _finishedVideo = true;
                        if (_slideshow && _playing) Advance(1, automatic: true);
                        else { _playing = false; RevealControls(); UpdateControls(); }
                    };
                    video.Failed += () =>
                    {
                        if (_disposed || generation != _generation) return;
                        _status.Text = UI.T("Inspector.PreviewUnavailable", "Preview unavailable");
                        _status.Visibility = Visibility.Visible;
                        _finishedVideo = true;
                        _playing = false;
                        RevealControls();
                        UpdateControls();
                    };
                    Present(composite);
                    if (!_slideshow) _playing = true;
                    video.PlayOriginal(path, media.HasAudio, paused: !_playing && _slideshow);
                }
                else
                {
                    Present(new SkImageView { Source = ImageRef.FromPath(media.Thumbnail, 1600), Transform = Transform });
                    ResetTimer();
                }
                if (_origin is not null) await UpdateAdjacencyAsync(generation, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(_load, cancellation))
                {
                    _load = null;
                    _loading = false;
                    if (!_disposed) { UpdateControls(); ResetTimer(); RevealControls(); }
                }
            }
        }
    }

    private async Task UpdateAdjacencyAsync(int generation, CancellationToken cancellationToken)
    {
        var adjacent = await _provider.GetAdjacentMediasAsync(_ids[0], _origin, cancellationToken);
        if (!_disposed && generation == _generation && !cancellationToken.IsCancellationRequested) _adjacent = adjacent;
    }

    private MediaTransformState Transform => MediaTransformState.Default with { Fit = _fill.IsOn ? "fill" : "fit" };
    private void ApplyFit()
    {
        _video?.SetPresentation(Transform);
        if (_visual is SkImageView image) image.Transform = Transform;
        else if (_visual is Grid grid)
            foreach (var poster in grid.Children.OfType<SkImageView>()) poster.Transform = Transform;
    }

    private void Present(FrameworkElement next)
    {
        var previous = _visual;
        _animation?.Stop();
        foreach (var extra in _stage.Children.OfType<FrameworkElement>().Where(item => item != _status && item != previous).ToArray())
            _stage.Children.Remove(extra);
        var animate = _slideshow && !ReducedMotionAuthority.IsReduced && _transition.SelectedIndex > 0;
        if (previous is not null && (!animate || _transition.SelectedIndex != 2)) _stage.Children.Remove(previous);
        _visual = next;
        _stage.Children.Insert(_stage.Children.IndexOf(_status), next);
        if (!animate) return;
        var storyboard = new Storyboard();
        _animation = storyboard;
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(200)) };
        Storyboard.SetTarget(fade, next);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        if (_transition.SelectedIndex == 2 && previous is not null)
        {
            var outFade = new DoubleAnimation { From = 1, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(200)) };
            Storyboard.SetTarget(outFade, previous);
            Storyboard.SetTargetProperty(outFade, "Opacity");
            storyboard.Children.Add(outFade);
        }
        storyboard.Completed += (_, _) =>
        {
            if (_disposed || !ReferenceEquals(_animation, storyboard)) return;
            if (previous is not null) _stage.Children.Remove(previous);
            _animation = null;
            next.Opacity = 1;
        };
        storyboard.Begin();
    }

    private void RemoveVisual()
    {
        _animation?.Stop();
        _animation = null;
        foreach (var element in _stage.Children.OfType<FrameworkElement>().Where(item => item != _status).ToArray())
            _stage.Children.Remove(element);
        _visual = null;
    }

    private void StopPlayback()
    {
        _timer.Stop();
        _video?.Dispose();
        _video = null;
    }

    private void TogglePlayback()
    {
        if (_disposed || _loading) return;
        if (!_slideshow && _current?.Type != MediaType.Video) return;
        _playing = !_playing;
        if (_playing && _finishedVideo) { Load(); return; }
        _video?.SetPaused(!_playing);
        UpdateControls();
        ResetTimer();
        RevealControls();
    }

    private void ResetTimer()
    {
        _timer.Stop();
        if (_disposed || !_slideshow || !_playing || _loading || _video is not null) return;
        _timer.Interval = TimeSpan.FromSeconds(_interval.SelectedItem is int seconds ? seconds : 5);
        _timer.Start();
    }

    private async Task FavoriteAsync()
    {
        if (_current is not { } media || _favoriteBusy || _disposed) return;
        _favoriteBusy = true;
        UpdateControls();
        try
        {
            using var admission = _services.Catalog.MutationAdmission.Enter(nameof(FavoriteAsync));
            var stored = await _services.Catalog.MediaWrites.SetFavoriteAsync(media.Id, !media.Favorite);
            if (!_disposed && _current?.Id == media.Id)
            {
                _current = media with { Favorite = stored };
                if (_origin?.IsFavoriteOnly == true)
                    await UpdateAdjacencyAsync(_generation, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
        finally { _favoriteBusy = false; if (!_disposed) UpdateControls(); }
    }

    private void UpdateTitle()
    {
        _title.Text = _origin is not null ? _current?.Name ?? string.Empty : $"{_index + 1} / {_ids.Count}   {_current?.Name}";
    }

    private void UpdateControls()
    {
        UpdateTitle();
        _previous.IsEnabled = !_loading && (_origin is not null ? !_favoriteBusy && _adjacent.PreviousMediaId.HasValue : _loop.IsOn || _index > 0);
        _next.IsEnabled = !_loading && (_origin is not null ? !_favoriteBusy && _adjacent.NextMediaId.HasValue : _loop.IsOn || _index + 1 < _ids.Count);
        _favorite.IsEnabled = !_loading && !_favoriteBusy && _current is not null;
        _play.Visibility = _slideshow || _current?.Type == MediaType.Video ? Visibility.Visible : Visibility.Collapsed;
        _play.IsEnabled = !_loading && (_slideshow || _current?.Type == MediaType.Video);
        if (_favorite.Content is TextBlock favorite) favorite.Text = _current?.Favorite == true ? UI.T("Media.Favorite.Remove", "Remove from favorites") : UI.T("Media.Favorite.Add", "Mark as favorite");
        if (_play.Content is TextBlock play) play.Text = _playing ? UI.T("Interaction.Pause", "Pause") : UI.T("Interaction.Play", "Play");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _load?.Cancel();
        _timer.Stop();
        _hide.Stop();
        StopPlayback();
        RemoveVisual();
        _view.KeyDown -= OnKeyDown;
        _lifetime.Dispose();
    }
}
