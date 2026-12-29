using Neuterradise.App.Presentation;
using SkiaSharp;
using Uno.WinUI.Graphics2DSK;

namespace Neuterradise.App.Ui;

/// <summary>Static, non-interactive chart. The surrounding controls supply labels and numeric values.</summary>
internal sealed class InsightsChart(long[] series, InsightsChartsPlan style, bool ring) : SKCanvasElement
{
    protected override void RenderOverride(SKCanvas canvas, Windows.Foundation.Size area)
    {
        if (series.Length == 0 || area.Width < 4 || area.Height < 4) return;
        var width = (float)area.Width;
        var height = (float)area.Height;
        var accent = SkiaColor.From(ThemeRuntime.Current.Tokens.Resolve(style.Accent));
        using var ink = new SKPaint { IsAntialias = true, Color = accent, Style = SKPaintStyle.Stroke };
        if (ring)
        {
            var total = series.Sum();
            if (total <= 0) return;
            ink.StrokeWidth = Math.Min((float)style.RingWidth, Math.Min(width,height)/4);
            var radius = (Math.Min(width,height)-ink.StrokeWidth)/2-1;
            var bounds = SKRect.Create(width/2-radius,height/2-radius,radius*2,radius*2);
            var angle = -90f;
            for (var i=0; i<series.Length; i++)
            {
                var sweep = series[i]*360f/total;
                ink.Color = i switch
                {
                    0 => accent,
                    1 => SkiaColor.From(ThemeRuntime.Current.Argb("textPrimary")),
                    _ => SkiaColor.From(ThemeRuntime.Current.Argb("textSecondary"))
                };
                canvas.DrawArc(bounds, angle, sweep - Math.Min(2,sweep*.1f), false, ink);
                angle += sweep;
            }
            return;
        }

        var maximum = Math.Max(1, series.Max());
        using var path = new SKPath();
        for (var i=0; i<series.Length; i++)
        {
            var x = 2+i*(width-4)/Math.Max(1,series.Length-1);
            var y = height-3-(height-6)*series[i]/maximum;
            if (i == 0) path.MoveTo(x,y);
            else path.LineTo(x,y);
            if (series.Length == 1) path.LineTo(width-2,y);
        }
        ink.StrokeWidth = 2;
        ink.StrokeJoin = SKStrokeJoin.Round;
        canvas.DrawPath(path,ink);
        if (!style.Fill) return;
        path.LineTo(width-2,height);
        path.LineTo(2,height);
        path.Close();
        using var fade = SKShader.CreateLinearGradient(new SKPoint(0,0),new SKPoint(0,height),
            [accent.WithAlpha(70),accent.WithAlpha(0)], SKShaderTileMode.Clamp);
        ink.Shader = fade;
        ink.Style = SKPaintStyle.Fill;
        canvas.DrawPath(path,ink);
    }
}
