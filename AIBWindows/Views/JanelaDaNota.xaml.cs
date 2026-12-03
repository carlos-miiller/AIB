using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using AIB.Services;

// WinForms entra junto com o WPF em net8.0-windows e traz homônimos.
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace AIB.Views;

/// <summary>
/// Janela flutuante de uma nota em Markdown (§4.11). Uma instância por nota aberta; pertence ao
/// grupo do orbe (A18) e permite marcar/desmarcar caixas de tarefa sem editar o texto.
/// </summary>
public partial class JanelaDaNota : Window
{
    private static readonly TimeSpan DuracaoDestaque = TimeSpan.FromSeconds(1.6);

    private readonly Notas _notas;
    private readonly List<SolidColorBrush> _destaquesAtivos = new();
    private string? _textoAtual;
    private DateTime _atualizadaUtc;

    /// <summary>Identificador da nota exibida por esta janela.</summary>
    public string NotaId { get; }

    /// <summary>Se foi fechada pelo botão X (ou pelo usuário), e não escondida com a barra.</summary>
    public bool FechadaPeloUsuario { get; private set; }

    /// <summary>Disparado quando o usuário pressiona Esc nesta janela (delegado ao grupo do orbe).</summary>
    public event Func<bool>? EscapePedida;

    /// <summary>Linhas acesas no último recarregamento (para diagnóstico e testes).</summary>
    public IReadOnlyCollection<int> UltimasLinhasDestacadas { get; private set; } = Array.Empty<int>();

    public JanelaDaNota(Notas notas, Nota nota)
    {
        _notas = notas ?? throw new ArgumentNullException(nameof(notas));
        if (nota == null) throw new ArgumentNullException(nameof(nota));

        NotaId = nota.Id;
        InitializeComponent();

        PreviewKeyDown += AoTeclar;
        Atualizar(nota, destacarMudancas: false);
    }

    /// <summary>
    /// Recarrega título, meta e Markdown. Quando <paramref name="destacarMudancas"/> é verdadeiro,
    /// acende de lilás por 1,6 s as linhas novas ou alteradas em relação ao que estava na tela.
    /// </summary>
    public void Atualizar(Nota nota, bool destacarMudancas = true)
    {
        var alteradas = destacarMudancas
            ? NotaMarkdown.LinhasAlteradas(_textoAtual, nota.Texto)
            : new HashSet<int>();

        _textoAtual = nota.Texto;
        _atualizadaUtc = nota.AtualizadaUtc;
        UltimasLinhasDestacadas = alteradas;

        Title = nota.Titulo;
        TituloTexto.Text = nota.Titulo;
        MetaTexto.Text = NotaMarkdown.MontarMeta(nota, DateTime.Now);

        RenderizarCorpo(nota.Texto, alteradas);
    }

    /// <summary>Se o arquivo mudou em relação ao que esta janela já está mostrando.</summary>
    public bool PrecisaRecarregar(Nota nota) =>
        !string.Equals(_textoAtual, nota.Texto, StringComparison.Ordinal)
        || nota.AtualizadaUtc != _atualizadaUtc
        || !string.Equals(TituloTexto.Text, nota.Titulo, StringComparison.Ordinal);

    /// <summary>Marca ou desmarca uma tarefa na nota em disco e atualiza a tela sem destaque.</summary>
    public void AlternarTarefa(int linha, bool feita)
    {
        var (atualizada, erro) = _notas.Marcar(NotaId, linha, feita);
        if (erro != null || atualizada == null) return;

        // Atualiza _textoAtual já aqui: quando o FileSystemWatcher disparar 150 ms depois,
        // LinhasAlteradas verá texto igual e não acenderá lilás para o próprio clique do usuário.
        Atualizar(atualizada, destacarMudancas: false);
    }

    private void RenderizarCorpo(string texto, HashSet<int> destacar)
    {
        PararDestaques();
        CorpoMd.Children.Clear();

        var blocos = NotaMarkdown.Analisar(texto);
        var corBody = (Brush)FindResource("TextBodyBrush");
        var corStrong = (Brush)FindResource("TextStrongBrush");
        var corSecondary = (Brush)FindResource("TextSecondaryBrush");
        var corMuted = (Brush)FindResource("TextMutedBrush");
        var corCodigoFundo = (Brush)FindResource("SurfaceCodeBrush");
        var corPrimaria = (Brush)FindResource("PrimaryBrush");
        var fonteMono = (FontFamily)FindResource("MonoFontFamily");
        var estiloTarefa = (Style)FindResource("BotaoTarefaNota");

        for (int idx = 0; idx < blocos.Count; idx++)
        {
            var b = blocos[idx];
            var proximo = idx + 1 < blocos.Count ? blocos[idx + 1] : null;
            bool acender = destacar.Contains(b.Linha);

            UIElement linhaVisual = b.Tipo switch
            {
                TipoBlocoNota.Secao => CriarSecao(b, idx == 0, corSecondary, corStrong, corCodigoFundo, fonteMono),
                TipoBlocoNota.Tarefa => CriarTarefa(b, proximo?.Tipo != TipoBlocoNota.Tarefa, estiloTarefa, corBody, corStrong, corMuted, corPrimaria, corCodigoFundo, fonteMono),
                TipoBlocoNota.ItemLista => CriarItemLista(b, proximo?.Tipo != TipoBlocoNota.ItemLista, corBody, corStrong, corSecondary, corCodigoFundo, fonteMono),
                _ => CriarParagrafo(b, corBody, corStrong, corCodigoFundo, fonteMono)
            };

            if (acender)
            {
                linhaVisual = EnvolverComDestaque(linhaVisual);
            }

            CorpoMd.Children.Add(linhaVisual);
        }
    }

    private static UIElement CriarSecao(
        BlocoNota b, bool primeira, Brush corSecondary, Brush corStrong, Brush corCodigoFundo, FontFamily fonteMono)
    {
        var tb = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = corSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, primeira ? 0 : 16, 0, 6)
        };
        PreencherInlines(tb.Inlines, b.Trechos, maiuscula: true, riscada: false, corStrong, corCodigoFundo, fonteMono);
        return tb;
    }

    private UIElement CriarTarefa(
        BlocoNota b, bool ultimaDoGrupo, Style estilo,
        Brush corBody, Brush corStrong, Brush corMuted, Brush corPrimaria, Brush corCodigoFundo, FontFamily fonteMono)
    {
        var caixa = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 3, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = b.Feita ? corPrimaria : Brushes.Transparent,
            BorderBrush = b.Feita ? Brushes.Transparent : corMuted,
            BorderThickness = new Thickness(b.Feita ? 0 : 1.5)
        };

        if (b.Feita)
        {
            caixa.Child = new Path
            {
                Data = Geometry.Parse("M3.5,8.2 L6.5,11.2 L12.5,4.8"),
                Stroke = Brushes.White,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
        }

        var texto = new TextBlock
        {
            FontSize = 14.5,
            LineHeight = 22.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = b.Feita ? corMuted : corBody,
            TextDecorations = b.Feita ? TextDecorations.Strikethrough : null
        };
        PreencherInlines(texto.Inlines, b.Trechos, maiuscula: false, riscada: b.Feita, corStrong, corCodigoFundo, fonteMono);

        var grade = new Grid();
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(caixa, 0);
        Grid.SetColumn(texto, 1);
        grade.Children.Add(caixa);
        grade.Children.Add(texto);

        int linha = b.Linha;
        bool proximoEstado = !b.Feita;

        var botao = new Button
        {
            Style = estilo,
            Content = grade,
            Tag = linha,
            Margin = new Thickness(-6, 0, -6, ultimaDoGrupo ? 8 : 2)
        };
        botao.Click += (_, _) => AlternarTarefa(linha, proximoEstado);
        return botao;
    }

    private static UIElement CriarItemLista(
        BlocoNota b, bool ultimaDoGrupo, Brush corBody, Brush corStrong, Brush corSecondary, Brush corCodigoFundo, FontFamily fonteMono)
    {
        var ponto = new TextBlock
        {
            Text = "•",
            FontSize = 14.5,
            LineHeight = 22.5,
            Foreground = corSecondary,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        var texto = new TextBlock
        {
            FontSize = 14.5,
            LineHeight = 22.5,
            Foreground = corBody,
            TextWrapping = TextWrapping.Wrap
        };
        PreencherInlines(texto.Inlines, b.Trechos, maiuscula: false, riscada: false, corStrong, corCodigoFundo, fonteMono);

        var grade = new Grid { Margin = new Thickness(0, 2, 0, ultimaDoGrupo ? 8 : 2) };
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(ponto, 0);
        Grid.SetColumn(texto, 1);
        grade.Children.Add(ponto);
        grade.Children.Add(texto);
        return grade;
    }

    private static UIElement CriarParagrafo(
        BlocoNota b, Brush corBody, Brush corStrong, Brush corCodigoFundo, FontFamily fonteMono)
    {
        var tb = new TextBlock
        {
            FontSize = 14.5,
            LineHeight = 22.5,
            Foreground = corBody,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        PreencherInlines(tb.Inlines, b.Trechos, maiuscula: false, riscada: false, corStrong, corCodigoFundo, fonteMono);
        return tb;
    }

    private static void PreencherInlines(
        InlineCollection destino,
        IReadOnlyList<TrechoNota> trechos,
        bool maiuscula,
        bool riscada,
        Brush corStrong,
        Brush corCodigoFundo,
        FontFamily fonteMono)
    {
        foreach (var t in trechos)
        {
            string s = maiuscula ? t.Texto.ToUpperInvariant() : t.Texto;
            switch (t.Tipo)
            {
                case TipoTrechoNota.Negrito:
                    var negrito = new Run(s) { FontWeight = FontWeights.SemiBold };
                    if (!riscada) negrito.Foreground = corStrong;
                    destino.Add(negrito);
                    break;

                case TipoTrechoNota.Codigo:
                    destino.Add(new Run(" " + s + " ")
                    {
                        FontFamily = fonteMono,
                        FontSize = 13,
                        Background = corCodigoFundo
                    });
                    break;

                default:
                    destino.Add(new Run(s));
                    break;
            }
        }
    }

    private Border EnvolverComDestaque(UIElement conteudo)
    {
        var corInicio = ((SolidColorBrush)FindResource("NotaDestaqueBrush")).Color;
        var corFim = Color.FromArgb(0, corInicio.R, corInicio.G, corInicio.B);
        var pincel = new SolidColorBrush(corInicio);
        _destaquesAtivos.Add(pincel);

        var animacao = new ColorAnimation(corInicio, corFim, DuracaoDestaque)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        pincel.BeginAnimation(SolidColorBrush.ColorProperty, animacao);

        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = pincel,
            Child = conteudo
        };
    }

    private void PararDestaques()
    {
        foreach (var p in _destaquesAtivos)
            p.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _destaquesAtivos.Clear();
    }

    private void AoTeclar(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && EscapePedida?.Invoke() == true)
            e.Handled = true;
    }

    private void BotaoFechar_Click(object sender, RoutedEventArgs e)
    {
        FechadaPeloUsuario = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        PararDestaques();
        PreviewKeyDown -= AoTeclar;
        EscapePedida = null;
        base.OnClosed(e);
    }
}
