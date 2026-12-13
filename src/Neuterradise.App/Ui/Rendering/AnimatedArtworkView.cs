using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.Media.Image;
using Neuterradise.App.Presentation;
using Neuterradise.App.Shell;
using Neuterradise.App.SystemServices.Resources;

namespace Neuterradise.App.Ui;

/// <summary>Opt-in pack animation with a still fallback and lower priority than explicit Inspector playback.</summary>
internal sealed class AnimatedArtworkView : Grid
{
    private readonly string _path;
    private readonly SkImageView _image;
    private readonly AnimationViewport _viewport;
    private CancellationTokenSource? _playback;
    private bool _active = true;
    private bool _loaded;
    private bool _completed;

    public AnimatedArtworkView(string path, MediaAperturePlan? aperture = null)
    {
        _path = path;
        _viewport = new(this, RefreshActivity);
        IsHitTestVisible = false;
        _image = new SkImageView
        {
            Source = ImageRef.FromPath(path, 384),
            PlaceholderToken = "transparent",
            Aperture = aperture,
        };
        Children.Add(_image);
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _viewport.Attach();
            ResourceGovernor.Shared.Changed += OnChanged;
            ReducedMotionAuthority.Changed += OnChanged;
            AnimatedImagePlayback.AdmissionAvailable += OnAdmissionAvailable;
            RefreshActivity();
        };
        Unloaded += (_, _) =>
        {
            if (!_loaded) return;
            _loaded = false;
            ResourceGovernor.Shared.Changed -= OnChanged;
            ReducedMotionAuthority.Changed -= OnChanged;
            AnimatedImagePlayback.AdmissionAvailable -= OnAdmissionAvailable;
            _viewport.Detach();
            RefreshActivity();
        };
        SizeChanged += (_, _) => RefreshActivity();
    }

    internal void SetActive(bool active)
    {
        _active = active;
        RefreshActivity();
    }

    private void OnChanged(object? sender, EventArgs args) => UiDispatch.Run(RefreshActivity);
    private void OnAdmissionAvailable(object? sender, EventArgs args) => UiDispatch.Post(RefreshActivity);

    private bool Eligible()
    {
        var governor = ResourceGovernor.Shared;
        return _active && _loaded && !ReducedMotionAuthority.IsReduced
            && governor.DecorativeImageLimit > 0 && _viewport.IsVisible();
    }

    internal void RefreshActivity()
    {
        if (!Eligible())
        {
            _completed = false;
            if (_playback is { } pending)
            {
                pending.Cancel();
                _image.SetAnimationFrame(null);
            }
            return;
        }
        if (_completed || _playback is not null) return;
        var playback = new CancellationTokenSource();
        _playback = playback;
        TaskObserver.Observe(PlayAsync(playback), "AnimatedArtworkView.Play");
    }

    private async Task PlayAsync(CancellationTokenSource playback)
    {
        var admitted = false;
        try
        {
            using var session = await AnimatedImagePlayback.TryOpenDecorativeAsync(_path, 384, playback);
            if (session is null) return;
            admitted = true;
            _completed = await session.PlayAsync(_image.SetAnimationFrame, playback.Token, Eligible);
        }
        catch (OperationCanceledException) when (playback.IsCancellationRequested) { }
        catch
        {
            _completed = true;
            throw;
        }
        finally
        {
            _image.SetAnimationFrame(null);
            _playback = null;
            playback.Dispose();
            // A governor/viewport transition can arrive before the old session drains.
            // Retry only after an admitted session retires, never spin on a refused reservation.
            if (admitted && !_completed && Eligible()) UiDispatch.Post(RefreshActivity);
        }
    }
}
