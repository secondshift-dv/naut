using Neuterradise.App.Presentation;
using Microsoft.UI.Xaml.Media;
using Neuterradise.App.SystemServices.Resources;

namespace Neuterradise.App.Ui;

internal interface ISceneMotionHost
{
    void ApplyAdmission(bool admitted);
}

internal static class PresentationVisualScheduler
{
    private static readonly Dictionary<BackdropView, long> Hosts = [];
    private static long _sequence;
    private static bool _updating;
    private static bool _dirty;

    private static readonly SceneMotionAdmission<ISceneMotionHost> Scenes = new((host, admitted) => host.ApplyAdmission(admitted));

    public static void SetSceneActive(ISceneMotionHost host, bool active) =>
        Scenes.SetActive(host, active, ResourceGovernor.Shared.SceneMotionLimit);

    private static event Action<long>? Frame;
    public static void StartClock(Action<long> handler)
    {
        if (Frame is null) CompositionTarget.Rendering += OnFrame;
        Frame += handler;
    }

    public static void StopClock(Action<long> handler)
    {
        Frame -= handler;
        if (Frame is null) CompositionTarget.Rendering -= OnFrame;
    }

    private static void OnFrame(object? sender, object args) => Frame?.Invoke(Environment.TickCount64);

    public static void Update(BackdropView host, bool active)
    {
        if (active) Hosts.TryAdd(host, ++_sequence);
        else Hosts.Remove(host);
        _dirty = true;
        if (_updating) return;
        _updating = true;
        try
        {
            while (_dirty)
            {
                _dirty = false;
                var previewRank = 0;
                var rank = 0;
                foreach (var entry in Hosts.OrderBy(entry => entry.Key.VisualPriority).ThenBy(entry => entry.Value).ToArray())
                {
                    if (!Hosts.ContainsKey(entry.Key)) continue;
                    var priority = entry.Key.VisualPriority;
                    entry.Key.ApplyScheduledTier(PresentationVisualPolicy.Quality(priority, rank++, previewRank));
                    if ((int)priority >= (int)PresentationVisualPriority.SelectedPreview) previewRank++;
                }
            }
        }
        finally { _updating = false; }
    }
}
