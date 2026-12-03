using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIB.Services;
using FluentAssertions;
using Xunit;
using NotasService = AIB.Services.Notas;

namespace AIB.Tests.Notas;

/// <summary>
/// Pasta de notas em Markdown (<c>~/.AIB/notas</c>): gravação, substituição por título,
/// edição exata, marcação de tarefa, vigia da pasta, redação de segredos e concorrência.
/// Sempre em pasta temporária — nunca toca <c>~/.AIB</c>.
/// </summary>
public class NotasTests : IDisposable
{
    private readonly string _raiz = Path.Combine(Path.GetTempPath(), "aib-notas-" + Guid.NewGuid().ToString("N"));
    private readonly NotasService _notas;

    public NotasTests() => _notas = new NotasService(_raiz);

    public void Dispose()
    {
        _notas.Dispose();
        try { Directory.Delete(_raiz, recursive: true); } catch { }
    }

    [Fact]
    public void GravarEListar_DevolveMaisRecentePrimeiro()
    {
        // A fase 2 mostra as notas recém-mexidas no topo da lista; a ordem vem da última gravação.
        var antiga = _notas.Gravar("Reunião semanal", "- [ ] Revisar pauta", "conversa");
        var recente = _notas.Gravar("Tarefas de hoje", "- [ ] Ligar para o fornecedor", "e-mail");

        // Fixa timestamps distintos para não depender da granularidade do relógio do sistema.
        var baseUtc = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(_raiz, antiga.Id + ".md"), baseUtc);
        File.SetLastWriteTimeUtc(Path.Combine(_raiz, recente.Id + ".md"), baseUtc.AddMinutes(5));

        var lista = _notas.Listar();

        lista.Should().HaveCount(2);
        lista[0].Id.Should().Be(recente.Id);
        lista[0].Titulo.Should().Be("Tarefas de hoje");
        lista[0].Fonte.Should().Be("e-mail");
        lista[1].Id.Should().Be(antiga.Id);
        lista[1].Fonte.Should().Be("conversa");
    }

    [Fact]
    public void GravarComMesmoTitulo_SemCaixaAcentosOuEspacosExtras_SubstituiNotaExistente()
    {
        // Mesmo assunto = mesma nota: evita duplicar "Reunião de hoje" e "reuniao   de HOJE".
        var primeira = _notas.Gravar("Reunião de hoje", "- [ ] Item 1", "e-mail");
        var segunda = _notas.Gravar("  REUNIAO   de  HOJE ", "- [ ] Item 2", "Bitrix", out bool substituiu);

        substituiu.Should().BeTrue();
        segunda.Id.Should().Be(primeira.Id);
        _notas.Listar().Should().ContainSingle();

        var lida = _notas.Ler(primeira.Id);
        lida.Should().NotBeNull();
        lida!.Texto.Should().Be("- [ ] Item 2");
        lida.Fonte.Should().Be("Bitrix");
    }

    [Fact]
    public void Editar_TrocaExata_AtualizaApenasOTrechoPedido()
    {
        // Edição pontual evita reescrever a nota inteira e preserva o restante do documento.
        var criada = _notas.Gravar("Pendências", "- [ ] Enviar contrato\n- [ ] Checar boleto");

        var (editada, erro) = _notas.Editar(criada.Id, "- [ ] Enviar contrato", "- [x] Enviar contrato");

        erro.Should().BeNull();
        editada.Should().NotBeNull();
        editada!.Texto.Should().Be("- [x] Enviar contrato\n- [ ] Checar boleto");
        _notas.Ler(criada.Id)!.Texto.Should().Be("- [x] Enviar contrato\n- [ ] Checar boleto");
    }

    [Fact]
    public void Editar_TrechoAusenteOuDuplicado_FalhaSemGravar()
    {
        // Troca ambígua ou inexistente precisa falhar com mensagem clara e deixar o arquivo intacto.
        var criada = _notas.Gravar("Checklist", "- [ ] Revisar\n- [ ] Revisar\n- [ ] Publicar");
        string caminho = Path.Combine(_raiz, criada.Id + ".md");
        string antes = File.ReadAllText(caminho);

        var (notaAusente, erroAusente) = _notas.Editar(criada.Id, "não existe", "novo");
        notaAusente.Should().BeNull();
        erroAusente.Should().StartWith("ERRO").And.Contain("não encontrado");
        File.ReadAllText(caminho).Should().Be(antes, "falha de trecho ausente não pode tocar o disco");

        var (notaDuplicada, erroDuplicado) = _notas.Editar(criada.Id, "- [ ] Revisar", "- [x] Revisar");
        notaDuplicada.Should().BeNull();
        erroDuplicado.Should().StartWith("ERRO").And.Contain("mais de uma vez");
        File.ReadAllText(caminho).Should().Be(antes, "falha de trecho duplicado não pode tocar o disco");
    }

    [Fact]
    public void Apagar_RemoveArquivoDaPasta()
    {
        // Sem expiração: a nota só sai quando apagada explicitamente.
        var criada = _notas.Gravar("Temporária", "conteúdo");
        string caminho = Path.Combine(_raiz, criada.Id + ".md");
        File.Exists(caminho).Should().BeTrue();

        _notas.Apagar(criada.Id).Should().BeTrue();
        File.Exists(caminho).Should().BeFalse();
        _notas.Ler(criada.Id).Should().BeNull();
        _notas.Apagar(criada.Id).Should().BeFalse("apagar o que já saiu devolve falso");
    }

    [Fact]
    public async Task ArquivoCriadoEApagadoForaDaClasse_DisparaMudou()
    {
        // A pasta manda: a fase 2 precisa reagir quando o usuário cria ou apaga um .md no Explorer.
        var criou = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var apagou = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int fase = 0;

        _notas.Mudou += () =>
        {
            if (Volatile.Read(ref fase) == 1) criou.TrySetResult();
            else if (Volatile.Read(ref fase) == 2) apagou.TrySetResult();
        };

        string externo = Path.Combine(_raiz, "externa.md");

        Volatile.Write(ref fase, 1);
        File.WriteAllText(externo, "# Nota externa\n- [ ] Item vindo de fora");
        (await Task.WhenAny(criou.Task, Task.Delay(3000)))
            .Should().Be(criou.Task, "criar arquivo .md fora da classe deve disparar Mudou");

        _notas.Listar().Should().ContainSingle(n => n.Id == "externa" && n.Titulo == "Nota externa");

        Volatile.Write(ref fase, 2);
        File.Delete(externo);
        (await Task.WhenAny(apagou.Task, Task.Delay(3000)))
            .Should().Be(apagou.Task, "apagar arquivo .md fora da classe deve disparar Mudou");

        _notas.Listar().Should().BeEmpty();
    }

    [Fact]
    public void SegredoNoTextoETitulo_SaiRedigidoNoDisco()
    {
        // Conteúdo de e-mail pode ir para a nota, mas credencial nunca pode ficar em texto claro no disco.
        const string segredo = "sk-0123456789abcdef0123456789abcdef";
        const string senha = "password=S3nhaSuperSecreta!";

        var nota = _notas.Gravar(
            $"Acesso {segredo}",
            $"Chave do serviço: {segredo}\nConexão: {senha}\n- [ ] Trocar credencial",
            $"e-mail com {senha}");

        string noDisco = File.ReadAllText(Path.Combine(_raiz, nota.Id + ".md"));
        noDisco.Should().NotContain(segredo);
        noDisco.Should().NotContain("S3nhaSuperSecreta!");
        noDisco.Should().Contain(Segredos.Omitido);

        // Também na edição: um segredo inserido por Editar sai redigido antes de gravar.
        var (editada, erro) = _notas.Editar(nota.Id, "- [ ] Trocar credencial", $"- [ ] Usar token={segredo}");
        erro.Should().BeNull();
        editada!.Texto.Should().NotContain(segredo);
        File.ReadAllText(Path.Combine(_raiz, nota.Id + ".md")).Should().NotContain(segredo);
    }

    [Fact]
    public async Task EdicaoEMarcacaoConcorrentesNaMesmaNota_NaoPerdemNenhumaDasDuas()
    {
        // Cenário real da fase 2: usuário marca uma caixa enquanto a IA edita outro trecho da mesma
        // nota. O lock por nota + releitura dentro do lock + gravação atômica impedem perda.
        var inicial = string.Join('\n',
            Enumerable.Range(0, 12).Select(i => $"- [ ] Tarefa {i:D2}"));
        var nota = _notas.Gravar("Tarefas concorrentes", inicial);

        // Metade das tarefas é marcada por Marcar; a outra metade tem o texto editado por Editar,
        // em paralelo, inclusive por duas instâncias de Notas sobre a mesma pasta.
        using var segundaInstancia = new NotasService(_raiz);
        using var largada = new Barrier(12);

        var tarefas = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            largada.SignalAndWait();
            if (i % 2 == 0)
            {
                var (_, erro) = _notas.Marcar(nota.Id, i, feita: true);
                erro.Should().BeNull();
            }
            else
            {
                var (_, erro) = segundaInstancia.Editar(
                    nota.Id, $"- [ ] Tarefa {i:D2}", $"- [ ] Tarefa {i:D2} (editada)");
                erro.Should().BeNull();
            }
        })).ToArray();

        await Task.WhenAll(tarefas);

        var final = _notas.Ler(nota.Id);
        final.Should().NotBeNull();
        string[] linhas = final!.Texto.Split('\n');
        linhas.Should().HaveCount(12);

        for (int i = 0; i < 12; i++)
        {
            if (i % 2 == 0)
                linhas[i].Should().Be($"- [x] Tarefa {i:D2}", "nenhum check do usuário pode sumir");
            else
                linhas[i].Should().Be($"- [ ] Tarefa {i:D2} (editada)", "nenhuma edição da IA pode sumir");
        }
    }

    [Fact]
    public void TituloOuIdComCaminhoRelativo_NaoEscapaDaPasta()
    {
        // Um título vindo de e-mail ou página ("..\profile" ou "../../fora") não pode criar nem ler
        // arquivo fora de ~/.AIB/notas.
        string pai = Path.GetDirectoryName(_raiz)!;
        string alvoFora = Path.Combine(pai, "aib-nota-fuga-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(alvoFora, "segredo fora da pasta");
        try
        {
            var nota1 = _notas.Gravar(@"..\profile", "texto 1");
            var nota2 = _notas.Gravar("../../etc/passwd", "texto 2");
            var nota3 = _notas.Gravar("../../../", "texto 3");

            foreach (var n in new[] { nota1, nota2, nota3 })
            {
                n.Id.Should().NotContain("..").And.NotContain("/").And.NotContain("\\");
                string esperado = Path.GetFullPath(Path.Combine(_raiz, n.Id + ".md"));
                esperado.Should().StartWith(Path.GetFullPath(_raiz) + Path.DirectorySeparatorChar);
                File.Exists(esperado).Should().BeTrue();
            }

            string fugaRelativa = @"..\" + Path.GetFileNameWithoutExtension(alvoFora);
            _notas.Ler(fugaRelativa).Should().BeNull();
            _notas.Ler("../" + Path.GetFileNameWithoutExtension(alvoFora)).Should().BeNull();
            _notas.Apagar(fugaRelativa).Should().BeFalse();
            _notas.Editar(fugaRelativa, "segredo", "trocado").Erro.Should().StartWith("ERRO");
            _notas.Marcar(fugaRelativa, 0, true).Erro.Should().StartWith("ERRO");

            File.Exists(alvoFora).Should().BeTrue("arquivo fora da pasta jamais pode ser apagado");
            File.ReadAllText(alvoFora).Should().Be("segredo fora da pasta");
        }
        finally
        {
            try { File.Delete(alvoFora); } catch { }
        }
    }

    [Fact]
    public void Marcar_AlternaCaixaERecusaLinhaInvalidaSemGravar()
    {
        // A fase 2 usa Marcar quando o usuário clica numa caixa: precisa marcar/desmarcar com
        // precisão e recusar linha sem caixa ou fora do intervalo sem corromper o arquivo.
        var nota = _notas.Gravar("Lista", "Cabeçalho\n- [ ] Item 1\n  - [X] Subitem");
        string caminho = Path.Combine(_raiz, nota.Id + ".md");

        var (marcada, e1) = _notas.Marcar(nota.Id, 1, feita: true);
        e1.Should().BeNull();
        marcada!.Texto.Should().Be("Cabeçalho\n- [x] Item 1\n  - [X] Subitem");

        var (desmarcada, e2) = _notas.Marcar(nota.Id, 2, feita: false);
        e2.Should().BeNull();
        desmarcada!.Texto.Should().Be("Cabeçalho\n- [x] Item 1\n  - [ ] Subitem");

        string antes = File.ReadAllText(caminho);
        _notas.Marcar(nota.Id, 0, feita: true).Erro.Should().StartWith("ERRO");
        _notas.Marcar(nota.Id, 99, feita: true).Erro.Should().StartWith("ERRO");
        File.ReadAllText(caminho).Should().Be(antes);
    }

    [Fact]
    public void DadosProtegidos_LiberaLeituraDaPastaDeNotas()
    {
        // Notas da IA ficam em ~/.AIB/notas e não podem cair em Negado nem em Pergunta (cartão).
        string dadosFalsos = Path.Combine(_raiz, ".AIB");
        DadosProtegidos.Leitura(Path.Combine(dadosFalsos, "notas"), dadosFalsos).Should().Be(Acesso.Livre);
        DadosProtegidos.Leitura(Path.Combine(dadosFalsos, "notas", "tarefas.md"), dadosFalsos).Should().Be(Acesso.Livre);
    }
}
