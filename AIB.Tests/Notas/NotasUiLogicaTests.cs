using System;
using System.IO;
using System.Linq;
using System.Windows;
using AIB.Services;
using AIB.Views;
using FluentAssertions;
using Xunit;
using NotasService = AIB.Services.Notas;

namespace AIB.Tests.Notas;

/// <summary>
/// Funções puras da interface de notas no orbe (§4.11 e A18): regra do grupo de foco, cascata,
/// clamp na WorkArea, interpretador de Markdown com índice de linha compatível com
/// <see cref="NotasService.Marcar"/> e dif de linhas alteradas.
/// </summary>
public class NotasUiLogicaTests
{
    private static readonly Rect Area1080 = new(0, 0, 1920, 1040);
    private static readonly Rect Barra1080 = new(600, 943, 720, 52);

    // ── Regra do grupo (A18) ─────────────────────────────────────────────

    [Fact]
    public void GrupoA18_NenhumaJanelaAtiva_FechaABarra()
    {
        // A18: clicar fora do orbe e de todas as janelas de nota deixa todas inativas e fecha a barra.
        ShadowAssistantWindow.PerdeuFoco(ativa: false, new[] { false, false })
            .Should().BeTrue();
        ShadowAssistantWindow.PerdeuFoco(ativa: false, Array.Empty<bool>())
            .Should().BeTrue();
    }

    [Fact]
    public void GrupoA18_NotaOuBarraAtiva_NaoFechaABarra()
    {
        // A18: ativar uma JanelaDaNota dispara Deactivated no orbe, mas a nota pertence ao grupo
        // e não pode fechar a barra.
        ShadowAssistantWindow.PerdeuFoco(ativa: false, new[] { false, true })
            .Should().BeFalse("uma nota do grupo está ativa");
        ShadowAssistantWindow.PerdeuFoco(ativa: true, new[] { false, false })
            .Should().BeFalse("a própria barra está ativa");
    }

    // ── Cascata e WorkArea ───────────────────────────────────────────────

    [Fact]
    public void PosicaoInicial_PrimeiraNotaADireitaDaBarra_ESeguintesEmCascataDe28()
    {
        // §4.11: 440×480 à direita da barra com base alinhada; as seguintes abrem em cascata de 28
        // para cima e para a esquerda, evitando empilhar exatamente no mesmo ponto.
        var primeira = NotaGeometria.PosicaoInicial(Barra1080, Area1080, indiceCascata: 0);
        var segunda = NotaGeometria.PosicaoInicial(Barra1080, Area1080, indiceCascata: 1);
        var terceira = NotaGeometria.PosicaoInicial(Barra1080, Area1080, indiceCascata: 2);

        primeira.Width.Should().Be(440);
        primeira.Height.Should().Be(480);
        primeira.Left.Should().Be(Barra1080.Right + NotaGeometria.FolgaDaBarra);
        primeira.Bottom.Should().Be(Barra1080.Bottom);

        segunda.Left.Should().Be(primeira.Left - NotaGeometria.PassoCascata);
        segunda.Top.Should().Be(primeira.Top - NotaGeometria.PassoCascata);
        terceira.Left.Should().Be(segunda.Left - NotaGeometria.PassoCascata);
        terceira.Top.Should().Be(segunda.Top - NotaGeometria.PassoCascata);
    }

    [Fact]
    public void Limitar_PuxaJanelaForaDaTelaERespeitaMinimoDe320Por240()
    {
        // Monitor desconectado ou DPI alterado podem deixar a posição lembrada fora da WorkArea.
        // Ao reabrir, a janela volta inteira para dentro da área útil e nunca encolhe abaixo de 320×240.
        var areaDeslocada = new Rect(100, 40, 1280, 720);

        var foraDireitaBaixo = NotaGeometria.Limitar(new Rect(2000, 1500, 440, 480), areaDeslocada);
        foraDireitaBaixo.Right.Should().Be(areaDeslocada.Right);
        foraDireitaBaixo.Bottom.Should().Be(areaDeslocada.Bottom);

        var foraEsquerdaCima = NotaGeometria.Limitar(new Rect(-200, -100, 200, 150), areaDeslocada);
        foraEsquerdaCima.Left.Should().Be(areaDeslocada.Left);
        foraEsquerdaCima.Top.Should().Be(areaDeslocada.Top);
        foraEsquerdaCima.Width.Should().Be(NotaGeometria.LarguraMinima);
        foraEsquerdaCima.Height.Should().Be(NotaGeometria.AlturaMinima);

        var maiorQueTela = NotaGeometria.Limitar(new Rect(0, 0, 2000, 1200), areaDeslocada);
        maiorQueTela.Width.Should().Be(areaDeslocada.Width);
        maiorQueTela.Height.Should().Be(areaDeslocada.Height);
        maiorQueTela.Left.Should().Be(areaDeslocada.Left);
        maiorQueTela.Top.Should().Be(areaDeslocada.Top);
    }

    // ── Markdown e índice de linha do checkbox ───────────────────────────

    [Fact]
    public void Markdown_IndiceDeLinhaDoCheckbox_BateComNotasMarcar_ComSecaoListaEBrancosAntes()
    {
        // Se o parser contar só os blocos renderizados (pulando linhas em branco) em vez do índice
        // real em Nota.Texto, clicar numa caixa depois de uma seção ou linha em branco marca a
        // linha errada (ou falha com erro de linha sem checkbox).
        string md = string.Join('\n', new[]
        {
            "## Resumo",                                         // 0
            "Parágrafo com **negrito** e `codigo`.",             // 1
            "",                                                  // 2 (em branco)
            "- Item comum de lista",                             // 3
            "",                                                  // 4 (em branco)
            "## Vencem hoje",                                    // 5
            "- [ ] Autorizar troca do roteador — **até 12:00**", // 6
            "- [x] Revisar relatório `FortiAnalyzer`"            // 7
        });

        var blocos = NotaMarkdown.Analisar(md);

        blocos.Select(b => (b.Linha, b.Tipo)).Should().Equal(
            (0, TipoBlocoNota.Secao),
            (1, TipoBlocoNota.Paragrafo),
            (3, TipoBlocoNota.ItemLista),
            (5, TipoBlocoNota.Secao),
            (6, TipoBlocoNota.Tarefa),
            (7, TipoBlocoNota.Tarefa));

        // Confere inlines em parágrafo e tarefa.
        blocos[1].Trechos.Should().Equal(
            new TrechoNota(TipoTrechoNota.Texto, "Parágrafo com "),
            new TrechoNota(TipoTrechoNota.Negrito, "negrito"),
            new TrechoNota(TipoTrechoNota.Texto, " e "),
            new TrechoNota(TipoTrechoNota.Codigo, "codigo"),
            new TrechoNota(TipoTrechoNota.Texto, "."));

        var tarefaAberta = blocos.Single(b => b.Linha == 6);
        var tarefaFeita = blocos.Single(b => b.Linha == 7);
        tarefaAberta.Feita.Should().BeFalse();
        tarefaFeita.Feita.Should().BeTrue();

        // Prova real contra Notas.Marcar em pasta temporária.
        string raiz = Path.Combine(Path.GetTempPath(), "aib-md-nota-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var notas = new NotasService(raiz);
            var salva = notas.Gravar("Tarefas", md, "Bitrix24");

            var (marcada, erro) = notas.Marcar(salva.Id, tarefaAberta.Linha, feita: true);
            erro.Should().BeNull();
            marcada!.Texto.Split('\n')[6].Should().StartWith("- [x] Autorizar troca");
            marcada.Texto.Split('\n')[7].Should().StartWith("- [x] Revisar relatório");
        }
        finally
        {
            try { Directory.Delete(raiz, recursive: true); } catch { }
        }
    }

    // ── Linhas que mudaram ───────────────────────────────────────────────

    [Fact]
    public void LinhasAlteradas_DestacaSoOQueMudouOuEntrou_SemAcenderRestanteAposInsercao()
    {
        // Quando a IA edita uma linha ou insere uma tarefa no meio, só as linhas novas/alteradas
        // devem acender em lilás por 1,6 s — nunca o documento inteiro abaixo da inserção.
        string antes = string.Join('\n', new[]
        {
            "## Hoje",
            "- [ ] Tarefa A",
            "- [ ] Tarefa B",
            "- [ ] Tarefa C"
        });

        string depois = string.Join('\n', new[]
        {
            "## Hoje",
            "- [ ] Tarefa nova inserida",
            "- [ ] Tarefa A",
            "- [x] Tarefa B",
            "- [ ] Tarefa C"
        });

        var alteradas = NotaMarkdown.LinhasAlteradas(antes, depois);

        alteradas.Should().BeEquivalentTo(new[] { 1, 3 });
        NotaMarkdown.LinhasAlteradas(antes, antes).Should().BeEmpty("texto igual não destaca nada");
        NotaMarkdown.LinhasAlteradas(null, depois).Should().BeEmpty("abertura inicial não pisca destaque");
    }

    [Fact]
    public void FormatarHoraEMeta_TrazemHoraFonteEAvisoLocal()
    {
        // §4.11: a linha de meta mostra hora, fonte e o lembrete de que marcar ali é local.
        var agora = new DateTime(2026, 12, 3, 14, 0, 0, DateTimeKind.Local);
        var hojeUtc = new DateTime(2026, 12, 3, 11, 32, 0, DateTimeKind.Local).ToUniversalTime();
        var ontemUtc = new DateTime(2026, 12, 2, 16, 40, 0, DateTimeKind.Local).ToUniversalTime();

        NotaMarkdown.FormatarHora(hojeUtc, agora).Should().Be("11:32");
        NotaMarkdown.FormatarHora(ontemUtc, agora).Should().Be("ontem 16:40");

        var nota = new Nota("tarefas", "Tarefas", "Bitrix24", "- [ ] Item", hojeUtc);
        NotaMarkdown.MontarMeta(nota, agora)
            .Should().Contain("11:32")
            .And.Contain("Bitrix24")
            .And.Contain("marcar aqui não altera a fonte");
    }
}
