using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using AIB.Ui;
using FluentAssertions;
using Xunit;
using CheckBox = System.Windows.Controls.CheckBox;
using NotasService = AIB.Services.Notas;

namespace AIB.Tests.Notas;

/// <summary>
/// O visualizador de Markdown da janela da nota (<see cref="DocumentoDaNota"/>). Pedido do
/// usuário em 04/12/2026: visualizador COMPLETO; o de antes mostrava cru tudo o que não fosse
/// seção, lista, tarefa, negrito e código.
/// </summary>
public class DocumentoDaNotaTests
{
    /// <summary>Monta o documento na thread de WPF, com o estilo da caixa que a janela fornece.</summary>
    private static T NaJanela<T>(Func<FrameworkElement, T> acao)
    {
        T resultado = default!;
        WpfHost.EmSta(() =>
        {
            WpfHost.GarantirRecursos();
            var dono = new FrameworkElement();
            dono.Resources["CaixaTarefaNota"] = new Style(typeof(CheckBox));
            resultado = acao(dono);
        });
        return resultado;
    }

    private static IEnumerable<object> Tudo(FlowDocument doc)
    {
        var pilha = new Stack<object>(new object[] { doc });
        while (pilha.Count > 0)
        {
            var atual = pilha.Pop();
            yield return atual;
            if (atual is DependencyObject d)
                foreach (var filho in LogicalTreeHelper.GetChildren(d).Cast<object>().Reverse())
                    pilha.Push(filho);
        }
    }

    private static string Texto(TextElement e) => new TextRange(e.ContentStart, e.ContentEnd).Text;

    [Fact]
    public void Caixas_LevamOIndiceDeLinhaQueNotasMarcarEspera_ComSecaoListaEBrancosAntes()
    {
        // Se a caixa levasse a posição entre os blocos desenhados (pulando linha em branco) em
        // vez do índice em Nota.Texto, clicar depois de uma seção marcaria a linha errada.
        string md = string.Join('\n', new[]
        {
            "# Resumo",                                          // 0
            "Parágrafo com **negrito** e `codigo`.",             // 1
            "",                                                  // 2
            "1. Item numerado",                                  // 3
            "",                                                  // 4
            "## Vencem hoje",                                    // 5
            "- [ ] Autorizar troca do roteador — **até 12:00**", // 6
            "- [x] Revisar relatório `FortiAnalyzer`",           // 7
            "    - [ ] Subtarefa aninhada",                      // 8
            "",                                                  // 9
            "> - [ ] Tarefa citada"                              // 10
        });

        var caixas = NaJanela(dono => DocumentoDaNota.Montar(md, dono).Caixas
            .Select(c => (Linha: (int)c.Tag, Feita: c.IsChecked == true, Clicavel: c.IsEnabled)).ToList());

        caixas.Should().Equal(
            (6, false, true),
            (7, true, true),
            (8, false, true),
            // Marcar não sabe trocar a caixa dentro de citação: aparece, mas não clica.
            (10, false, false));

        // Prova contra o disco: a linha 8 (aninhada) marca de verdade.
        string raiz = Path.Combine(Path.GetTempPath(), "aib-doc-nota-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var notas = new NotasService(raiz);
            var salva = notas.Gravar("Tarefas", md, "Bitrix24");
            var (marcada, erro) = notas.Marcar(salva.Id, 8, feita: true);
            erro.Should().BeNull();
            marcada!.Texto.Split('\n')[8].Should().Be("    - [x] Subtarefa aninhada");
        }
        finally
        {
            try { Directory.Delete(raiz, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Clicar_NaCaixa_ChamaMarcarComALinhaEONovoEstado()
    {
        var chamadas = NaJanela(dono =>
        {
            var lista = new List<(int, bool)>();
            var doc = DocumentoDaNota.Montar("texto\n\n- [ ] ligar", dono, aoMarcar: (l, f) => lista.Add((l, f)));
            var caixa = doc.Caixas.Single();
            caixa.IsChecked = true;
            caixa.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            return lista;
        });

        chamadas.Should().Equal((2, true));
    }

    [Fact]
    public void MarkdownCompleto_ViraElementosDeVerdade_ENaoTextoCru()
    {
        // O que o visualizador antigo mostrava cru: tabela, lista numerada, citação, título de
        // outro nível, bloco de código, divisória, tachado, link.
        string md = string.Join('\n', new[]
        {
            "# Título 1",
            "### Título 3",
            "",
            "| Serviço | Status |",
            "|---|:-:|",
            "| VPN | ok |",
            "",
            "3. terceiro",
            "4. quarto",
            "",
            "> citação",
            "",
            "```",
            "linha de código",
            "```",
            "",
            "---",
            "",
            "~~tachado~~ e [site](https://exemplo.com.br)"
        });

        var achados = NaJanela(dono =>
        {
            var tudo = Tudo(DocumentoDaNota.Montar(md, dono).Documento).ToList();
            var textos = tudo.OfType<Paragraph>().Select(Texto).ToList();
            return new
            {
                Tabela = tudo.OfType<Table>().Count(),
                Celulas = tudo.OfType<TableCell>().Select(c => Texto(c).Trim()).ToList(),
                Lista = tudo.OfType<List>().Select(l => (l.MarkerStyle, l.StartIndex)).ToList(),
                Citacao = tudo.OfType<Section>().Any(s => s.BorderThickness.Left == 3),
                Divisoria = tudo.OfType<BlockUIContainer>().Count(),
                Links = tudo.OfType<Hyperlink>().Select(h => h.ToolTip as string).ToList(),
                Tachado = tudo.OfType<Span>().Any(s => s.TextDecorations == TextDecorations.Strikethrough),
                Cru = textos.Any(t => t.Contains('|') || t.Contains("```") || t.StartsWith('#') || t.Contains("~~")),
                Codigo = textos.Any(t => t == "linha de código")
            };
        });

        achados.Tabela.Should().Be(1);
        achados.Celulas.Should().Equal("Serviço", "Status", "VPN", "ok");
        achados.Lista.Should().ContainSingle().Which.Should().Be((TextMarkerStyle.Decimal, 3));
        achados.Citacao.Should().BeTrue();
        achados.Divisoria.Should().Be(1);
        achados.Links.Should().Equal("https://exemplo.com.br");
        achados.Tachado.Should().BeTrue();
        achados.Codigo.Should().BeTrue();
        achados.Cru.Should().BeFalse("nenhuma marcação de Markdown pode sobrar na tela");
    }

    [Fact]
    public void ImagemELinkPerigoso_NaoSaoBuscadosNemClicaveis()
    {
        // A nota pode carregar texto de e-mail. Imagem remota avisaria o remetente (e a URL pode
        // levar dados): vira texto. Link fora de http/https/mailto não abre. HTML é texto.
        string md = "![logo](https://rastreio.example/pixel.png?u=1) " +
                    "[clique](javascript:alert(1)) <b>negrito html</b>";

        var achados = NaJanela(dono =>
        {
            var tudo = Tudo(DocumentoDaNota.Montar(md, dono).Documento).ToList();
            return new
            {
                Imagens = tudo.OfType<System.Windows.Controls.Image>().Count(),
                Links = tudo.OfType<Hyperlink>().Count(),
                Texto = string.Concat(tudo.OfType<Paragraph>().Select(Texto))
            };
        });

        achados.Imagens.Should().Be(0);
        achados.Links.Should().Be(0);
        achados.Texto.Should().Contain("[imagem: logo]").And.Contain("clique").And.Contain("<b>negrito html</b>");
    }

    [Theory]
    [InlineData("https://exemplo.com", true)]
    [InlineData("http://exemplo.com", true)]
    [InlineData("mailto:alguem@exemplo.com", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("relativo/pagina", false)]
    public void SoHttpHttpsEMailto_Abrem(string url, bool abre) =>
        DocumentoDaNota.LinkAbre(url).Should().Be(abre);

    [Fact]
    public void Destaque_AcendeSoOBlocoQueCobreALinhaAlterada()
    {
        // §4.11: a linha que a IA mudou acende por 1,6 s. Com blocos de várias linhas (tabela,
        // código), o destaque tem de cair no bloco certo, e não no documento todo.
        string md = "intro\n\n- [ ] um\n- [ ] dois\n\n| a |\n|---|\n| b |";

        var destacados = NaJanela(dono =>
            DocumentoDaNota.Montar(md, dono, destacar: new HashSet<int> { 3, 7 }).Destacados
                .Select(e => (e.GetType().Name, Texto(e).Trim())).ToList());

        destacados.Should().BeEquivalentTo(new[] { ("Paragraph", "dois"), ("TableRow", "b") });
    }
}
