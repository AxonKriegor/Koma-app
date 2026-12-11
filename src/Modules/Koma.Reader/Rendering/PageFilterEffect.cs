using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace Koma.Reader.Rendering;

/// <summary>
/// Ajustes de imagen en la tarjeta gráfica (sombreador de píxeles ps_2_0, PageFilter.hlsl):
/// nitidez, brillo, contraste, gamma y modo nocturno. Se aplica a cada página al pintarla,
/// así que cambiar un ajuste es instantáneo y no vuelve a decodificar nada. Las fórmulas son las de
/// <see cref="ImageAdjustmentMath"/>.
/// </summary>
public sealed class PageFilterEffect : ShaderEffect
{
    /// <summary>PageFilter.hlsl compilado (d3dcompiler_47, perfil ps_2_0, optimización 3).</summary>
    private const string Bytecode =
        "AAL///7/NgBDVEFCHAAAAKoAAAAAAv//BAAAABwAAAAAgQAAowAAAGwAAAACAAIAAQAKAHAAAAAAAAAAgAAAAAMAAAABAAIAiAAAAAAAAACYAAAAAgABAAEABgBwAAAA" +
        "AAAAAJ4AAAACAAAAAQACAHAAAAAAAAAAZHV2AAEAAwABAAQAAQAAAAAAAABpbnB1dACrqwQADAABAAEAAQAAAAAAAABuaWdodAB0b25lAHBzXzJfMABNaWNyb3NvZnQg" +
        "KFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEAq6tRAAAFAwAPoBe30bgAQBxGAACAQAAAAL9RAAAFBAAPoKzFJzcAAIA/AAAAAAAAAABRAAAFBQAPoAAAgD9mZmY/" +
        "7FE4PwAAAABRAAAFBgAPoFyPwr6uR+G+zcwMvwAAgD8fAAACAAAAgAAAA7AfAAACAAAAkAAID6ACAAADAAADgAAA5LACAOSgAgAAAwEAA4AAAOSwAgDkoQIAAAMCAAGA" +
        "AAAAsAIAqqACAAADAgACgAAAVbACAP+gAgAAAwMAAYAAAACwAgCqoQIAAAMDAAKAAABVsAIA/6FCAAADAAAPgAAA5IAACOSgQgAAAwEAD4ABAOSAAAjkoEIAAAMCAA+A" +
        "AgDkgAAI5KBCAAADAwAPgAMA5IAACOSgQgAAAwQAD4AAAOSwAAjkoAIAAAMAAAiAAAD/gQMAqqACAAADAAAIgAEA/4EAAP+AAgAAAwAAB4AAAOSAAQDkgAIAAAMAAAiA" +
        "AgD/gQAA/4ACAAADAAAHgAIA5IAAAOSAAgAAAwAACIADAP+BAAD/gAIAAAMAAAeAAwDkgAAA5IAEAAAEAAAHgAAA/4AEAOSAAADkgAIAAAMAAAiABAD/gAMAAKAGAAAC" +
        "AQABgAQA/4BYAAAEAAAIgAAA/4ABAACAAwBVoAUAAAMAAAeAAAD/gAAA5IAFAAADAQAHgAAA/4AEAOSABAAABAAAB4ABAOSAAwCqoAAA5IEEAAAEAAAXgAAA/6AAAOSA" +
        "AQDkgAUAAAMAABeAAADkgAAAAKABAAACAAAIgAAAVaASAAAEAQAXgAAA/4AAAOSAAwD/oQsAAAMAAAeAAQDkgAQAAKAPAAACAQABgAAAAIAPAAACAQACgAAAVYAPAAAC" +
        "AQAEgAAAqoAFAAADAAAHgAEA5IAAAKqgDgAAAgEAAYAAAACADgAAAgEAAoAAAFWADgAAAgEABIAAAKqAAgAAAwAAB4ABAOSBBABVoAQAAAQAAAeAAADkgAUA5KABAOSB" +
        "BAAABAAAB4ABAACgAADkgAEA5IABAAACAAAIgAEAVaAEAAAEAQAHgAAA/4AGAOSgBgD/oAUAAAMAAAeAAADkgAEA5IAFAAADBAAHgAQA/4AAAOSAAQAAAgAID4AEAOSA" +
        "//8AAA==";

    private static readonly PixelShader Shader = CreateShader();

    private static PixelShader CreateShader()
    {
        var shader = new PixelShader();
        shader.SetStreamSource(new MemoryStream(Convert.FromBase64String(Bytecode)));
        shader.Freeze();
        return shader;
    }

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(PageFilterEffect), 0);

    /// <summary>c0: brillo (factor), contraste (factor), 1/gamma, nitidez.</summary>
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(Point4D), typeof(PageFilterEffect),
        new UIPropertyMetadata(new Point4D(1, 1, 1, 0), PixelShaderConstantCallback(0)));

    /// <summary>c1: invertir con tono cálido (0/1), atenuar (0/1).</summary>
    public static readonly DependencyProperty NightProperty = DependencyProperty.Register(nameof(Night), typeof(Point4D), typeof(PageFilterEffect),
        new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(1)));

    public PageFilterEffect()
    {
        PixelShader = Shader;
        // c2: lo que mide un píxel en pantalla (para la nitidez); lo rellena WPF.
        DdxUvDdyUvRegisterIndex = 2;
        // La nitidez mira un píxel alrededor.
        PaddingLeft = PaddingRight = PaddingTop = PaddingBottom = 1;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ToneProperty);
        UpdateShaderValue(NightProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Point4D Tone
    {
        get => (Point4D)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public Point4D Night
    {
        get => (Point4D)GetValue(NightProperty);
        set => SetValue(NightProperty, value);
    }

    /// <summary>Un efecto ya congelado con estos ajustes, o null si no hay ninguno (no hace falta el sombreador).</summary>
    public static PageFilterEffect? For(ImageAdjustments adjustments)
    {
        if (adjustments.IsNeutral) return null;
        var k = ImageAdjustmentMath.Constants(adjustments);
        var effect = new PageFilterEffect
        {
            Tone = new Point4D(k.Brightness, k.Contrast, k.InverseGamma, k.Sharpen),
            Night = new Point4D(k.Invert, k.Dim, 0, 0),
        };
        effect.Freeze();
        return effect;
    }
}
