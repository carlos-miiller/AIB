using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using AIB.Services;
using Markdig;
using Markdig.Extensions.DefinitionLists;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

// WinForms entra junto com o WPF em net8.0-windows e traz homônimos.
using Brush = System.Windows.Media.Brush;
using CheckBox = System.Windows.Controls.CheckBox;
using FontFamily = System.Windows.Media.FontFamily;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfList = System.Windows.Documents.List;
using WpfListItem = System.Windows.Documents.ListItem;
using WpfTable = System.Windows.Documents.Table;
using WpfTableCell = System.Windows.Documents.TableCell;
using WpfTableRow = System.Windows.Documents.TableRow;

namespace AIB.Ui;

/// <summary>
/// O Markdown de uma nota como documento de fluxo, para a <c>JanelaDaNota</c> (§4.11).
/// <para>
/// Pedido do usuário em 04/12/2026: um visualizador COMPLETO. O de antes entendia só
/// <c>## seção</c>, lista, tarefa, negrito e código, e o resto (tabela, lista numerada, citação,
/// link, título de outro nível) aparecia cru. Aqui o Markdig interpreta e cada nó vira um
/// elemento de WPF: títulos 1 a 6, parágrafo, ênfase, tachado, sobrescrito e subscrito, marca,
/// código inline e em bloco, listas aninhadas (com marcador, número, letra ou romano), tarefas,
/// citação, tabela, divisória, lista de definições e notas de rodapé.
/// </para>
/// <para>
/// Por que não o <c>MarkdownViewer</c> do Markdig.Wpf, que o chat usa: a caixa de tarefa dele não
/// sabe de que linha veio, e o clique tem de chegar a <see cref="Notas.Marcar"/> com o índice
/// exato; o destaque de 1,6s também precisa saber que bloco cobre que linha. E a nota pode
/// trazer texto de e-mail: imagem NÃO é buscada (um pixel remoto avisaria o remetente, e a URL
/// pode levar dados), vira o texto alternativo com a URL na dica; HTML aparece como texto; e só
/// link http, https ou mailto abre, no navegador, com a URL na dica antes do clique.
/// </para>
/// </summary>
public sealed class DocumentoDaNota
{
    /// <summary>
    /// O interpretador das notas. Quebra simples vale como quebra (a IA escreve assim, como no
    /// chat) e HTML vira texto literal.
    /// </summary>
    public static MarkdownPipeline Interpretador { get; } = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseGridTables()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .UseListExtras()
        .UseFootnotes()
        .UseDefinitionLists()
        .UseSoftlineBreakAsHardlineBreak()
        .DisableHtml()
        .Build();

    private const double Corpo = 14.5;
    private const double AlturaDaLinha = 22.5;
    private const double Codigo = 13;

    private readonly FrameworkElement _dono;
    private readonly ISet<int> _destacar;
    private readonly Action<int, bool> _aoMarcar;
    private readonly int[] _inicios;
    private readonly string[] _linhas;
    private readonly List<CheckBox> _caixas = new();
    private readonly List<TextElement> _destacados = new();
    private int _naTabela;

    /// <summary>O documento montado.</summary>
    public FlowDocument Documento { get; }

    /// <summary>As caixas de tarefa, na ordem do texto. <c>Tag</c> = índice da linha (base 0).</summary>
    public IReadOnlyList<CheckBox> Caixas => _caixas;

    /// <summary>Os blocos que cobrem alguma linha de <c>destacar</c>, para a janela acender.</summary>
    public IReadOnlyList<TextElement> Destacados => _destacados;

    private DocumentoDaNota(string texto, FrameworkElement dono, ISet<int> destacar, Action<int, bool> aoMarcar)
    {
        _dono = dono;
        _destacar = destacar;
        _aoMarcar = aoMarcar;
        _linhas = texto.Split('\n');
        _inicios = new int[_linhas.Length];
        for (int i = 1; i < _linhas.Length; i++)
            _inicios[i] = _inicios[i - 1] + _linhas[i - 1].Length + 1;

        Documento = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontSize = Corpo,
            LineHeight = AlturaDaLinha,
            Foreground = Cor("TextBodyBrush"),
            TextAlignment = TextAlignment.Left
        };
    }

    /// <summary>
    /// Monta o documento de <paramref name="texto"/> (o <see cref="Nota.Texto"/>). Os recursos
    /// (cores, fonte mono, estilo da caixa) vêm de <paramref name="dono"/>. Clicar numa caixa
    /// chama <paramref name="aoMarcar"/> com a linha e o novo estado.
    /// </summary>
    public static DocumentoDaNota Montar(
        string? texto, FrameworkElement dono, ISet<int>? destacar = null, Action<int, bool>? aoMarcar = null)
    {
        // Mesma normalização de Notas.Marcar: o índice de linha é contado sobre "\n".
        string normal = (texto ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var doc = new DocumentoDaNota(normal, dono, destacar ?? new HashSet<int>(), aoMarcar ?? ((_, _) => { }));

        var arvore = Markdown.Parse(normal, Interpretador);
        foreach (var bloco in arvore)
            if (doc.Bloco(bloco) is { } wpf)
                doc.Documento.Blocks.Add(wpf);

        return doc;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Blocos
    // ─────────────────────────────────────────────────────────────────────────

    private WpfBlock? Bloco(MdBlock bloco) => bloco switch
    {
        HeadingBlock h => Titulo(h),
        ParagraphBlock p => Paragrafo(p, ultimo: false),
        ListBlock l => Lista(l, aninhada: false),
        QuoteBlock q => Citacao(q),
        CodeBlock c => BlocoDeCodigo(c),
        ThematicBreakBlock t => Divisoria(t),
        MdTable t => Tabela(t),
        FootnoteGroup f => Rodape(f),
        DefinitionList d => Definicoes(d),
        LinkReferenceDefinitionGroup => null,
        ContainerBlock c => Secao(c),
        LeafBlock l when l.Inline != null => Paragrafo(l, ultimo: false),
        _ => null
    };

    private Section Secao(ContainerBlock container, Thickness? margem = null)
    {
        var secao = new Section { Margin = margem ?? new Thickness(0) };
        foreach (var filho in container)
            if (Bloco(filho) is { } wpf)
                secao.Blocks.Add(wpf);
        return secao;
    }

    private Paragraph Titulo(HeadingBlock h)
    {
        // Escala do corpo de 14,5: o título de nível 1 manda, os de 5 e 6 ficam no tamanho do
        // texto e se distinguem pela cor.
        double tamanho = h.Level switch { 1 => 21, 2 => 18, 3 => 16, 4 => 14.5, _ => 13.5 };

        var p = new Paragraph
        {
            FontSize = tamanho,
            LineHeight = tamanho * 1.35,
            FontWeight = FontWeights.SemiBold,
            Foreground = Cor(h.Level >= 5 ? "TextSecondaryBrush" : "TextStrongBrush"),
            Margin = new Thickness(0, h.Level <= 2 ? 14 : 10, 0, 6)
        };
        Inlines(p.Inlines, h.Inline);
        Destacar(p, h);
        return p;
    }

    private Paragraph Paragrafo(LeafBlock bloco, bool ultimo)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, ultimo ? 0 : 8) };

        // Tarefa: "- [ ] texto". A caixa entra no lugar do TaskList, e o texto da feita fica
        // apagado e riscado (§4.11).
        if (bloco.Inline?.FirstChild is TaskList tarefa)
        {
            int linha = LinhaDe(bloco.Span.Start);
            p.Inlines.Add(new InlineUIContainer(Caixa(linha, tarefa.Checked))
            {
                BaselineAlignment = BaselineAlignment.Center
            });

            // O texto num Span próprio e sem o espaço que segue o "]": riscado no parágrafo, o
            // tachado começava no vão depois da caixa (visto no PNG de 04/12/2026).
            var texto = new Span();
            Inlines(texto.Inlines, bloco.Inline);
            if (texto.Inlines.FirstInline is Run primeiro) primeiro.Text = primeiro.Text.TrimStart();

            if (tarefa.Checked)
            {
                texto.Foreground = Cor("TextMutedBrush");
                texto.TextDecorations = TextDecorations.Strikethrough;
            }

            p.Inlines.Add(texto);
            Destacar(p, bloco);
            return p;
        }

        Inlines(p.Inlines, bloco.Inline);
        Destacar(p, bloco);
        return p;
    }

    private CheckBox Caixa(int linha, bool feita)
    {
        var caixa = new CheckBox
        {
            Style = (Style)_dono.FindResource("CaixaTarefaNota"),
            IsChecked = feita,
            Tag = linha,

            // Só a linha que Notas.Marcar sabe trocar fica clicável. A tarefa dentro de uma
            // citação ("> - [ ] x") é desenhada, mas marcar nela falharia no disco.
            IsEnabled = linha < _linhas.Length && Notas.TemCaixa(_linhas[linha])
        };
        caixa.Click += (_, _) => _aoMarcar(linha, caixa.IsChecked == true);
        _caixas.Add(caixa);
        return caixa;
    }

    private WpfList Lista(ListBlock lista, bool aninhada)
    {
        bool soTarefas = lista.Count > 0 && lista.OfType<ListItemBlock>().All(EhTarefa);

        var wpf = new WpfList
        {
            MarkerStyle = soTarefas ? TextMarkerStyle.None : Marcador(lista),
            Padding = new Thickness(soTarefas && !aninhada ? 0 : 22, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, aninhada ? 0 : 8),
            MarkerOffset = 8
        };

        if (lista.IsOrdered && int.TryParse(lista.OrderedStart, out int inicio) && inicio > 0)
            wpf.StartIndex = inicio;

        foreach (var item in lista.OfType<ListItemBlock>())
        {
            var li = new WpfListItem();
            int n = item.Count;
            for (int i = 0; i < n; i++)
            {
                var filho = item[i];
                WpfBlock? bloco = filho switch
                {
                    // Lista "apertada": o parágrafo do item não ganha a margem de parágrafo.
                    ParagraphBlock p => Paragrafo(p, ultimo: !lista.IsLoose || i == n - 1),
                    ListBlock sub => Lista(sub, aninhada: true),
                    _ => Bloco(filho)
                };
                if (bloco != null) li.Blocks.Add(bloco);
            }
            if (lista.IsLoose) li.Margin = new Thickness(0, 0, 0, 4);
            wpf.ListItems.Add(li);
        }
        return wpf;
    }

    private static bool EhTarefa(ListItemBlock item) =>
        item.Count > 0 && item[0] is ParagraphBlock p && p.Inline?.FirstChild is TaskList;

    private static TextMarkerStyle Marcador(ListBlock lista)
    {
        if (!lista.IsOrdered) return TextMarkerStyle.Disc;
        return lista.BulletType switch
        {
            'a' => TextMarkerStyle.LowerLatin,
            'A' => TextMarkerStyle.UpperLatin,
            'i' => TextMarkerStyle.LowerRoman,
            'I' => TextMarkerStyle.UpperRoman,
            _ => TextMarkerStyle.Decimal
        };
    }

    private Section Citacao(QuoteBlock q)
    {
        var secao = Secao(q, new Thickness(0, 0, 0, 8));
        secao.BorderBrush = Cor("AccentBorderStrongBrush");
        secao.BorderThickness = new Thickness(3, 0, 0, 0);
        secao.Padding = new Thickness(12, 0, 0, 0);
        secao.Foreground = Cor("TextSecondaryBrush");

        // O último parágrafo da citação não soma margem à borda.
        if (secao.Blocks.LastBlock is Paragraph ultimo) ultimo.Margin = new Thickness(0);
        return secao;
    }

    private Paragraph BlocoDeCodigo(CodeBlock c)
    {
        var p = new Paragraph
        {
            FontFamily = Mono(),
            FontSize = Codigo,
            LineHeight = Codigo * 1.5,
            Background = Cor("SurfaceCodeBlockBrush"),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var linhas = c.Lines.Lines;
        for (int i = 0; i < c.Lines.Count; i++)
        {
            if (i > 0) p.Inlines.Add(new LineBreak());
            p.Inlines.Add(new Run(linhas[i].Slice.ToString()));
        }
        Destacar(p, c);
        return p;
    }

    private BlockUIContainer Divisoria(ThematicBreakBlock t) => new(new Border
    {
        Height = 1,
        Background = Cor("BorderControlBrush"),
        Margin = new Thickness(0, 6, 0, 6)
    })
    { Margin = new Thickness(0, 0, 0, 8) };

    private WpfTable Tabela(MdTable t)
    {
        var grade = Cor("BorderOutlineBtnBrush");
        var tabela = new WpfTable
        {
            CellSpacing = 0,
            BorderBrush = grade,
            BorderThickness = new Thickness(0, 0, 1, 1),
            Margin = new Thickness(0, 0, 0, 8)
        };

        int colunas = Math.Max(1, t.OfType<MdTableRow>().Select(r => r.Count).DefaultIfEmpty(1).Max());
        for (int i = 0; i < colunas; i++) tabela.Columns.Add(new TableColumn());

        var grupo = new TableRowGroup();
        foreach (var linha in t.OfType<MdTableRow>())
        {
            var row = new WpfTableRow();
            if (linha.IsHeader)
            {
                row.FontWeight = FontWeights.SemiBold;
                row.Foreground = Cor("TextStrongBrush");
                row.Background = Cor("SurfaceHoverSoftBrush");
            }

            foreach (var celula in linha.OfType<MdTableCell>())
            {
                var cell = new WpfTableCell
                {
                    BorderBrush = grade,
                    BorderThickness = new Thickness(1, 1, 0, 0),
                    Padding = new Thickness(6, 2, 6, 2),
                    ColumnSpan = Math.Max(1, celula.ColumnSpan),
                    TextAlignment = Alinhamento(t, celula, linha.IndexOf(celula))
                };
                // A linha da tabela acende inteira (abaixo); o parágrafo da célula não acende
                // de novo por cima, ou a cor somava duas vezes.
                _naTabela++;
                foreach (var filho in celula)
                    if (filho is ParagraphBlock p) cell.Blocks.Add(Paragrafo(p, ultimo: true));
                    else if (Bloco(filho) is { } b) cell.Blocks.Add(b);
                _naTabela--;
                row.Cells.Add(cell);
            }

            Destacar(row, linha);
            grupo.Rows.Add(row);
        }
        tabela.RowGroups.Add(grupo);
        return tabela;
    }

    private static TextAlignment Alinhamento(MdTable t, MdTableCell celula, int posicao)
    {
        int coluna = celula.ColumnIndex >= 0 ? celula.ColumnIndex : posicao;
        if (coluna < 0 || coluna >= t.ColumnDefinitions.Count) return TextAlignment.Left;
        return t.ColumnDefinitions[coluna].Alignment switch
        {
            TableColumnAlign.Center => TextAlignment.Center,
            TableColumnAlign.Right => TextAlignment.Right,
            _ => TextAlignment.Left
        };
    }

    private Section Definicoes(DefinitionList d)
    {
        var secao = new Section { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var item in d.OfType<DefinitionItem>())
        {
            foreach (var filho in item)
            {
                if (filho is DefinitionTerm termo)
                {
                    var p = Paragrafo(termo, ultimo: true);
                    p.FontWeight = FontWeights.SemiBold;
                    p.Foreground = Cor("TextStrongBrush");
                    secao.Blocks.Add(p);
                }
                else if (Bloco(filho) is { } b)
                {
                    b.Padding = new Thickness(20, 0, 0, 0);
                    secao.Blocks.Add(b);
                }
            }
        }
        return secao;
    }

    private Section Rodape(FootnoteGroup grupo)
    {
        var secao = new Section
        {
            FontSize = 12.5,
            LineHeight = 19,
            Foreground = Cor("TextSecondaryBrush"),
            BorderBrush = Cor("DividerBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 8, 0, 0),
            Margin = new Thickness(0, 8, 0, 0)
        };

        foreach (var nota in grupo.OfType<Footnote>())
        {
            bool primeiro = true;
            foreach (var filho in nota)
            {
                if (Bloco(filho) is not { } b) continue;
                if (primeiro && b is Paragraph p)
                {
                    var numero = new Run($"{nota.Order}. ") { FontWeight = FontWeights.SemiBold };
                    if (p.Inlines.FirstInline is { } primeiraInline) p.Inlines.InsertBefore(primeiraInline, numero);
                    else p.Inlines.Add(numero);
                    p.Margin = new Thickness(0, 0, 0, 4);
                }
                primeiro = false;
                secao.Blocks.Add(b);
            }
        }
        return secao;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Inlines
    // ─────────────────────────────────────────────────────────────────────────

    private void Inlines(InlineCollection destino, ContainerInline? container)
    {
        if (container == null) return;
        foreach (var inline in container)
            if (Inline(inline) is { } wpf)
                destino.Add(wpf);
    }

    private WpfInline? Inline(MdInline inline)
    {
        switch (inline)
        {
            case TaskList:
                return null; // a caixa já entrou em Paragrafo

            case LiteralInline l:
                return new Run(l.Content.ToString());

            case CodeInline c:
                return new Run(c.Content)
                {
                    FontFamily = Mono(),
                    FontSize = Codigo,
                    Background = Cor("SurfaceCodeBrush"),
                    Foreground = Cor("AccentLilacBrush")
                };

            case LineBreakInline:
                return new LineBreak();

            case HtmlEntityInline e:
                return new Run(e.Transcoded.ToString());

            case HtmlInline h:
                return new Run(h.Tag);

            case AutolinkInline a:
                return Link(a.IsEmail ? "mailto:" + a.Url : a.Url, new Run(a.Url));

            case LinkInline link when link.IsImage:
                return Imagem(link);

            case LinkInline link:
            {
                var span = new Span();
                Inlines(span.Inlines, link);
                if (span.Inlines.Count == 0) span.Inlines.Add(new Run(link.Url ?? ""));
                return Link(link.GetDynamicUrl?.Invoke() ?? link.Url ?? "", span, link.Title);
            }

            case FootnoteLink f when !f.IsBackLink:
                return new Run($"[{f.Footnote?.Order ?? f.Index}]")
                {
                    BaselineAlignment = BaselineAlignment.Superscript,
                    FontSize = 10.5,
                    Foreground = Cor("AccentLilacBrush")
                };

            case FootnoteLink:
                return null;

            case EmphasisInline e:
                return Enfase(e);

            case ContainerInline c:
            {
                var span = new Span();
                Inlines(span.Inlines, c);
                return span;
            }

            default:
                return new Run(inline.ToString() ?? "");
        }
    }

    private Span Enfase(EmphasisInline e)
    {
        var span = new Span();
        Inlines(span.Inlines, e);

        switch (e.DelimiterChar)
        {
            case '~' when e.DelimiterCount >= 2:
                span.TextDecorations = TextDecorations.Strikethrough;
                break;
            case '~':
                span.BaselineAlignment = BaselineAlignment.Subscript;
                span.FontSize = Corpo * 0.75;
                break;
            case '^':
                span.BaselineAlignment = BaselineAlignment.Superscript;
                span.FontSize = Corpo * 0.75;
                break;
            case '+':
                span.TextDecorations = TextDecorations.Underline;
                break;
            case '=':
                span.Background = Cor("AccentFill14Brush");
                span.Foreground = Cor("TextStrongBrush");
                break;
            default:
                if (e.DelimiterCount >= 2)
                {
                    span.FontWeight = FontWeights.SemiBold;
                    span.Foreground = Cor("TextStrongBrush");
                }
                else
                {
                    span.FontStyle = FontStyles.Italic;
                }
                break;
        }
        return span;
    }

    /// <summary>
    /// A imagem NÃO é buscada: vira "[imagem: alt]" com a URL na dica. A nota pode ter vindo de
    /// um e-mail, e buscar a URL avisaria o remetente de que a nota foi aberta.
    /// </summary>
    private Run Imagem(LinkInline link)
    {
        string alt = string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
        return new Run(string.IsNullOrWhiteSpace(alt) ? "[imagem]" : $"[imagem: {alt}]")
        {
            Foreground = Cor("TextMutedBrush"),
            FontStyle = FontStyles.Italic,
            ToolTip = link.Url
        };
    }

    /// <summary>
    /// Só http, https e mailto viram link clicável, e abrem fora (navegador ou cliente de
    /// e-mail). A URL fica na dica: com texto de e-mail na nota, o texto do link pode mentir.
    /// Outro esquema (file:, javascript:...) aparece como texto.
    /// </summary>
    private WpfInline Link(string url, WpfInline conteudo, string? titulo = null)
    {
        string dica = string.IsNullOrWhiteSpace(titulo) ? url : $"{titulo}\n{url}";

        if (!LinkAbre(url))
        {
            var texto = new Span(conteudo) { ToolTip = dica };
            return texto;
        }

        var link = new Hyperlink(conteudo)
        {
            Foreground = Cor("AccentBlueBrush"),
            TextDecorations = TextDecorations.Underline,
            ToolTip = dica,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        link.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Console.WriteLine($"[NOTAS] link não abriu: {ex.Message}"); }
        };
        return link;
    }

    /// <summary>Se o link pode abrir: absoluto e http, https ou mailto.</summary>
    public static bool LinkAbre(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto);

    // ─────────────────────────────────────────────────────────────────────────
    // Linhas e destaque
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Índice (base 0) da linha que contém a posição <paramref name="posicao"/> do texto.</summary>
    private int LinhaDe(int posicao)
    {
        int i = Array.BinarySearch(_inicios, Math.Max(0, posicao));
        return i >= 0 ? i : Math.Max(0, ~i - 1);
    }

    /// <summary>Anota <paramref name="wpf"/> para acender se o bloco cobre linha alterada.</summary>
    private void Destacar(TextElement wpf, MdBlock bloco)
    {
        if (_destacar.Count == 0 || (_naTabela > 0 && wpf is not WpfTableRow)) return;

        int de = LinhaDe(bloco.Span.Start);
        int ate = LinhaDe(Math.Max(bloco.Span.Start, bloco.Span.End));
        for (int l = de; l <= ate; l++)
        {
            if (_destacar.Contains(l))
            {
                _destacados.Add(wpf);
                return;
            }
        }
    }

    private Brush Cor(string chave) => (Brush)_dono.FindResource(chave);

    private FontFamily Mono() => (FontFamily)_dono.FindResource("MonoFontFamily");
}
