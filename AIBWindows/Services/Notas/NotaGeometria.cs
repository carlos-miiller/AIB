using System;
using System.Windows;

namespace AIB.Services;

/// <summary>
/// Geometria pura da <c>JanelaDaNota</c> (§4.11): tamanho inicial 440×480 à direita da barra com
/// base alinhada, cascata de 28 para as seguintes, mínimo 320×240 e limite na <c>WorkArea</c>.
/// </summary>
public static class NotaGeometria
{
    public const double LarguraInicial = 440;
    public const double AlturaInicial = 480;
    public const double LarguraMinima = 320;
    public const double AlturaMinima = 240;
    public const double PassoCascata = 28;
    public const double FolgaDaBarra = 16;

    /// <summary>
    /// Posição e tamanho iniciais da nota <paramref name="indiceCascata"/> (0 para a primeira,
    /// 1 para a segunda…): à direita da barra, com a base alinhada à base dela, e em cascata de
    /// 28 para cima e para a esquerda para não bater nas bordas inferior/direita da tela.
    /// </summary>
    public static Rect PosicaoInicial(Rect barra, Rect area, int indiceCascata)
    {
        int passo = Math.Max(0, indiceCascata);
        double w = Math.Min(LarguraInicial, area.Width);
        double h = Math.Min(AlturaInicial, area.Height);

        // Ancora primeiro a posição da nota 0 dentro da área útil; assim a cascata de 28px
        // aparece visível mesmo em telas mais estreitas (ex.: 1080p a 125%), onde a primeira
        // nota já encosta na borda direita.
        double baseX = Math.Clamp(barra.Right + FolgaDaBarra, area.Left, Math.Max(area.Left, area.Right - w));
        double baseY = Math.Clamp(barra.Bottom - h, area.Top, Math.Max(area.Top, area.Bottom - h));

        double x = baseX - passo * PassoCascata;
        double y = baseY - passo * PassoCascata;

        return Limitar(new Rect(x, y, w, h), area);
    }

    /// <summary>
    /// Puxa <paramref name="ret"/> para dentro de <paramref name="area"/> (<c>WorkArea</c>),
    /// respeitando o mínimo de 320×240 (ou o tamanho da área, se ela for menor) e garantindo
    /// que monitor/DPI mudados nunca deixem a nota fora da tela.
    /// </summary>
    public static Rect Limitar(Rect ret, Rect area)
    {
        double wMin = Math.Min(LarguraMinima, area.Width);
        double hMin = Math.Min(AlturaMinima, area.Height);

        double w = Math.Clamp(ret.Width, wMin, area.Width);
        double h = Math.Clamp(ret.Height, hMin, area.Height);

        double x = Math.Clamp(ret.X, area.Left, Math.Max(area.Left, area.Right - w));
        double y = Math.Clamp(ret.Y, area.Top, Math.Max(area.Top, area.Bottom - h));

        return new Rect(x, y, w, h);
    }
}
