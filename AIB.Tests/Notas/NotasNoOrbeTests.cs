using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using AIB.Services;
using AIB.Ui;
using AIB.Views;
using FluentAssertions;
using Xunit;
using NotasService = AIB.Services.Notas;

namespace AIB.Tests.Notas;

/// <summary>
/// Ensaios de interface de Notas no orbe (§4.11 e A18): botão, menu, confirmação inline da
/// lixeira, janelas por nota, checkbox gravando em disco, esconder/restaurar com a barra e com
/// o orbe, pasta mandando e aviso de segredo cobrindo a linha flutuante.
/// Sempre em pasta temporária — nunca toca <c>~/.AIB</c>.
/// </summary>
public class NotasNoOrbeTests
{
    private const BindingFlags Privados = BindingFlags.NonPublic | BindingFlags.Instance;

    private static (string Raiz, NotasService Notas) NovaPasta()
    {
        string raiz = Path.Combine(Path.GetTempPath(), "aib-orbe-notas-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(raiz);
        return (raiz, new NotasService(raiz));
    }

    private static void Limpar(string raiz, NotasService? notas)
    {
        notas?.Dispose();
        try { Directory.Delete(raiz, recursive: true); } catch { }
    }

    private static List<T> AcharTodos<T>(DependencyObject raiz) where T : DependencyObject
    {
        var achados = new List<T>();
        void Visitar(DependencyObject d)
        {
            if (d is T alvo) achados.Add(alvo);

            if (d is Panel painel)
            {
                foreach (UIElement filho in painel.Children) Visitar(filho);
                return;
            }
            if (d is Decorator dec && dec.Child != null)
            {
                Visitar(dec.Child);
                return;
            }
            if (d is ContentControl cc && cc.Content is DependencyObject conteudo)
            {
                Visitar(conteudo);
                return;
            }

            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++) Visitar(VisualTreeHelper.GetChild(d, i));
        }
        Visitar(raiz);
        return achados;
    }

    private static void Clicar(Button botao) =>
        botao.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void SemNotas_BotaoNaoApareceMesmoComBarraAberta()
    {
        // Os ensaios antigos constroem new ShadowAssistantWindow() sem Notas. Sem o serviço,
        // o botão Notas não pode aparecer na linha flutuante.
        WpfHost.EmSta(() =>
        {
            WpfHost.GarantirRecursos();
            var orbe = new ShadowAssistantWindow();
            try
            {
                var botao = (Button)orbe.FindName("BotaoNotas");
                botao.Visibility.Should().Be(Visibility.Collapsed);

                orbe.AbrirBarra();
                botao.Visibility.Should().Be(Visibility.Collapsed);
            }
            finally
            {
                orbe.Close();
            }
        });
    }

    [Fact]
    public void Menu_ListaMaisRecentePrimeiro_EMostraVazioSemNotas()
    {
        // §4.11: sem notas o menu mostra "Nenhuma nota ainda."; com notas, ordena da mais recente
        // para a mais antiga.
        var (raiz, notas) = NovaPasta();
        try
        {
            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    ((Button)orbe.FindName("BotaoNotas")).Visibility.Should().Be(Visibility.Visible);

                    orbe.AbrirMenuNotas();
                    var lista = (StackPanel)orbe.FindName("ListaMenuNotas");
                    AcharTodos<TextBlock>(lista).Select(t => t.Text)
                        .Should().Contain("Nenhuma nota ainda.");

                    var antiga = notas.Gravar("Nota antiga", "texto 1");
                    var recente = notas.Gravar("Nota recente", "texto 2");
                    var baseUtc = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
                    File.SetLastWriteTimeUtc(Path.Combine(raiz, antiga.Id + ".md"), baseUtc);
                    File.SetLastWriteTimeUtc(Path.Combine(raiz, recente.Id + ".md"), baseUtc.AddMinutes(10));

                    orbe.AbrirMenuNotas();
                    var titulos = AcharTodos<Button>(lista)
                        .Where(b => b.ToolTip?.ToString() != "Apagar a nota")
                        .Select(b => AcharTodos<TextBlock>(b).First().Text)
                        .ToList();

                    titulos.Should().Equal("Nota recente", "Nota antiga");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void Lixeira_ConfirmaNoProprioItem_EApagaArquivoEFechaJanela()
    {
        // §4.11: clicar na lixeira troca o item por "Apagar <título>?" + Apagar/Cancelar;
        // confirmar chama Notas.Apagar, apaga o .md e fecha a janela da nota.
        var (raiz, notas) = NovaPasta();
        try
        {
            var criada = notas.Gravar("Lista de compras", "- [ ] Café");
            string caminho = Path.Combine(raiz, criada.Id + ".md");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var janela = orbe.AbrirNota(criada.Id);
                    janela.Should().NotBeNull();
                    janela!.IsVisible.Should().BeTrue();

                    orbe.AbrirMenuNotas();
                    var lista = (StackPanel)orbe.FindName("ListaMenuNotas");
                    var lixeira = AcharTodos<Button>(lista).Single(b => b.ToolTip?.ToString() == "Apagar a nota");
                    Clicar(lixeira);

                    // Ainda não apagou: trocou o item pela confirmação inline.
                    File.Exists(caminho).Should().BeTrue("lixeira pede confirmação antes de apagar");
                    var botoes = AcharTodos<Button>(lista);
                    botoes.Select(b => b.Content?.ToString()).Should().Contain("Apagar").And.Contain("Cancelar");

                    // Esc cancela a confirmação sem fechar o menu nem a barra.
                    orbe.TratarEscape().Should().BeTrue();
                    File.Exists(caminho).Should().BeTrue();
                    orbe.EmModoBarra.Should().BeTrue();

                    // Agora clica na lixeira de novo e confirma em Apagar.
                    lixeira = AcharTodos<Button>(lista).Single(b => b.ToolTip?.ToString() == "Apagar a nota");
                    Clicar(lixeira);
                    var confirmar = AcharTodos<Button>(lista).Single(b => b.Content?.ToString() == "Apagar");
                    Clicar(confirmar);

                    File.Exists(caminho).Should().BeFalse("confirmar apaga o arquivo no disco");
                    orbe.JanelasDeNota.Should().NotContainKey(criada.Id);
                    janela.IsVisible.Should().BeFalse();
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void NotaApagadaForaDoAib_FechaAJanelaENaoVoltaComABarra()
    {
        // A pasta manda: se o arquivo .md sumiu fora do AIB, o evento Mudou fecha a janela da nota
        // e a retira da lista de restauração.
        var (raiz, notas) = NovaPasta();
        try
        {
            var criada = notas.Gravar("Chamado 4821", "- [ ] Verificar link");
            string caminho = Path.Combine(raiz, criada.Id + ".md");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var janela = orbe.AbrirNota(criada.Id)!;
                    janela.IsVisible.Should().BeTrue();

                    File.Delete(caminho);
                    orbe.SincronizarNotas();

                    orbe.JanelasDeNota.Should().NotContainKey(criada.Id);
                    janela.IsVisible.Should().BeFalse();

                    orbe.FecharBarra();
                    orbe.AbrirBarra();
                    orbe.JanelasDeNota.Should().BeEmpty("nota apagada fora não volta ao reabrir a barra");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void EscolherNotaJaAberta_NaoDuplicaAJanela()
    {
        // §4.11: escolher no menu uma nota que já está aberta traz a mesma janela para a frente,
        // sem abrir segunda cópia.
        var (raiz, notas) = NovaPasta();
        try
        {
            var criada = notas.Gravar("Pendências", "- [ ] Item 1");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var primeira = orbe.AbrirNota(criada.Id);
                    var segunda = orbe.AbrirNota(criada.Id);

                    segunda.Should().BeSameAs(primeira);
                    orbe.JanelasDeNota.Should().ContainSingle();
                    orbe.NotasAbertas.Should().Equal(criada.Id);
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void CheckboxNaJanela_GravaMarcacaoNoDisco()
    {
        // §4.11: clicar na caixa de tarefa chama Notas.Marcar e grava [x] no arquivo .md.
        var (raiz, notas) = NovaPasta();
        try
        {
            string md = "## Hoje\n\n- [ ] Confirmar assentos M365\n- [ ] Revisar backup";
            var criada = notas.Gravar("Tarefas de hoje", md, "Bitrix24");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var janela = orbe.AbrirNota(criada.Id)!;

                    // Confere contrato de WindowChrome e janela sem barra de tarefas.
                    var chrome = WindowChrome.GetWindowChrome(janela);
                    chrome.Should().NotBeNull();
                    chrome!.CaptionHeight.Should().Be(40);
                    chrome.ResizeBorderThickness.Should().Be(new Thickness(6));
                    janela.Topmost.Should().BeTrue();
                    janela.ShowInTaskbar.Should().BeFalse();

                    var primeiroCheckbox = janela.CaixasDeTarefa.First();
                    primeiroCheckbox.Tag.Should().Be(2, "linha 2 em Nota.Texto (depois do título e linha em branco)");

                    // O clique de verdade troca o IsChecked antes do Click; aqui, igual.
                    primeiroCheckbox.IsChecked = true;
                    primeiroCheckbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                    var relida = notas.Ler(criada.Id)!;
                    relida.Texto.Split('\n')[2].Should().Be("- [x] Confirmar assentos M365");
                    relida.Texto.Split('\n')[3].Should().Be("- [ ] Revisar backup");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void BotaoPasta_FicaAEsquerdaDoX_EMostraOArquivoDaNota()
    {
        // Pedido de 04/12/2026: botão ao lado esquerdo do X que leva à pasta da nota. Mostra o
        // .md selecionado (dentro da raiz das notas), não só a pasta.
        var (raiz, notas) = NovaPasta();
        try
        {
            var criada = notas.Gravar("Plantão de hoje", "texto", "Bitrix24");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var janela = orbe.AbrirNota(criada.Id)!;
                    var mostrados = new List<string>();
                    janela.MostrarNaPasta = mostrados.Add;

                    var pasta = (System.Windows.Controls.Button)janela.FindName("BotaoPasta");
                    var fechar = (System.Windows.Controls.Button)janela.FindName("BotaoFechar");
                    Grid.GetColumn(pasta).Should().Be(Grid.GetColumn(fechar) - 1);
                    pasta.ToolTip.Should().Be("Mostrar na pasta");

                    pasta.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                    mostrados.Should().ContainSingle();
                    File.Exists(mostrados[0]).Should().BeTrue();
                    Path.GetDirectoryName(mostrados[0]).Should().Be(notas.Raiz);
                    janela.IsVisible.Should().BeTrue("mostrar a pasta não fecha a nota");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void FecharBarra_EscondeJanelas_EReabrirTrazSoAsQueNaoForamFechadasPeloX()
    {
        // §4.11 / A18: fechar a barra esconde as abertas e reabrir traz de volta na mesma ordem;
        // fechar pelo X tira da lista para não voltar com a barra.
        var (raiz, notas) = NovaPasta();
        try
        {
            var n1 = notas.Gravar("Nota 1", "- [ ] Um");
            var n2 = notas.Gravar("Nota 2", "- [ ] Dois");
            var n3 = notas.Gravar("Nota 3", "- [ ] Três");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var j1 = orbe.AbrirNota(n1.Id)!;
                    var j2 = orbe.AbrirNota(n2.Id)!;
                    var j3 = orbe.AbrirNota(n3.Id)!;

                    // Fecha a Nota 2 pelo botão X: não deve voltar quando a barra reabrir.
                    Clicar((Button)j2.FindName("BotaoFechar"));
                    j2.FechadaPeloUsuario.Should().BeTrue();
                    orbe.NotasAbertas.Should().Equal(n1.Id, n3.Id);

                    orbe.FecharBarra();
                    j1.IsVisible.Should().BeFalse();
                    j3.IsVisible.Should().BeFalse();

                    orbe.AbrirBarra();
                    orbe.NotasAbertas.Should().Equal(n1.Id, n3.Id);
                    orbe.JanelasDeNota.Should().ContainKey(n1.Id).And.ContainKey(n3.Id)
                        .And.NotContainKey(n2.Id);
                    orbe.JanelasDeNota[n1.Id].IsVisible.Should().BeTrue();
                    orbe.JanelasDeNota[n3.Id].IsVisible.Should().BeTrue();
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void AvisoDeSegredo_EscondeBotaoNotasEContador_EVoltaAoDesfazer()
    {
        // §4.10: o aviso de segredo ocupa a linha flutuante inteira (16..16) e esconde tanto o
        // botão Notas quanto o Contador enquanto está visível.
        var (raiz, notas) = NovaPasta();
        string cofreDir = Path.Combine(Path.GetTempPath(), "aib-cofre-nota-" + Guid.NewGuid().ToString("N"));
        try
        {
            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                typeof(ShadowAssistantWindow).GetProperty("CofreDaMensagem", Privados)!
                    .SetValue(orbe, new Cofre(cofreDir));
                try
                {
                    orbe.AbrirBarra();
                    orbe.MostrarTokens(new TokenReport(1000, 1000, 32000, 128000, 0, 0, 0));

                    var aviso = (TextBlock)orbe.FindName("AvisoDeSegredo");
                    var botaoNotas = (Button)orbe.FindName("BotaoNotas");
                    var contador = (TextBlock)orbe.FindName("Contador");

                    botaoNotas.Visibility.Should().Be(Visibility.Visible);
                    contador.Visibility.Should().Be(Visibility.Visible);
                    aviso.Visibility.Should().Be(Visibility.Collapsed);

                    ((TextBox)orbe.FindName("Campo")).Text = "chave sk-or-v1-abcdefghijklmnopqrstuvwxyz0123";
                    orbe.Enviar();

                    aviso.Visibility.Should().Be(Visibility.Visible);
                    botaoNotas.Visibility.Should().Be(Visibility.Collapsed);
                    contador.Visibility.Should().Be(Visibility.Collapsed);

                    // Mexer no texto desfaz o aviso e devolve os dois vizinhos.
                    ((TextBox)orbe.FindName("Campo")).Text = "texto comum";
                    aviso.Visibility.Should().Be(Visibility.Collapsed);
                    botaoNotas.Visibility.Should().Be(Visibility.Visible);
                    contador.Visibility.Should().Be(Visibility.Visible);
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
            try { Directory.Delete(cofreDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PontoDeNaoVista_ArrancaApagado_AcendeEmNotaNovaOuEditada_EApagaAoAbrir()
    {
        // Requisito 2: "visto" fica em memória; no arranque tudo conta como visto, nota nova ou
        // alterada acende o ponto lilás, e abrir a janela (ou ver a mudança na janela aberta) apaga.
        var (raiz, notas) = NovaPasta();
        try
        {
            notas.Gravar("Existente", "já estava aqui");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.AbrirBarra();
                    var ponto = (System.Windows.Shapes.Ellipse)orbe.FindName("PontoNotas");

                    orbe.TemNotaNaoVista.Should().BeFalse("tudo no arranque conta como visto");
                    ponto.Visibility.Should().Be(Visibility.Collapsed);

                    // Nova nota criada fora/pela IA: acende o ponto.
                    var nova = notas.Gravar("Nova tarefa", "- [ ] Fazer algo");
                    orbe.SincronizarNotas();

                    orbe.TemNotaNaoVista.Should().BeTrue();
                    ponto.Visibility.Should().Be(Visibility.Visible);

                    // Abrir a janela da nota marca como vista e apaga o ponto.
                    var janela = orbe.AbrirNota(nova.Id)!;
                    orbe.TemNotaNaoVista.Should().BeFalse();
                    ponto.Visibility.Should().Be(Visibility.Collapsed);

                    // Editar com a janela aberta: recarrega destacando a linha mudada e segue vista.
                    notas.Editar(nova.Id, "- [ ] Fazer algo", "- [x] Fazer algo");
                    orbe.SincronizarNotas();

                    janela.UltimasLinhasDestacadas.Should().Contain(0);
                    orbe.TemNotaNaoVista.Should().BeFalse("janela aberta já mostrou a mudança");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void Esc_ComMenuAberto_FechaSoOMenuEDeixaABarraAberta()
    {
        // §4.11: com o menu de notas aberto, Esc fecha só o menu; o segundo Esc fecha a barra.
        var (raiz, notas) = NovaPasta();
        try
        {
            notas.Gravar("Teste Esc", "- [ ] Item");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.Show();
                    orbe.AbrirBarra();
                    orbe.AbrirMenuNotas();
                    orbe.MenuNotasAberto.Should().BeTrue();

                    orbe.TratarEscape().Should().BeTrue();
                    orbe.MenuNotasAberto.Should().BeFalse("primeiro Esc fecha só o menu");
                    orbe.EmModoBarra.Should().BeTrue("a barra continua aberta");

                    orbe.TratarEscape().Should().BeTrue();
                    orbe.EmModoBarra.Should().BeFalse("segundo Esc fecha a barra");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public void EsconderEMostrarOrbe_EscondeETrazDeVoltaAsJanelasDeNota()
    {
        // Requisito 5: quando a conversa entra na tela (DeveAparecer falso), o App esconde o orbe;
        // as janelas de nota precisam sumir e voltar junto com ele.
        var (raiz, notas) = NovaPasta();
        try
        {
            var n1 = notas.Gravar("Nota com orbe", "- [ ] Conferir");

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                var orbe = new ShadowAssistantWindow { Notas = notas };
                try
                {
                    orbe.Show();
                    orbe.AbrirBarra();
                    var janela = orbe.AbrirNota(n1.Id)!;
                    janela.Owner.Should().BeSameAs(orbe, "com o orbe visível, Owner = orbe");
                    janela.IsVisible.Should().BeTrue();

                    orbe.Hide();
                    janela.IsVisible.Should().BeFalse("esconder o orbe leva a nota junto");

                    orbe.Show();
                    janela.IsVisible.Should().BeTrue("mostrar o orbe traz a nota de volta");
                }
                finally
                {
                    orbe.Close();
                }
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public async Task ToolRegistry_UsaInstanciaUnicaDeNotasPassadaNoConstrutor()
    {
        // Requisito 1: App passa a mesma instância de Notas ao ToolRegistry (sem quebrar quem
        // constrói new ToolRegistry() sem o parâmetro opcional).
        var (raiz, notas) = NovaPasta();
        try
        {
            var registry = new ToolRegistry(notas: notas);
            string resp = await registry.ExecuteToolAsync(
                Ferramentas.Nota,
                """{"action":"write","title":"Teste único","text":"- [ ] Item"}""",
                userLevel: 1);

            resp.Should().Contain("Nota criada");
            notas.Listar().Should().ContainSingle(n => n.Titulo == "Teste único");
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }

    [Fact]
    public async Task NotaNoTopo_AcompanhaUltimaJanelaVisivel_EFuncionaPeloToolRegistry()
    {
        // A ferramenta note (read/edit sem título) usa a última janela de nota ativada entre as
        // visíveis no orbe. Fechar a barra ou esconder o orbe limpa o topo; reabrir traz de volta.
        var (raiz, notas) = NovaPasta();
        try
        {
            var n1 = notas.Gravar("Nota A", "- [ ] Tarefa A");
            var n2 = notas.Gravar("Nota B", "- [ ] Tarefa B");

            ShadowAssistantWindow? orbe = null;
            var registry = new ToolRegistry(notas: notas)
            {
                NotaNoTopo = () => orbe?.NotaNoTopo
            };

            WpfHost.EmSta(() =>
            {
                WpfHost.GarantirRecursos();
                orbe = new ShadowAssistantWindow { Notas = notas };
                orbe.Show();
                orbe.AbrirBarra();
                orbe.NotaNoTopo.Should().BeNull("nenhuma janela aberta ainda");

                orbe.AbrirNota(n1.Id);
                orbe.NotaNoTopo.Should().Be(n1.Id);

                orbe.AbrirNota(n2.Id);
                orbe.NotaNoTopo.Should().Be(n2.Id);

                // Reabrir/trazer n1 para a frente promove n1 ao topo.
                orbe.AbrirNota(n1.Id);
                orbe.NotaNoTopo.Should().Be(n1.Id);
            });

            // Chamada da ferramenta vem fora da thread de UI (como no AgentLoop): não pode lançar.
            string lida = await registry.ExecuteToolAsync(Ferramentas.Nota, """{"action":"read"}""", userLevel: 1);
            lida.Should().Contain("# Nota A").And.Contain("- [ ] Tarefa A");

            WpfHost.EmSta(() =>
            {
                // Esconder o orbe esconde as janelas: deixa de haver janela visível no topo.
                orbe!.Hide();
                orbe.NotaNoTopo.Should().BeNull();
            });

            string erroEscondida = await registry.ExecuteToolAsync(Ferramentas.Nota, """{"action":"read"}""", userLevel: 1);
            erroEscondida.Should().StartWith("ERRO");

            WpfHost.EmSta(() =>
            {
                orbe!.Show();
                orbe.NotaNoTopo.Should().Be(n1.Id, "voltar o orbe devolve as janelas na mesma ordem");

                orbe.FecharBarra();
                orbe.NotaNoTopo.Should().BeNull("com a barra fechada nenhuma nota está na tela");

                orbe.Close();
            });
        }
        finally
        {
            Limpar(raiz, notas);
        }
    }
}
