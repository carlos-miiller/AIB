using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIB.Services;
using AIB.Services.Ai;
using AIB.Services.Mail;
using FluentAssertions;
using MimeKit;
using OpenAI.Chat;
using Xunit;

namespace AIB.Tests
{
    /// <summary>
    /// O vigia de e-mail — ideias_futuras/07, o funil, a rajada e o digest.
    /// <para>
    /// Tudo aqui é sobre o que acontece SEM ninguém olhando: o vigia roda com a janela fechada,
    /// e é a única parte do programa que vê conteúdo de e-mail. Os erros dele são caros porque
    /// são invisíveis — uma mensagem descartada por engano não aparece em lugar nenhum, e o
    /// produto inteiro se apoia no número de descartados ser confiável.
    /// </para>
    /// </summary>
    public class VigiaDeEmailTests
    {
        /// <summary>A fabrica montada pelo ultimo MontarCompleto. Serve so aos ensaios.</summary>
        private static FabricaFixa? UltimaFabrica;

        /// <summary>
        /// Uma mensagem de andaime. Cada uma nasce na PRÓPRIA conversa por padrão.
        /// <para>
        /// Antes todas carregavam o ThreadId fixo <c>"thr"</c>, o que dizia que "Contrato",
        /// "Newsletter" e "Promo" eram respostas umas das outras. Passou despercebido enquanto a
        /// lista era por mensagem; quando ela passou a ser por CONVERSA, as três viraram um item
        /// só e o ensaio quebrou — o andaime é que estava errado, não o agrupamento.
        /// </para>
        /// <para>
        /// Quem precisar de duas mensagens na MESMA conversa passa o mesmo <paramref name="thread"/>.
        /// </para>
        /// </summary>
        private static MensagemDeEmail Msg(
            uint uid = 1, string de = "ana@empresa.com", string assunto = "assunto",
            bool direto = true, bool importante = false, string[]? rotulos = null,
            DateTime? quando = null, string corpo = "", bool emMassa = false,
            string? thread = null)
            => new(uid, thread ?? $"thr{uid}", de, "Ana", assunto, quando ?? DateTime.UtcNow,
                   direto, importante, rotulos ?? Array.Empty<string>(), true, corpo, emMassa);

        /// <summary>Um cabeçalho com os headers pedidos, como o FETCH devolveria.</summary>
        private static HeaderList Cabecalho(params (string Nome, string Valor)[] campos)
        {
            var lista = new HeaderList();
            foreach (var (nome, valor) in campos) lista.Add(nome, valor);
            return lista;
        }

        // ─────────────────────────────────────────────────────────────────
        // regras.md
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void ORegrasMd_LE_AsFontesDeAlerta()
        {
            var regras = RegrasDoVigia.Interpretar(new[]
            {
                "# fontes de alerta",
                "firewall@empresa.com.br   → rajada a partir de 3 em 30 min",
                "nobreak@empresa.com.br    -> rajada a partir de 2 em 15 min"
            });

            regras.Fontes.Should().HaveCount(2);
            regras.Fonte("firewall@empresa.com.br")!.Minimo.Should().Be(3);
            regras.Fonte("firewall@empresa.com.br")!.Janela.Should().Be(TimeSpan.FromMinutes(30));
            regras.Fonte("NOBREAK@EMPRESA.COM.BR")!.Minimo.Should().Be(2);
        }

        [Fact]
        public void LinhaTORTA_NaoCALA_AsOutras()
        {
            // É um arquivo que o usuário edita à mão. Um erro de digitação numa linha não pode
            // fazer o vigia esquecer as fontes de alerta que estavam certas.
            var regras = RegrasDoVigia.Interpretar(new[]
            {
                "isto não é uma regra",
                "sem-arroba → rajada a partir de 3 em 30 min",
                "firewall@empresa.com.br → rajada a partir de 3 em 30 min",
                "outro@x.com → alguma outra coisa"
            });

            regras.Fontes.Should().HaveCount(1);
            regras.Fonte("firewall@empresa.com.br").Should().NotBeNull();
        }

        [Fact]
        public void JanelaEmHORAS_TambemVale()
        {
            RegrasDoVigia.Interpretar(new[] { "x@y.com → rajada a partir de 5 em 2 horas" })
                .Fonte("x@y.com")!.Janela.Should().Be(TimeSpan.FromHours(2));
        }

        // ─────────────────────────────────────────────────────────────────
        // Degraus 0 e 1
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void OGmailJaClassificou_EIssoBASTA()
        {
            // Degrau 0: as categorias saem calculadas do servidor, de graça. Não há por que
            // reimplementar heurística de newsletter.
            FiltroDeTriagem.Avaliar(
                Msg(rotulos: new[] { "CATEGORY_PROMOTIONS" }, direto: false),
                RegrasDoVigia.Vazias).Sobe.Should().BeFalse();
        }

        [Fact]
        public void MarcadaComoImportante_SOBE_MesmoEmCopia()
        {
            FiltroDeTriagem.Avaliar(
                Msg(importante: true, direto: false, rotulos: new[] { "CATEGORY_UPDATES" }),
                RegrasDoVigia.Vazias).Sobe.Should().BeTrue("o Google já disse que importa");
        }

        [Fact]
        public void FonteDeAlerta_NUNCA_ECortadaPelaForma()
        {
            // O firewall manda de noreply@, automático e repetitivo — tudo o que os filtros
            // baratos matam. Foi a coisa mais urgente do dia 01/09.
            var regras = RegrasDoVigia.Interpretar(
                new[] { "firewall@empresa.com.br → rajada a partir de 3 em 30 min" });

            FiltroDeTriagem.Avaliar(
                Msg(de: "firewall@empresa.com.br", direto: false,
                    rotulos: new[] { "CATEGORY_UPDATES" }),
                regras).Sobe.Should().BeTrue();
        }

        [Fact]
        public void EmCopiaEDeRobo_CAI()
        {
            FiltroDeTriagem.Avaliar(Msg(de: "noreply@loja.com", direto: false), RegrasDoVigia.Vazias)
                .Sobe.Should().BeFalse();
        }

        [Fact]
        public void NaDUVIDA_SOBE()
        {
            // Regra 5 do vigia. Um e-mail chato subindo custa três segundos; um importante
            // sumindo custa o que já se perde hoje — e some sem aparecer em lugar nenhum.
            FiltroDeTriagem.Avaliar(Msg(de: "pessoa@parceiro.com", direto: false), RegrasDoVigia.Vazias)
                .Sobe.Should().BeTrue();
        }

        [Fact]
        public void DominioChamadoNoreply_NaoTornaTudoAutomatico()
        {
            // A checagem é da parte ANTES do arroba. Um domínio "noreply.com.br" não faz de
            // toda pessoa que escreve de lá um robô.
            FiltroDeTriagem.EhAutomatico("carlos@noreply.com.br").Should().BeFalse();
            FiltroDeTriagem.EhAutomatico("no-reply@empresa.com").Should().BeTrue();
        }

        // ─────────────────────────────────────────────────────────────────
        // Rajada
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void DozeEmQuarentaMinutos_EUmIncidente()
        {
            var regras = RegrasDoVigia.Interpretar(
                new[] { "firewall@empresa.com.br → rajada a partir de 3 em 30 min" });

            var inicio = new DateTime(2026, 9, 4, 9, 14, 0, DateTimeKind.Utc);
            var alertas = Enumerable.Range(0, 12)
                .Select(i => Msg(uid: (uint)i, de: "firewall@empresa.com.br",
                                 assunto: $"WAN2 perda {i}", quando: inicio.AddMinutes(i * 2)))
                .ToList();

            var rajadas = DetectorDeRajada.Encontrar(alertas, regras);

            rajadas.Should().HaveCount(1);
            rajadas[0].Quantas.Should().BeGreaterThanOrEqualTo(3);
            rajadas[0].Assuntos.Should().NotBeEmpty("o modelo escreve por cima destes fatos");
        }

        [Fact]
        public void AsMESMAS_Espalhadas_NaoSaoRajada()
        {
            // O sinal não está em nenhuma mensagem: está no volume E no ritmo. Seis alertas em
            // seis horas é a vida normal de um firewall.
            var regras = RegrasDoVigia.Interpretar(
                new[] { "firewall@empresa.com.br → rajada a partir de 3 em 30 min" });

            var inicio = new DateTime(2026, 9, 4, 8, 0, 0, DateTimeKind.Utc);
            var espalhados = Enumerable.Range(0, 6)
                .Select(i => Msg(uid: (uint)i, de: "firewall@empresa.com.br",
                                 quando: inicio.AddHours(i)))
                .ToList();

            DetectorDeRajada.Encontrar(espalhados, regras).Should().BeEmpty();
        }

        [Fact]
        public void RemetenteNaoDECLARADO_NaoViraRajada()
        {
            // Quem decide o que é fonte de alerta é o usuário, no regras.md. Sem isso, uma
            // newsletter diária viraria incidente.
            var muitas = Enumerable.Range(0, 20)
                .Select(i => Msg(uid: (uint)i, de: "news@site.com",
                                 quando: DateTime.UtcNow.AddMinutes(i)))
                .ToList();

            DetectorDeRajada.Encontrar(muitas, RegrasDoVigia.Vazias).Should().BeEmpty();
        }

        // ─────────────────────────────────────────────────────────────────
        // O que o modelo devolve
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void JSON_LimpoEInterpretado()
        {
            var v = TriadorDeEmail.Interpretar(
                """[{"uid":91043,"urgencia":"maxima","resumo":"assinar o aditivo até 18h"}]""");

            v.Should().HaveCount(1);
            v[0].Uid.Should().Be(91043);
            v[0].Urgencia.Should().Be(MailUrgency.Maxima);
            v[0].Resumo.Should().Contain("aditivo");
        }

        [Fact]
        public void CercaDeCodigo_EFraseDeApresentacao_NaoAtrapalham()
        {
            // O modelo faz isso o tempo todo, por mais claro que o prompt seja.
            var v = TriadorDeEmail.Interpretar(
                "Claro! Aqui está:\n```json\n[{\"uid\":\"7\",\"urgencia\":\"MÉDIA\",\"resumo\":\"responder\"}]\n```");

            v.Should().HaveCount(1);
            v[0].Uid.Should().Be(7, "uid como texto ainda é um uid");
            v[0].Urgencia.Should().Be(MailUrgency.Media);
        }

        [Fact]
        public void UrgenciaINVENTADA_ViraMEDIA_NaoBaixa()
        {
            // Regra 5 de novo: na dúvida, sinaliza. Cair para baixa esconderia a mensagem no
            // fim da lista por causa de uma palavra que o modelo escolheu mal.
            TriadorDeEmail.Nivel("crítica-total").Should().Be(MailUrgency.Media);
            TriadorDeEmail.Nivel("").Should().Be(MailUrgency.Media);
            TriadorDeEmail.Nivel("urgente").Should().Be(MailUrgency.Maxima);
            TriadorDeEmail.Nivel("informativo").Should().Be(MailUrgency.Baixa);
        }

        [Fact]
        public void RespostaIMPRESTAVEL_DevolveVazio_NaoChuta()
        {
            TriadorDeEmail.Interpretar("desculpe, não consegui").Should().BeEmpty();
            TriadorDeEmail.Interpretar("[isto não é json").Should().BeEmpty();
            TriadorDeEmail.Interpretar(null).Should().BeEmpty();
        }

        [Fact]
        public void OPromptNaoLEVA_MaisDoQuePrecisa()
        {
            // O corpo desce truncado, e nada além do que o modelo precisa para decidir. Um lote
            // com trinta mensagens inteiras passaria de vinte mil tokens de prefill.
            string texto = TriadorDeEmail.Montar(new[]
            {
                Msg(uid: 5, assunto: "Contrato", corpo: "precisa da sua assinatura")
            });

            texto.Should().Contain("[5]").And.Contain("Contrato").And.Contain("assinatura");
        }

        [Fact]
        public void OCorpoDESCE_Truncado()
        {
            string longo = new string('x', 5000);
            string curto = MensagemDeEmail.Encurtar(longo);

            curto.Length.Should().BeLessThan(longo.Length);
            curto.Should().EndWith("…");
        }

        [Fact]
        public void HTML_PerdeAsTags_AntesDeIrAoModelo()
        {
            MailKitMailService.SemMarcacao("<p>oi <b>Carlo</b></p>")
                .Should().Be("oi Carlo");
        }

        // ─────────────────────────────────────────────────────────────────
        // Agenda
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void AntesDoPrimeiroHorario_NaoRodaNada()
        {
            // Às 7h da manhã não há digest atrasado a recuperar: o dia não começou, e disparar
            // agora mostraria a caixa de ontem como novidade.
            AgendaDoVigia.HoraDoDigest(new DateTime(2026, 9, 4, 7, 0, 0), null)
                .Should().BeFalse();
        }

        [Fact]
        public void LigarOComputadorTARDE_NaoPERDE_ODigestDaManha()
        {
            // A comparação é "passou do horário e ainda não rodou depois dele", não "o relógio
            // marca exatamente 8:25". Máquina suspensa, desligada ou um minuto perdido pelo
            // laço não podem custar o dia inteiro.
            AgendaDoVigia.HoraDoDigest(new DateTime(2026, 9, 4, 10, 30, 0), null)
                .Should().BeTrue();
        }

        [Fact]
        public void JaRODOU_DepoisDoHorario_NaoRepete()
        {
            var agora = new DateTime(2026, 9, 4, 10, 30, 0);
            var rodou = new DateTime(2026, 9, 4, 9, 0, 0);

            AgendaDoVigia.HoraDoDigest(agora, rodou).Should().BeFalse();
        }

        [Fact]
        public void OHorarioSEGUINTE_DISPARA_DeNovo()
        {
            var rodouDeManha = new DateTime(2026, 9, 4, 8, 30, 0);

            AgendaDoVigia.HoraDoDigest(new DateTime(2026, 9, 4, 12, 56, 0), rodouDeManha)
                .Should().BeTrue();
        }

        [Fact]
        public void ASondagemRespeita_OIntervalo()
        {
            var agora = new DateTime(2026, 9, 4, 10, 0, 0);

            AgendaDoVigia.HoraDaSondagem(agora, agora.AddMinutes(-5)).Should().BeFalse();
            AgendaDoVigia.HoraDaSondagem(agora, agora.AddMinutes(-21)).Should().BeTrue();
            AgendaDoVigia.HoraDaSondagem(agora, null).Should().BeTrue();
        }

        // ─────────────────────────────────────────────────────────────────
        // O laço inteiro
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ODigest_LE_TRIA_ENTREGA()
        {
            var (vigia, _) = Montar(
                lidas: new[]
                {
                    Msg(uid: 1, assunto: "Contrato Vertex", corpo: "assinar até 18h"),
                    Msg(uid: 2, de: "noreply@loja.com", assunto: "Promoção", direto: false)
                },
                resposta: """[{"uid":1,"urgencia":"maxima","resumo":"assinar o aditivo até 18h"}]""");

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            digesto.Lidas.Should().Be(2);
            digesto.Itens.Should().HaveCount(1);
            digesto.Itens[0].Urgency.Should().Be(MailUrgency.Maxima);
            digesto.Descartadas.Should().HaveCount(1, "a promoção caiu, e o porquê fica registrado");
            digesto.Descartadas[0].Motivo.Should().NotBeNullOrWhiteSpace();
        }

        [Fact]
        public async Task MensagemSEM_Veredito_NaoSOME_DaTela()
        {
            // O modelo esquecer uma linha do JSON não pode ser o mesmo que a mensagem não
            // existir: é exatamente o falso negativo invisível que a regra 5 proíbe.
            var (vigia, _) = Montar(
                lidas: new[] { Msg(uid: 1, assunto: "A"), Msg(uid: 2, assunto: "B") },
                resposta: """[{"uid":1,"urgencia":"baixa","resumo":"nada urgente"}]""");

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            // A "A" saiu da tela porque o modelo disse baixa; a "B", que ele esqueceu, entra
            // com o resumo de codigo e urgencia media. Esquecer uma linha do JSON nao pode
            // equivaler a mensagem nao existir.
            digesto.Itens.Should().ContainSingle(i => i.Name == "B");
        }

        [Fact]
        public async Task ModeloFORA_DoAr_NaoAPAGA_ACaixaDaTela()
        {
            var (vigia, _) = Montar(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: null,
                modeloQuebra: true);

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            digesto.Itens.Should().HaveCount(1, "sem modelo, ainda dá para dizer o que chegou");
            digesto.Itens[0].Urgency.Should().Be(MailUrgency.Media);
        }

        [Fact]
        public async Task ASondagem_NaoACORDA_OModelo()
        {
            // No estado estável ela não encontra nada, e é por isso que ela é barata. Acordar o
            // 9B de vinte em vinte minutos deixaria a máquina ocupada o dia inteiro à toa.
            var (vigia, provider) = Montar(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: """[{"uid":1,"urgencia":"maxima","resumo":"x"}]""");

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            provider.Chamadas.Should().Be(0);
            vigia.DigestosFeitos.Should().Be(0);
        }

        [Fact]
        public async Task ChaveDESLIGADA_NaoLE_Nada()
        {
            // A triagem é opt-in. Ninguém ganha um programa lendo o próprio e-mail por ter
            // atualizado a versão.
            var (vigia, provider, email) = MontarCompleto(
                triagemLigada: false,
                lidas: new[] { Msg(uid: 1) },
                resposta: "[]");

            await vigia.BaterAsync();

            email.Chamadas.Should().Be(0);
            provider.Chamadas.Should().Be(0);
        }

        [Fact]
        public void AFraseDoShadow_SAI_DoCodigo_NaoDoModelo()
        {
            // Os números são exatos porque não passaram pelo modelo. Se o 9B alucinar, alucina
            // no resumo de uma mensagem, não na contagem que abre o aviso.
            var digesto = new DigestoDeEmail(
                new[]
                {
                    new MailSummary("a", "b", MailUrgency.Maxima),
                    new MailSummary("c", "d", MailUrgency.Baixa)
                },
                Lidas: 34, Array.Empty<Descartada>(), Array.Empty<Rajada>(), DateTime.UtcNow);

            digesto.Frase().Should().Contain("34").And.Contain("1 precisa");
        }

        [Fact]
        public void ComRAJADA_AFraseFALA_DoIncidente()
        {
            var digesto = new DigestoDeEmail(
                Array.Empty<MailSummary>(), 12, Array.Empty<Descartada>(),
                new[]
                {
                    new Rajada("firewall@x.com", "Firewall", 12,
                               new DateTime(2026, 9, 4, 9, 14, 0, DateTimeKind.Utc),
                               new DateTime(2026, 9, 4, 10, 1, 0, DateTimeKind.Utc),
                               Array.Empty<string>())
                },
                DateTime.UtcNow);

            digesto.Frase().Should().Contain("12 alertas").And.Contain("Firewall");
        }

        // ─────────────────────────────────────────────────────────────────
        // Conversas vigiadas
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void ResponderUmaConversa_ACOLOCA_SobVigia()
        {
            // Quem responde geralmente espera retorno. Detectar isso e IMAP puro — mensagem na
            // pasta de enviados com a mesma X-GM-THRID —, e por isso nao passa por modelo
            // nenhum: a decisao de interromper fica inteira na parte que nao alucina.
            var agora = new DateTime(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);

            var vigias = VigiasDoEmail.Atualizar(
                Array.Empty<VigiaDeThread>(),
                new[] { new ThreadRespondida("17ab", agora.AddHours(-2)) },
                agora);

            vigias.Should().HaveCount(1);
            vigias[0].Thrid.Should().Be("17ab");
            vigias[0].Ate.Should().BeAfter(agora);
            vigias[0].Porque.Should().NotBeNullOrWhiteSpace("o arquivo tem de ser auditavel");
        }

        [Fact]
        public void VigiaVENCIDA_FICA_AteVoceDecidir_MasNaoAbreOFunil()
        {
            // Decisão do usuário (16/10/2026): a conversa que venceu sem resposta continua em
            // "Aguardando retorno", em vermelho, até ele estender ou dispensar. Antes ela morria
            // sozinha — e a proposta sem resposta sumia sem ninguém notar.
            var agora = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);

            var velha = new VigiaDeThread
            {
                Thrid = "antiga",
                RespondidaEm = new DateTime(2026, 9, 3, 0, 0, 0, DateTimeKind.Utc),
                Ate = new DateTime(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc)
            };

            var vigias = VigiasDoEmail.Atualizar(new[] { velha }, Array.Empty<ThreadRespondida>(), agora);

            vigias.Should().ContainSingle();
            vigias[0].Ativa(agora).Should().BeFalse("vencida não fura mais o filtro");
        }

        [Fact]
        public void AMesmaMensagemRELIDA_NaoDESFAZ_OQueVoceDecidiu()
        {
            // A pasta de enviados é relida a cada passada. Antes, cada releitura regravava a
            // vigia do zero — o "+7 dias" e o "Parar de vigiar" durariam vinte minutos.
            var agora = new DateTime(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);
            var enviada = agora.AddDays(-2);

            var parada = new VigiaDeThread
            {
                Thrid = "17ab", RespondidaEm = enviada, Ate = enviada.AddDays(14), Parada = true
            };

            var vigias = VigiasDoEmail.Atualizar(
                new[] { parada }, new[] { new ThreadRespondida("17ab", enviada) }, agora);

            vigias.Should().ContainSingle();
            vigias[0].Parada.Should().BeTrue();
            vigias[0].Ate.Should().Be(enviada.AddDays(14));

            // Uma mensagem sua NOVA é outra espera.
            var nova = VigiasDoEmail.Atualizar(
                vigias, new[] { new ThreadRespondida("17ab", agora) }, agora);

            nova[0].Parada.Should().BeFalse();
            nova[0].RespondidaEm.Should().Be(agora);
        }

        [Fact]
        public void APARADA_SaiDoArquivo_QuandoAMensagemSaiDaJanelaDosEnviados()
        {
            // Dali em diante nada a ressuscita, e a marca não tem mais o que impedir.
            var agora = new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);

            var parada = new VigiaDeThread
            {
                Thrid = "17ab", RespondidaEm = agora.AddDays(-20), Ate = agora.AddDays(-13), Parada = true
            };

            VigiasDoEmail.Atualizar(new[] { parada }, Array.Empty<ThreadRespondida>(), agora)
                .Should().BeEmpty();
        }

        [Fact]
        public void ESTENDER_UmaVencida_ContaDeHoje()
        {
            string pasta = Path.Combine(Path.GetTempPath(), "aib-vigias-" + Guid.NewGuid().ToString("N"));
            var vigias = new VigiasDoEmail(pasta);
            var agora = new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);

            vigias.Gravar(new[]
            {
                new VigiaDeThread { Thrid = "17ab", RespondidaEm = agora.AddDays(-10), Ate = agora.AddDays(-3) }
            });

            vigias.Estender("17ab", 7, agora).Should().BeTrue();
            vigias.Ler().Single().Ate.Should().Be(agora.AddDays(7), "estender o passado não daria prazo nenhum");

            vigias.Parar("17ab").Should().BeTrue();
            vigias.Ler().Single().Parada.Should().BeTrue();

            vigias.Estender("nao-existe", 7, agora).Should().BeFalse();
        }

        // ─────────────────────────────────────────────────────────────────
        // A seção "Aguardando retorno"
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public async Task APropostaEnviada_ENTRA_EmAguardandoRetorno_ESAI_QuandoRespondem()
        {
            // Caso real (16/10/2026): duas propostas de parceria enviadas. Elas só existiam
            // como vigias invisíveis — não havia lista onde o usuário as visse esperando.
            var (vigia, _, email, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), "[]");

            email.Respondidas = new[]
            {
                new ThreadRespondida("77", DateTime.UtcNow.AddHours(-2),
                    "Proposta de Parceria - Google Workspace", "ana@parceiro.com", Abriu: true)
            };

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            var espera = vigia.Esperas().Should().ContainSingle().Subject;
            espera.Assunto.Should().Be("Proposta de Parceria - Google Workspace");
            espera.Para.Should().Be("ana@parceiro.com");
            espera.Conta.Should().Be("eu@empresa.com");
            espera.Iniciada.Should().BeTrue();

            JaTriado(pasta, "77", "Re: Proposta de Parceria - Google Workspace", "Media", DateTime.UtcNow);

            vigia.Esperas().Should().BeEmpty("a última palavra agora é deles: vai para Para você responder");
        }

        [Fact]
        public void PARAR_TiraDaSecao_EESTENDER_DaMaisUmaSemana()
        {
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);
            var enviada = DateTime.UtcNow.AddDays(-2);

            new VigiasDoEmail(pasta).Gravar(new[]
            {
                new VigiaDeThread { Thrid = "a", RespondidaEm = enviada, Ate = enviada.AddDays(7) },
                new VigiaDeThread { Thrid = "b", RespondidaEm = enviada, Ate = enviada.AddDays(7) }
            });

            vigia.EstenderEspera("a").Should().BeTrue();
            vigia.PararEspera("b").Should().BeTrue();

            var espera = vigia.Esperas().Should().ContainSingle().Subject;
            espera.ThreadId.Should().Be("a");
            espera.Ate.Should().Be(enviada.AddDays(14));
        }

        [Fact]
        public void AsEsperas_VENCIDA_EVENCENDO_VemPrimeiro()
        {
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);
            var agora = new DateTime(2026, 10, 22, 15, 0, 0, DateTimeKind.Utc);

            new VigiasDoEmail(pasta).Gravar(new[]
            {
                new VigiaDeThread { Thrid = "recente", RespondidaEm = agora.AddHours(-1), Ate = agora.AddDays(7) },
                new VigiaDeThread { Thrid = "vencendo", RespondidaEm = agora.AddDays(-6), Ate = agora.AddDays(1) },
                new VigiaDeThread { Thrid = "vencida", RespondidaEm = agora.AddDays(-9), Ate = agora.AddDays(-2) },
                new VigiaDeThread { Thrid = "parada", RespondidaEm = agora.AddDays(-1), Ate = agora.AddDays(6), Parada = true }
            });

            vigia.Esperas(agora).Select(e => e.ThreadId)
                .Should().Equal("vencida", "vencendo", "recente");
        }

        [Fact]
        public void ResponderDeNOVO_RENOVA_EmVezDeDuplicar()
        {
            var agora = new DateTime(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);

            var antiga = new VigiaDeThread
            {
                Thrid = "17ab",
                RespondidaEm = agora.AddDays(-5),
                Ate = agora.AddDays(2)
            };

            var vigias = VigiasDoEmail.Atualizar(
                new[] { antiga },
                new[] { new ThreadRespondida("17ab", agora) },
                agora);

            vigias.Should().HaveCount(1, "continuar respondendo e continuar esperando retorno");
            vigias[0].Ate.Should().BeAfter(antiga.Ate);
        }

        [Fact]
        public void RespostaNumaConversaVIGIADA_SOBE_ContraTudo()
        {
            // Ele MESMO puxou aquele assunto. Um filtro que descartasse a resposta estaria
            // descartando justamente o que ele foi buscar.
            var vigiadas = new HashSet<string> { "17ab" };

            var msg = new MensagemDeEmail(
                1, "17ab", "noreply@sistema.com", "Sistema", "Re: chamado",
                DateTime.UtcNow, Direto: false, Importante: false,
                new[] { "CATEGORY_UPDATES" }, true, "");

            FiltroDeTriagem.Avaliar(msg, RegrasDoVigia.Vazias, vigiadas)
                .Sobe.Should().BeTrue();
        }

        [Fact]
        public void OVigiasJson_VAI_EVOLTA_DoDisco()
        {
            string pasta = Path.Combine(Path.GetTempPath(), "aib-vigias-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pasta);
            var arquivo = new VigiasDoEmail(pasta);

            arquivo.Gravar(new[]
            {
                new VigiaDeThread
                {
                    Thrid = "17ab", Porque = "voce respondeu",
                    Ate = new DateTime(2026, 9, 11)
                }
            });

            var lidas = arquivo.Ler();
            lidas.Should().HaveCount(1);
            lidas[0].Thrid.Should().Be("17ab");
        }

        [Fact]
        public void OVigiasJson_ANTIGO_ComAcorda9b_CONTINUA_Abrindo()
        {
            // O campo saiu da classe, mas nao dos arquivos de quem ja usava o AIB. Uma leitura
            // que engasgasse aqui devolveria "sem vigias" e o funil pararia de deixar subir as
            // respostas que o usuario esta esperando — sem uma linha de erro que explicasse.
            string pasta = Path.Combine(Path.GetTempPath(), "aib-vigias-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pasta);
            Directory.CreateDirectory(Path.Combine(pasta, "email"));

            File.WriteAllText(Path.Combine(pasta, "email", "vigias.json"),
                """
                [{"thrid":"17ab","porque":"voce respondeu","ate":"2026-09-11T00:00:00",
                  "acorda9b":true,"respondidaEm":"2026-09-04T00:00:00"}]
                """);

            var lidas = new VigiasDoEmail(pasta).Ler();

            lidas.Should().HaveCount(1);
            lidas[0].Thrid.Should().Be("17ab");
            lidas[0].Porque.Should().Be("voce respondeu");
        }

        [Fact]
        public void ACONVERSA_VIGIADA_NaoACORDA_ASondagem()
        {
            // Houve um "vigiar esta conversa" (acorda9b) que prometia interromper na hora. O
            // Atualizar gravava sempre falso e nunca houve interface: a promessa nunca valeu.
            // Agora esta escrito no comportamento — responder nao e emergencia.
            MailDigestService.Urgente(Array.Empty<Rajada>())
                .Should().BeFalse("responder nao e emergencia");

            typeof(VigiaDeThread).GetProperty("Acorda9b")
                .Should().BeNull("o campo saiu; a promessa que ele carregava tambem");
        }

        [Fact]
        public void RAJADA_SempreACORDA_ASondagem()
        {
            var rajada = new Rajada("firewall@x.com", "Firewall", 12,
                                    DateTime.UtcNow.AddMinutes(-40), DateTime.UtcNow,
                                    Array.Empty<string>());

            MailDigestService.Urgente(new[] { rajada })
                .Should().BeTrue("um incidente as 9h14 no digest das 12h55 nao vale nada");
        }

        [Fact]
        public async Task ODigest_GRAVA_AsConversasRespondidas()
        {
            var (vigia, _, email, pasta) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: "[{\"uid\":1,\"urgencia\":\"media\",\"resumo\":\"responder\"}]");

            email.Respondidas = new[] { new ThreadRespondida("17ab", DateTime.UtcNow.AddDays(-1)) };

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            new VigiasDoEmail(pasta).Ler()
                .Should().ContainSingle(v => v.Thrid == "17ab");
        }

        [Fact]
        public async Task OEnviado_VaiAoHistorico_ComAssuntoDestinatarioEQuemIniciou()
        {
            // Caso real (16/10/2026): duas propostas enviadas no mesmo dia viraram duas entradas
            // sem nome no histórico — a pasta de enviados só descia thread e data.
            var (vigia, _, email, pasta) = MontarComPasta(
                lidas: Array.Empty<MensagemDeEmail>(), resposta: "[]");

            email.Respondidas = new[]
            {
                new ThreadRespondida("17ab", DateTime.UtcNow.AddHours(-1),
                    "Proposta de Parceria - Google Workspace", "ana@parceiro.com", Abriu: true)
            };

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            var estado = new ArquivoDeConversas(pasta)
                .EstadoDe(ArquivoDeConversas.Chave("eu@empresa.com", "17ab", 0))!;

            estado.Assunto.Should().Be("Proposta de Parceria - Google Workspace");
            estado.Para.Should().Be("ana@parceiro.com");
            estado.Iniciada.Should().BeTrue();
            estado.EsperandoVoce.Should().BeFalse();
        }

        [Fact]
        public async Task ATriagem_NaoDEPENDE_DoOrbeEstarLigado()
        {
            // O orbe só MOSTRA o digest. Quem liga "triar os e-mails" não pediu, junto, uma
            // bola no desktop — e a tela chegou a desabilitar a chave da triagem com o orbe
            // desligado, deixando-a GRAVADA como ligada: o vigia continuava lendo a caixa e
            // nada na tela dizia isso. A decisão é que a triagem é independente; o que muda sem
            // orbe é só ONDE o resultado aparece (lista da conversa e bandeja).
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: "[{\"uid\":1,\"urgencia\":\"media\",\"resumo\":\"responder\"}]",
                ajuste: c => c.ShadowAssistantEnabled = false);

            DigestoDeEmail? dito = null;
            vigia.Pronto += d => dito = d;

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            vigia.DigestosFeitos.Should().Be(1, "a chave da triagem é a única que manda aqui");
            dito.Should().NotBeNull("e o resultado continua sendo anunciado a quem quiser mostrar");
            dito!.Itens.Should().ContainSingle();
        }

        // ─────────────────────────────────────────────────────────────────
        // O anel do Shadow — quem acende tem que apagar
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public async Task PassadaCALADA_AindaAssim_AVISA_QueTerminou()
        {
            // Defeito real: o anel do Shadow girava para sempre. Trabalhando disparava em toda
            // passada; Pronto so dispara quando o digest TEM ALGO A DIZER. "1 lida(s), 0 na
            // tela, 0 rajada(s)" acendia o anel e nunca o apagava.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, de: "promo@loja.com", emMassa: true) },
                resposta: "[]");

            int acendeu = 0, apagou = 0, falou = 0;
            vigia.Trabalhando += () => acendeu++;
            vigia.Terminou += () => apagou++;
            vigia.Pronto += _ => falou++;

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            acendeu.Should().Be(1);
            falou.Should().Be(0, "nao havia o que dizer");
            apagou.Should().Be(1, "e mesmo assim a passada acabou");
        }

        [Fact]
        public async Task SondagemSEM_Rajada_TambemAvisaQueTerminou()
        {
            // A sondagem de 20 min nem chega ao Publicar quando nao acha rajada: ela volta
            // Vazio de dentro do meio da passada. Era a saida mais silenciosa das quatro.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, de: "promo@loja.com", emMassa: true) },
                resposta: "[]");

            int acendeu = 0, apagou = 0;
            vigia.Trabalhando += () => acendeu++;
            vigia.Terminou += () => apagou++;

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            acendeu.Should().Be(1);
            apagou.Should().Be(1);
        }

        [Fact]
        public async Task LeituraQueESTOURA_TambemApagaOAnel()
        {
            // O NullReferenceException do FetchRequest deixou o anel girando junto com a caixa
            // vazia. Quem acende tem que apagar inclusive quando da errado — por isso o aviso
            // sai de um finally, e nao do fim feliz.
            var (vigia, _, email, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1) },
                resposta: "[]");

            email.Explode = true;

            int acendeu = 0, apagou = 0;
            vigia.Trabalhando += () => acendeu++;
            vigia.Terminou += () => apagou++;

            Func<Task> passada = () => vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            await passada.Should().ThrowAsync<InvalidOperationException>();

            acendeu.Should().Be(1);
            apagou.Should().Be(1, "o finally vale para a excecao tambem");
        }

        [Fact]
        public async Task DigestoCHEIO_Fala_EDepoisAvisaQueTerminou()
        {
            // A ordem importa: o Pronto entrega os e-mails, e o Terminou chega depois. Se o
            // Terminou mexesse no que o Pronto deixou, ele apagaria a lista.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: "[{\"uid\":1,\"urgencia\":\"maxima\",\"resumo\":\"assinar hoje\"}]");

            var ordem = new List<string>();
            vigia.Trabalhando += () => ordem.Add("acendeu");
            vigia.Pronto += _ => ordem.Add("falou");
            vigia.Terminou += () => ordem.Add("apagou");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            ordem.Should().Equal("acendeu", "falou", "apagou");
        }

        // ─────────────────────────────────────────────────────────────────
        // Disparo para lista — o degrau que substitui a categoria do Gmail
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void AsCategoriasDoGmail_NUNCA_ChegamPorImap()
        {
            // Este ensaio existe como LEMBRETE, e nao para provar codigo. O funil procurava
            // "category_promotions" nos X-GM-LABELS e passou uma execucao inteira sem disparar
            // uma vez: sobre IMAP o Gmail entrega \Important, \Starred e as etiquetas do
            // usuario, e as abas de categoria ficam so na interface e na API.
            //
            // Uma mensagem com os rotulos que o IMAP REALMENTE manda nao e descartada por eles.
            var comRotulosReais = Msg(rotulos: new[] { "\\Inbox", "\\Starred", "Trabalho" });

            FiltroDeTriagem.Avaliar(comRotulosReais, RegrasDoVigia.Vazias).Sobe.Should().BeTrue();
        }

        [Fact]
        public void OPedidoDaTriagem_PEDE_OsTresHeaders()
        {
            // Este ensaio nasce de um NullReferenceException em producao. FetchRequest.Headers
            // nasce NULL no MailKit — os dois construtores deixam a propriedade sem instancia —,
            // e chamar Add() nela estourava antes de tocar o servidor: a caixa voltava vazia com
            // "leitura falhou", e ninguem tinha lido nada.
            //
            // O metodo e puro e nao precisa de servidor. Nao havia como o resto da suite pegar
            // isto, porque tudo o que exercita a leitura usa dublê e nunca constroi o pedido.
            var pedido = MailKitMailService.PedidoDaTriagem();

            pedido.Headers.Should().NotBeNull("Add() numa propriedade nula estoura");
            pedido.Headers.Contains(HeaderId.ListUnsubscribe).Should().BeTrue();
            pedido.Headers.Contains(HeaderId.ListId).Should().BeTrue();
            pedido.Headers.Contains(HeaderId.Precedence).Should().BeTrue();

            pedido.Headers.Exclude.Should().BeFalse(
                "a lista diz o que TRAZER; excluindo, viria o cabecalho inteiro");

            pedido.Items.HasFlag(MailKit.MessageSummaryItems.GMailThreadId).Should().BeTrue(
                "o thread id continua sendo o que liga a resposta ao que voce enviou");
        }

        [Theory]
        [InlineData("List-Unsubscribe", "<https://x.com/u/1>, <mailto:u@x.com>")]
        [InlineData("List-Id", "<novidades.exemplo.com>")]
        [InlineData("Precedence", "bulk")]
        [InlineData("Precedence", "list")]
        public void OsHeadersDeLista_DENUNCIAM_ODisparador(string nome, string valor)
        {
            MailKitMailService.EhDeLista(Cabecalho((nome, valor))).Should().BeTrue();
        }

        [Fact]
        public void SemHeaderDeLista_NaoEh_Disparo()
        {
            MailKitMailService.EhDeLista(Cabecalho(("Subject", "Contrato")))
                .Should().BeFalse("uma pessoa nao oferece descadastro");

            MailKitMailService.EhDeLista(null).Should().BeFalse();
        }

        [Fact]
        public void MalaDireta_CAI_MesmoEnderecadaEDeDominioLimpo()
        {
            // Os catorze remetentes que subiram em producao. NENHUM tem marca no local-part —
            // o sinal estava no dominio e no header, e o funil so olhava o local-part.
            string[] passaramBatido =
            {
                "info@join.netflix.com", "hello@students.udemy.com",
                "centralderelacionamentosn@e.localiza.com", "picpay@marketing.picpay.com",
                "99entrega@mkt-cc-mail.99app.com", "nlch@creator.patreon.com",
                "marco@samplefocus.com", "email@email.playstation.com"
            };

            foreach (string remetente in passaramBatido)
            {
                var promo = Msg(de: remetente, direto: true, emMassa: true);

                FiltroDeTriagem.Avaliar(promo, RegrasDoVigia.Vazias).Sobe
                    .Should().BeFalse($"{remetente} disparou para uma lista");
            }
        }

        [Fact]
        public void ListaINTERNA_Importante_OuVIGIADA_CONTINUA_Subindo()
        {
            // A lista de avisos da empresa tambem tem List-Id, e o aviso que importa pode vir
            // por ela. As portas de fuga vem ANTES do degrau novo.
            var avisoDaEmpresa = Msg(de: "avisos@empresa.com", importante: true, emMassa: true);

            FiltroDeTriagem.Avaliar(avisoDaEmpresa, RegrasDoVigia.Vazias).Sobe
                .Should().BeTrue("o Gmail marcou como importante");

            var naConversa = Msg(de: "suporte@fornecedor.com", emMassa: true, thread: "vigiada");

            FiltroDeTriagem.Avaliar(naConversa, RegrasDoVigia.Vazias,
                                    new HashSet<string> { "vigiada" })
                .Sobe.Should().BeTrue("e uma conversa que voce comecou");

            var fonte = RegrasDoVigia.Interpretar(new[]
            {
                "avisos@empresa.com -> rajada a partir de 3 em 30 min"
            });

            FiltroDeTriagem.Avaliar(Msg(de: "avisos@empresa.com", emMassa: true), fonte).Sobe
                .Should().BeTrue("o usuario declarou o remetente no regras.md");
        }

        // ─────────────────────────────────────────────────────────────────
        // Limpeza do corpo — a tag gorda
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void TagMAIOR_QueOTetoAntigo_SAI_DoCorpo()
        {
            // Copiada do prompt que foi para o modelo em producao. O teto de 400 caracteres nao
            // casava com ela, entao a tag inteira desceu para o prefill.
            string tagGorda =
                "<a class=\"dys-button-a\" href=\"https://patreon.com/x\" rel=\"noopener noreferrer\" " +
                "style=\"background:transparent;border-radius:50px;color: ;display:inline-block;" +
                "font-family:'SF Pro Display', -apple-system, system-ui, BlinkMacSystemFont, " +
                "'Inter', Roboto, Arial, sans-serif, 'Apple Color Emoji', 'Segoe UI Emoji', " +
                "'Segoe UI Symbol';font-size:16px;font-weight:600;line-height:16px;margin:0;" +
                "mso-padding-alt:0px;padding:8px;text-decoration:none;text-transform:none;\" " +
                "target=\"_blank\">";

            tagGorda.Length.Should().BeGreaterThan(400, "e por isso que o teto antigo a deixava passar");

            string limpo = MensagemDeEmail.Limpar("Version 1.3 WIP " + tagGorda + " Sep 2, 2026");

            limpo.Should().NotContain("dys-button-a");
            limpo.Should().NotContain("mso-padding-alt");
            limpo.Should().Contain("Version 1.3 WIP");
            limpo.Should().Contain("Sep 2, 2026");
        }

        // ─────────────────────────────────────────────────────────────────
        // Leitura do veredito
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void OVeredito_ACEITA_ONomeDoCampoEmIngles()
        {
            // Linha copiada da resposta real: no meio de catorze objetos certos, um veio com
            // "urgency". O campo "faltava", a leitura caia no padrao MEDIA da regra 5, e um
            // anuncio da Netflix ia para a tela.
            var lidos = TriadorDeEmail.Interpretar(
                "[{\"uid\":27702,\"urgency\":\"baixa\",\"resumo\":\"nova temporada\"}]");

            lidos.Should().HaveCount(1);
            lidos[0].Urgencia.Should().Be(MailUrgency.Baixa);
        }

        [Fact]
        public void UrgenciaDESCONHECIDA_CONTINUA_VirandoMedia()
        {
            // A regra 5 nao mudou: palavra que ninguem reconhece ainda sobe. O que mudou foi so
            // deixar de confundir "o modelo escreveu outro nome de campo" com "o modelo
            // escreveu uma palavra estranha".
            var lidos = TriadorDeEmail.Interpretar(
                "[{\"uid\":9,\"urgencia\":\"talvez\",\"resumo\":\"x\"}]");

            lidos[0].Urgencia.Should().Be(MailUrgency.Media);
        }

        // ─────────────────────────────────────────────────────────────────
        // As contas do log
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void ODescarte_CONTA_Mensagens_NaoLinhasDaLista()
        {
            // Em producao o log dizia "18 descartada(s)" quando tinham sido 27: dezessete linhas
            // do funil mais UMA linha que representava as dez que o modelo leu e dispensou.
            var descartadas = new List<Descartada>
            {
                new("a@x.com", "promo", "disparo para lista"),
                new("b@x.com", "promo", "disparo para lista"),
                new("(triagem)", "10 mensagem(ns) lida(s) e sem pedido", "o modelo dispensou", 10)
            };

            var digesto = new DigestoDeEmail(
                Array.Empty<MailSummary>(), 31, descartadas, Array.Empty<Rajada>(), DateTime.UtcNow);

            digesto.Descartadas.Count.Should().Be(3, "sao tres linhas");
            digesto.MensagensDescartadas.Should().Be(12, "mas doze mensagens");
        }

        // ─────────────────────────────────────────────────────────────────
        // Defeitos vistos em producao (04/09/2026)
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void CONTAR_NaoCONSOME_OQueFaltaTriar()
        {
            // Defeito real: os dois progressos dividiam o mesmo campo. A tela de configuracoes
            // contava as mensagens, avancava o marcador, e o vigia — rodando depois —
            // encontrava a caixa "em dia". Setecentas e dez por triar viraram uma.
            var depoisDaContagem = new EstadoDaCaixa
            {
                UidValidity = 651454841,
                LastUid = 27711,        // a TELA contou ate aqui
                LastTriagedUid = 0      // o VIGIA nao triou nada ainda
            };

            depoisDaContagem.ServeParaPartir(651454841).Should().BeTrue("a contagem sabe onde parou");
            depoisDaContagem.ServeParaTriar(651454841).Should().BeFalse(
                "a triagem nao pode herdar o progresso de quem so contou");
        }

        [Fact]
        public async Task ODigest_GRAVA_OProgressoDaTriagem_SemMexerNoDaContagem()
        {
            var (vigia, _, email, pasta) = MontarComPasta(
                lidas: new[] { Msg(uid: 500, assunto: "Contrato") },
                resposta: "[{\"uid\":500,\"urgencia\":\"media\",\"resumo\":\"responder\"}]");

            var estado = new EstadoDasCaixas(pasta);
            estado.Gravar("eu@empresa.com", new EstadoDaCaixa
            {
                UidValidity = 1, LastUid = 9999, LastTriagedUid = 0
            });

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            var depois = estado.Ler("eu@empresa.com")!;
            depois.LastTriagedUid.Should().Be(500, "o vigia marcou ate onde triou");
            depois.LastUid.Should().Be(9999, "e nao mexeu no marcador da tela");
        }

        [Fact]
        public async Task ASondagem_NaoMARCA_ComoTriado_OQueSoLeu()
        {
            // Defeito real (16/10/2026, achado ao ler o código): a sondagem de vinte em vinte
            // minutos lia as mensagens novas, gravava o ponteiro da triagem e voltava sem chamar
            // o modelo. O digest seguinte partia desse ponteiro — às 12:55 só se triava o que
            // chegara depois das 12:40, e o resto da manhã ficava "triado" sem nunca ter sido.
            var (vigia, provider, _, pasta) = MontarComPasta(
                lidas: new[] { Msg(uid: 500, assunto: "Proposta") },
                resposta: "[{\"uid\":500,\"urgencia\":\"media\",\"resumo\":\"responder\"}]");

            var estado = new EstadoDasCaixas(pasta);
            estado.Gravar("eu@empresa.com", new EstadoDaCaixa
            {
                UidValidity = 1, LastUid = 9999, LastTriagedUid = 400
            });

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            provider.Chamadas.Should().Be(0, "a sondagem não tria");
            estado.Ler("eu@empresa.com")!.LastTriagedUid.Should().Be(400,
                "o que a sondagem só leu continua por triar para o digest");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            estado.Ler("eu@empresa.com")!.LastTriagedUid.Should().Be(500, "o digest triou");
        }

        [Fact]
        public void MarketingENDERECADO_AVoce_CONTINUA_Marketing()
        {
            // Defeito real: um e-mail da Wellhub, de no-reply@, endereçado diretamente ao
            // usuario, subiu porque "endereçada a voce" era checado ANTES de "remetente
            // automatico" — e o modelo ainda o classificou como MAXIMA. Ser destinatario de um
            // robo nao e ser destinatario de um pedido.
            var promo = new MensagemDeEmail(
                27711, "thr", "no-reply@mail.wellhub.com", "Wellhub",
                "Ganhe R$75 de desconto", DateTime.UtcNow,
                Direto: true, Importante: false, Array.Empty<string>(), true, "indique e ganhe");

            FiltroDeTriagem.Avaliar(promo, RegrasDoVigia.Vazias).Sobe.Should().BeFalse();
        }

        [Fact]
        public void RoboIMPORTANTE_OuVIGIADO_ContinuaSUBINDO()
        {
            // As portas de fuga que impedem a correcao acima de calar o alerta do firewall e o
            // aviso do banco.
            var doBanco = new MensagemDeEmail(
                1, "thr", "noreply@banco.com", "Banco", "Transacao suspeita", DateTime.UtcNow,
                Direto: true, Importante: true, Array.Empty<string>(), true, "");

            FiltroDeTriagem.Avaliar(doBanco, RegrasDoVigia.Vazias).Sobe.Should().BeTrue(
                "o Gmail marcou como importante");

            var resposta = new MensagemDeEmail(
                2, "17ab", "noreply@sistema.com", "Sistema", "Re: chamado", DateTime.UtcNow,
                Direto: true, Importante: false, Array.Empty<string>(), true, "");

            FiltroDeTriagem.Avaliar(resposta, RegrasDoVigia.Vazias,
                                    new HashSet<string> { "17ab" })
                .Sobe.Should().BeTrue("e uma conversa que voce comecou");
        }

        [Fact]
        public async Task ATriagem_USA_OModeloPRINCIPAL_NaoODoShadow()
        {
            // Defeito real: com um 0.8b no campo "Modelo do Shadow", a triagem classificou um
            // cupom de marketing como MAXIMA e escreveu um resumo que nao estava em lugar
            // nenhum da mensagem. O documento e explicito: o degrau 3 e do 9B, e modelo pequeno
            // nunca decide o que sobe — ele e confiante ate quando erra.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[] { Msg(uid: 1, assunto: "Contrato") },
                resposta: "[{\"uid\":1,\"urgencia\":\"media\",\"resumo\":\"x\"}]");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            UltimaFabrica!.Ultimas!.ModelName.Should().Be("qwen3.5:9b");
        }

        [Fact]
        public void OMarcoDoDigest_SOBREVIVE_AoFechamentoDoPrograma()
        {
            // Defeito real: o marcador vivia em memoria, entao TODO arranque depois das 8h25
            // disparava um digest. Abrir e fechar a AIB tres vezes numa manha custava tres
            // leituras da caixa e tres chamadas ao modelo, dizendo a mesma coisa.
            string pasta = Path.Combine(Path.GetTempPath(), "aib-marco-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pasta);

            var quando = new DateTime(2026, 9, 4, 13, 0, 0, DateTimeKind.Local);
            new MarcoDoVigia(pasta).GravarDigest(quando);

            var depoisDeReabrir = new MarcoDoVigia(pasta).UltimoDigest;

            depoisDeReabrir.Should().NotBeNull();
            AgendaDoVigia.HoraDoDigest(new DateTime(2026, 9, 4, 13, 5, 0), depoisDeReabrir)
                .Should().BeFalse("o digest das 12h55 ja rodou, mesmo com o programa reiniciado");
        }

        // ─────────────────────────────────────────────────────────────────
        // A limpeza do corpo (medida na caixa real, 04/09)
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public void FolhaDeEstilo_NaoVAI_ParaOModelo()
        {
            // Corpo real do log: o e-mail do Patreon e CSS do comeco ao fim. Vinte e uma
            // mensagens assim viraram 11.223 tokens e ONZE MINUTOS de prefill.
            string patreon = "Asaba #outlook a{padding: 0;} .ReadMsgBody{width: 100%;} " +
                             ".ExternalClass{width: 100%;} body{margin: 0; padding: 0;}";

            string limpo = MensagemDeEmail.Limpar(patreon);

            // Sobram palavras soltas de seletor ("a", "body") — inofensivas e curtas. O que
            // nao pode sobrar e a folha de estilo, que e o que ocupava o prompt.
            limpo.Should().StartWith("Asaba", "a frase de verdade sobrevive");
            limpo.Should().NotContain("ReadMsgBody").And.NotContain("padding")
                 .And.NotContain("width").And.NotContain("{");
            limpo.Length.Should().BeLessThan(patreon.Length / 3);
        }

        [Fact]
        public void ParedeDeURL_NaoVAI_ParaOModelo()
        {
            // O e-mail da Localiza traz quatro links de rastreamento de ~300 caracteres cada.
            // Nenhum deles diz nada ao modelo.
            string localiza = "Ola, Carlos https://click.e.localiza.com/?qs=ABB7InYiOjEsImQiOjQ5" +
                              "ODh9AAcAAAAABh_hLoy1lzqU8_wKXf9aJvMiF3uGyMASRQjrqpy9 " +
                              "Tem economia na pista.";

            string limpo = MensagemDeEmail.Limpar(localiza);

            limpo.Should().NotContain("http");
            limpo.Should().Contain("Ola, Carlos").And.Contain("Tem economia na pista.");
        }

        [Fact]
        public void InvisiveisDeDisparador_SOMEM()
        {
            // O Growth Supplements enche a mensagem de U+034F e hifen suave para esticar a
            // pre-visualizacao na caixa de entrada. Sao centenas deles, e viram tokens.
            string sujo = "Ofertas͏͏͏­­​ do mes";

            MensagemDeEmail.Limpar(sujo).Should().Be("Ofertas do mes");
        }

        [Fact]
        public void EntidadesHTML_VIRAM_Texto()
        {
            MensagemDeEmail.Limpar("Pix&nbsp;no&nbsp;Cr&#233;dito&zwnj;")
                .Should().Contain("Pix no Cr");
        }

        [Fact]
        public void OTetoCONTA_DepoisDaLimpeza()
        {
            // Antes o teto de 1200 era gasto com folha de estilo. Agora sao 600 caracteres de
            // frase — menos caracteres, muito mais conteudo.
            string frase = "Confirme sua presenca na reuniao de quinta.";
            string css = frase + " " + string.Concat(System.Linq.Enumerable.Repeat(
                ".classe" + " {padding: 0; margin: 13px 0; line-height: 100%;} ", 60));

            string curto = MensagemDeEmail.Encurtar(css);

            curto.Should().StartWith(frase);
            curto.Length.Should().BeLessThan(css.Length / 4);
        }

        // ─────────────────────────────────────────────────────────────────
        // O reconhecedor de remetente automatico
        // ─────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("messages-noreply@linkedin.com")]
        [InlineData("updates-noreply@linkedin.com")]
        [InlineData("newsletter@nuuvem.com")]
        [InlineData("marketing@digitra.com")]
        public void MarcaNoMEIO_DoEndereco_TambemCONTA(string endereco)
        {
            // Visto em producao: a checagem era StartsWith, entao "messages-noreply" passava
            // batido porque comeca com "messages". A marca estava la, no meio.
            FiltroDeTriagem.EhAutomatico(endereco).Should().BeTrue();
        }

        [Theory]
        [InlineData("picpay@marketing.picpay.com")]   // a marca esta no DOMINIO, nao na parte local
        [InlineData("carlos@noreply.com.br")]
        [InlineData("ana@empresa.com")]
        [InlineData("joao.silva@cliente.com.br")]
        public void PessoaCONTINUA_Pessoa(string endereco)
        {
            FiltroDeTriagem.EhAutomatico(endereco).Should().BeFalse();
        }

        // ─────────────────────────────────────────────────────────────────
        // O que chega a tela
        // ─────────────────────────────────────────────────────────────────

        [Fact]
        public async Task BAIXA_NaoVAI_ParaATela_MasCONTINUA_Auditavel()
        {
            // Visto em producao: de 21 triadas o modelo marcou 20 como baixa, acertou, e as 20
            // foram para o painel assim mesmo. Fazer o trabalho e devolver a pilha inteira nao
            // e triar.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[]
                {
                    Msg(uid: 1, assunto: "Contrato"),
                    Msg(uid: 2, assunto: "Newsletter"),
                    Msg(uid: 3, assunto: "Promo")
                },
                resposta: "[{\"uid\":1,\"urgencia\":\"maxima\",\"resumo\":\"assinar hoje\"}," +
                          "{\"uid\":2,\"urgencia\":\"baixa\",\"resumo\":\"ler depois\"}," +
                          "{\"uid\":3,\"urgencia\":\"baixa\",\"resumo\":\"ignorar\"}]");

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            digesto.Itens.Should().HaveCount(1, "so o que pede alguma coisa");
            digesto.Itens[0].Urgency.Should().Be(MailUrgency.Maxima);
            digesto.Lidas.Should().Be(3, "a contagem continua inteira");
            digesto.Descartadas.Should().Contain(d => d.Motivo.Contains("nao pedem nada")
                                                   || d.Motivo.Contains("não pedem nada"));
        }

        [Fact]
        public async Task AMesmaCONVERSA_VIRA_UmItemSo_ComAContagem()
        {
            // tela-chat-v3.html §3.10: a lista é por conversa. Cinco respostas da mesma thread
            // eram cinco linhas repetindo o assunto — mostrar tudo o que se leu é o oposto de
            // triar.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[]
                {
                    Msg(uid: 1, assunto: "Contrato Vertex", thread: "T1",
                        quando: DateTime.UtcNow.AddHours(-2)),
                    Msg(uid: 2, assunto: "RE: Contrato Vertex", thread: "T1",
                        quando: DateTime.UtcNow.AddHours(-1))
                },
                resposta: "[{\"uid\":1,\"urgencia\":\"maxima\",\"resumo\":\"assinar\"}," +
                          "{\"uid\":2,\"urgencia\":\"maxima\",\"resumo\":\"responderam\"}]");

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            digesto.Itens.Should().HaveCount(1, "duas mensagens, uma conversa");
            digesto.Itens[0].MessageCount.Should().Be(2);
            digesto.Itens[0].Name.Should().Be("RE: Contrato Vertex", "o assunto é o da mais recente");
            digesto.Lidas.Should().Be(2, "a contagem de leitura continua por MENSAGEM");
        }

        // ─────────────────────────────────────────────────────────────────
        // A caixa volta do disco ao ligar
        // ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Grava uma conversa direto no arquivo, como se uma passada anterior a tivesse triado
        /// e o programa tivesse sido fechado depois.
        /// </summary>
        private static void JaTriado(string pasta, string thrid, string assunto,
                                     string urgencia, DateTime quandoUtc)
        {
            new ArquivoDeConversas(pasta).Anotar(
                ArquivoDeConversas.Chave("eu@empresa.com", thrid, 0),
                new EntradaDaConversa(
                    ArquivoDeConversas.Agora(quandoUtc),
                    1, "cliente@x.com", assunto, urgencia, "resumo de " + assunto));
        }

        private static readonly DateTime Ontem = new(2026, 9, 3, 9, 0, 0, DateTimeKind.Utc);

        // ─────────────────────────────────────────────────────────────────
        // A resposta a uma conversa que VOCÊ começou
        // ─────────────────────────────────────────────────────────────────

        /// <summary>A proposta que o usuário enviou e abriu a conversa — como a pasta de enviados a grava.</summary>
        private static void PropostaEnviada(string pasta, string thrid, DateTime quandoUtc) =>
            new ArquivoDeConversas(pasta).Anotar(
                ArquivoDeConversas.Chave("eu@empresa.com", thrid, 0),
                new EntradaDaConversa(
                    ArquivoDeConversas.Agora(quandoUtc), 0, "eu@empresa.com",
                    "Proposta de Parceria - Google Workspace", Minha: true, Origem: "enviados",
                    Para: "ana@parceiro.com", Abriu: true));

        private static MensagemDeEmail Resposta(uint uid, string thrid) =>
            Msg(uid: uid, de: "ana@parceiro.com", assunto: "Re: Proposta de Parceria - Google Workspace",
                thread: thrid) with { Conta = "eu@empresa.com" };

        [Theory]
        [InlineData(MailUrgency.Baixa, true, MailUrgency.Media)]
        [InlineData(MailUrgency.Maxima, true, MailUrgency.Maxima)]
        [InlineData(MailUrgency.Baixa, false, MailUrgency.Baixa)]
        public void OPiso_SoSobe_AConversaQueVoceIniciou(MailUrgency veio, bool iniciada, MailUrgency fica) =>
            MailDigestService.Piso(veio, iniciada).Should().Be(fica);

        [Fact]
        public async Task ARespostaBANAL_AUmaPropostaSua_NaoSomeDaTela()
        {
            // Caso real (16/10/2026): duas propostas de parceria "extremamente importantes".
            // Um "recebido, vamos analisar" seria lido pelo modelo como sem pedido, marcado
            // Baixa — e Baixa não vai para a tela. Sumiria justamente a resposta esperada.
            var (vigia, _, _, pasta) = MontarComPasta(
                lidas: new[] { Resposta(700, "77") },
                resposta: "[{\"uid\":700,\"urgencia\":\"baixa\",\"resumo\":\"agradece e diz que vai analisar\"}]");

            PropostaEnviada(pasta, "77", DateTime.UtcNow.AddDays(-1));

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            var item = vigia.Ultimo.Itens.Should().ContainSingle().Subject;
            item.Urgency.Should().Be(MailUrgency.Media, "o modelo pode subir, nunca descer abaixo de Média");
            item.Iniciada.Should().BeTrue();
            item.Description.Should().Be("agradece e diz que vai analisar");
        }

        [Fact]
        public async Task ARespostaAUmaPropostaSua_APARECE_NaSondagem_SemEsperarODigest()
        {
            // Sem isto, a resposta que chega às 10h esperava o digest das 12:55 para aparecer.
            var (vigia, provider, _, pasta) = MontarComPasta(
                lidas: new[] { Resposta(700, "77"), Msg(uid: 701, assunto: "Outro assunto") },
                resposta: "[]");

            PropostaEnviada(pasta, "77", DateTime.UtcNow.AddDays(-1));

            var avisos = new List<DigestoDeEmail>();
            vigia.Pronto += d => avisos.Add(d);

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);

            provider.Chamadas.Should().Be(0, "a sondagem não chama o modelo");

            var item = vigia.Ultimo.Itens.Should().ContainSingle(
                "só a resposta à conversa iniciada sobe antes do digest").Subject;
            item.Description.Should().Be(MailDigestService.RespostaPendente);
            item.Urgency.Should().Be(MailUrgency.Media);
            item.Iniciada.Should().BeTrue();
            item.AwaitingMe.Should().BeTrue("a resposta é sua de novo");
            avisos.Should().ContainSingle().Which.Itens.Should().ContainSingle();

            // A sondagem seguinte relê o mesmo trecho (o ponteiro só anda no digest): não
            // pode anunciar a mesma resposta a cada 20 minutos.
            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);
            avisos.Should().HaveCount(1);
        }

        [Fact]
        public async Task ODigest_SUBSTITUI_OResumoPendente_SemContarAMensagemDuasVezes()
        {
            var (vigia, _, _, pasta) = MontarComPasta(
                lidas: new[] { Resposta(700, "77") },
                resposta: "[{\"uid\":700,\"urgencia\":\"maxima\",\"resumo\":\"aceita a reunião e pede a tabela até quarta\"}]");

            PropostaEnviada(pasta, "77", DateTime.UtcNow.AddDays(-1));

            await vigia.ExecutarAsync(comModelo: false, CancellationToken.None);
            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            var item = vigia.Ultimo.Itens.Should().ContainSingle().Subject;
            item.Description.Should().Be("aceita a reunião e pede a tabela até quarta");
            item.Urgency.Should().Be(MailUrgency.Maxima);
            item.MessageCount.Should().Be(2, "a proposta e a resposta — a resposta não conta duas vezes");
        }

        [Fact]
        public void AoVoltarDoDisco_ARespostaAUmaPropostaSua_MANTEM_OPisoEOSelo()
        {
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            PropostaEnviada(pasta, "77", Ontem.AddDays(-1));
            JaTriado(pasta, "77", "Re: Proposta", "Baixa", Ontem);

            vigia.Reconstituir().Should().Be(1, "Baixa só some quando a conversa não é sua");
            vigia.Ultimo.Itens.Single().Iniciada.Should().BeTrue();
            vigia.Ultimo.Itens.Single().Urgency.Should().Be(MailUrgency.Media);
        }

        [Fact]
        public void AoLigar_ACaixaVOLTA_DoDisco()
        {
            // O digesto morre com o processo; os vereditos não. Sem esta volta, reabrir o AIB
            // mostrava caixa vazia com o trabalho todo gravado — e a passada seguinte não
            // trazia nada, porque o ponteiro de UID já tinha avançado e só mensagem NOVA é
            // triada. Cada reinicialização apagava a triagem da tela para sempre.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            vigia.Ultimo.Itens.Should().BeEmpty("nada foi lido neste arranque");

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);

            vigia.Reconstituir().Should().Be(1);
            vigia.Ultimo.Itens.Should().ContainSingle().Which.Name.Should().Be("Contrato");
        }

        [Fact]
        public void AoVoltarDoDisco_AConversaTRAZ_OEnderecoDoWebmail()
        {
            // Nascia com Url "" — e o botão "Abrir no Gmail" não abria nada.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);
            vigia.Reconstituir();

            vigia.Ultimo.Itens.Single().Url
                .Should().Be(LinkDoEmail.Para("eu@empresa.com", "10"))
                .And.NotBeEmpty();
        }

        [Fact]
        public async Task SemTHREAD_ALinhaCarregaOUid_EComThreadNao()
        {
            // Sem X-GM-THRID (Outlook), conta + thread vazia não distingue mensagem nenhuma: a
            // conversa com a IA de todos os e-mails da caixa caía em conta|uid:0. O UID na linha
            // é o que separa uma da outra.
            var (vigia, _, _, _) = MontarComPasta(
                lidas: new[]
                {
                    Msg(uid: 7, assunto: "Sem thread", thread: ""),
                    Msg(uid: 8, assunto: "Com thread", thread: "T8")
                },
                resposta: "[{\"uid\":7,\"urgencia\":\"maxima\",\"resumo\":\"a\"}," +
                          "{\"uid\":8,\"urgencia\":\"maxima\",\"resumo\":\"b\"}]");

            var digesto = await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            digesto.Itens.Single(i => i.Name == "Sem thread").Uid.Should().Be(7u);
            digesto.Itens.Single(i => i.Name == "Com thread").Uid
                .Should().Be(0u, "com thread quem identifica é a thread");
        }

        [Fact]
        public void AoVoltarDoDisco_SemThread_OUidVOLTA_DaChave()
        {
            // O arquivo guarda conta|uid:N. Sem recuperar o N, toda conversa sem thread que
            // voltasse no arranque cairia de novo na mesma chave de conversa com a IA.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            new ArquivoDeConversas(pasta).Anotar(
                ArquivoDeConversas.Chave("eu@empresa.com", "", 77),
                new EntradaDaConversa(
                    ArquivoDeConversas.Agora(Ontem),
                    77, "cliente@x.com", "Proposta", "Maxima", "resumo"));

            vigia.Reconstituir().Should().Be(1);

            var item = vigia.Ultimo.Itens.Single();
            item.Uid.Should().Be(77u);
            ArquivoDeConversas.ChaveDaConversa(item).Should().Be("eu@empresa.com|uid:77");
        }

        [Fact]
        public void Ignorar_TiraDaTelaNaHora_EContinuaForaDepoisDoArranque()
        {
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);
            JaTriado(pasta, "11", "Reunião", "Media", Ontem);
            vigia.Reconstituir().Should().Be(2);

            var contrato = vigia.Ultimo.Itens.Single(i => i.Name == "Contrato");
            vigia.Ignorar(contrato);

            vigia.Ultimo.Itens.Select(i => i.Name).Should().Equal(new[] { "Reunião" },
                "quem clica espera ver a linha sumir, e não na próxima passada");

            // Arranque novo, mesma pasta: sem o filtro no Reconstituir, cada reinicialização
            // devolvia à tela tudo o que o usuário tinha mandado ignorar.
            var reaberto = new MailDigestService(
                new SettingsService(Path.Combine(pasta, "settings.json")),
                new EmailFalso(Array.Empty<MensagemDeEmail>()), UltimaFabrica!,
                new MailVault(pasta), new EstadoDasCaixas(pasta),
                caminhoDasRegras: Path.Combine(pasta, "regras.md"),
                vigias: new VigiasDoEmail(pasta),
                raizDeDados: pasta);

            reaberto.Reconstituir().Should().Be(1);
            reaberto.Ultimo.Itens.Should().ContainSingle().Which.Name.Should().Be("Reunião");
        }

        [Fact]
        public void AoVoltarDoDisco_NadaFOI_LidoAgora()
        {
            // Escrever "21 lidas" aqui creditaria a este arranque o trabalho do anterior.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);
            vigia.Reconstituir();

            vigia.Ultimo.Lidas.Should().Be(0);
            vigia.Ultimo.Descartadas.Should().BeEmpty();
            vigia.Ultimo.Rajadas.Should().BeEmpty();
        }

        [Fact]
        public void AoVoltarDoDisco_OOrbeNaoANUNCIA()
        {
            // Reconstituir não é passada. Disparar Pronto faria o orbe anunciar e-mail velho
            // como novidade toda vez que o programa abrisse.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);

            bool anunciou = false;
            vigia.Pronto += _ => anunciou = true;

            vigia.Reconstituir();

            anunciou.Should().BeFalse();
        }

        [Fact]
        public void AoVoltarDoDisco_ABaixaFICA_DeFora()
        {
            // A MESMA regra da passada viva. Se as duas divergissem, a caixa mudaria de
            // conteúdo só por ter reiniciado.
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "10", "Boletim", "Baixa", Ontem);

            vigia.Reconstituir().Should().Be(0);
            vigia.Ultimo.Itens.Should().BeEmpty();
        }

        [Fact]
        public void AoVoltarDoDisco_AOrdemEh_UrgenciaEDepoisRecencia()
        {
            var (vigia, _, _, pasta) = MontarComPasta(Array.Empty<MensagemDeEmail>(), null);

            JaTriado(pasta, "1", "media antiga", "Media", Ontem);
            JaTriado(pasta, "2", "media nova", "Media", Ontem.AddHours(2));
            JaTriado(pasta, "3", "maxima", "Maxima", Ontem.AddHours(1));

            vigia.Reconstituir();

            vigia.Ultimo.Itens.Select(i => i.Name)
                 .Should().Equal("maxima", "media nova", "media antiga");
        }

        [Fact]
        public void ComDiarioDESLIGADO_NadaVOLTA()
        {
            // MailJournalDays = 0 é a regra 3 estrita, e ela continua valendo aqui.
            var (vigia, _, _, pasta) = MontarComPasta(
                Array.Empty<MensagemDeEmail>(), null, ajuste: c => c.MailJournalDays = 0);

            JaTriado(pasta, "10", "Contrato", "Maxima", Ontem);

            vigia.Reconstituir().Should().Be(0);
            vigia.Ultimo.Itens.Should().BeEmpty();
        }

        // ─────────────────────────────────────────────────────────────────
        // Pastas além da caixa de entrada
        // ─────────────────────────────────────────────────────────────────

        private const string Rotulo = "Santo Digital";

        private static LeituraDePasta DoRotulo(uint selo, uint ultimoReal, params MensagemDeEmail[] mensagens)
            => new(Rotulo, mensagens, selo, ultimoReal);

        [Fact]
        public async Task ConversaQueUmFiltroTirouDaINBOX_ENTRA_NaTriagem()
        {
            // Defeito real (16/10/2026): a resposta do suporte da Santo Digital ("SDSD-85201
            // Proposta de parceria") caiu num rótulo por causa de um filtro do Gmail que a
            // tirava da caixa de entrada, e a Ellen nunca a viu. O vigia só lia a INBOX.
            uint uid = PastasDoEmail.Codificar(1, 40);

            var (vigia, _, email, _) = MontarComPasta(
                Array.Empty<MensagemDeEmail>(),
                $"[{{\"uid\":{uid},\"urgencia\":\"media\",\"resumo\":\"responder o suporte\"}}]",
                ajuste: c => c.MailAccounts[0].Pastas.Add(Rotulo));

            email.Extras = new[] { DoRotulo(7, 40, Msg(uid, assunto: "SDSD-85201 Proposta de parceria")) };

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            vigia.Ultimo.Itens.Select(i => i.Name).Should().Contain("SDSD-85201 Proposta de parceria");
        }

        [Fact]
        public async Task OSegundoDigest_SOMA_NaLista_ENaoSubstitui()
        {
            // Defeito real (16/10/2026): "Ler os e-mails agora" com a caixa cheia deixou a tela
            // com 3 itens no lugar das duas seções que já estavam lá. Cada passada só tria o que
            // chegou depois da anterior, e o Publicar trocava a lista inteira por esses itens.
            var (vigia, _, email, _) = MontarComPasta(
                new[] { Msg(uid: 1, assunto: "Primeiro") },
                "[{\"uid\":1,\"urgencia\":\"media\",\"resumo\":\"a\"}," +
                "{\"uid\":2,\"urgencia\":\"media\",\"resumo\":\"b\"}]");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            email.Lidas = new[] { Msg(uid: 2, assunto: "Segundo") };
            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            vigia.Ultimo.Itens.Select(i => i.Name).Should().BeEquivalentTo("Primeiro", "Segundo");
        }

        [Fact]
        public async Task ConversaTriadaDeNovo_TROCA_ALinhaAntiga_SemDuplicar()
        {
            var (vigia, _, email, _) = MontarComPasta(
                new[] { Msg(uid: 1, assunto: "Contrato", thread: "t1") },
                "[{\"uid\":1,\"urgencia\":\"media\",\"resumo\":\"a\"}," +
                "{\"uid\":2,\"urgencia\":\"maxima\",\"resumo\":\"b\"}]");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            email.Lidas = new[] { Msg(uid: 2, assunto: "Contrato", thread: "t1") };
            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            vigia.Ultimo.Itens.Should().ContainSingle("é a mesma conversa");
            vigia.Ultimo.Itens[0].Urgency.Should().Be(MailUrgency.Maxima);
        }

        [Fact]
        public async Task SemPastasEscolhidas_OVigia_NaoVaiAsPastas()
        {
            var (vigia, _, email, _) = MontarComPasta(
                new[] { Msg(uid: 5, assunto: "Contrato") },
                "[{\"uid\":5,\"urgencia\":\"media\",\"resumo\":\"responder\"}]");

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            email.ChamadasDePastas.Should().Be(0, "a conta nunca escolheu pasta além da INBOX");
        }

        [Fact]
        public async Task CadaPasta_GUARDA_OPropriPonteiro_SemMexerNoDaINBOX()
        {
            uint uid = PastasDoEmail.Codificar(1, 40);

            var (vigia, _, email, pasta) = MontarComPasta(
                new[] { Msg(uid: 500, assunto: "Contrato") },
                "[{\"uid\":500,\"urgencia\":\"media\",\"resumo\":\"a\"}," +
                $"{{\"uid\":{uid},\"urgencia\":\"media\",\"resumo\":\"b\"}}]",
                ajuste: c => c.MailAccounts[0].Pastas.Add(Rotulo));

            email.Extras = new[] { DoRotulo(7, 40, Msg(uid, assunto: "No rotulo")) };

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            var depois = new EstadoDasCaixas(pasta).Ler("eu@empresa.com")!;
            depois.LastTriagedUid.Should().Be(500, "a INBOX avança pelo UID dela");
            depois.Pastas[Rotulo].LastTriagedUid.Should().Be(40, "o UID da pasta é o real, sem o índice");
            depois.Pastas[Rotulo].UidValidity.Should().Be(7u);
        }

        [Fact]
        public async Task AMesmaMensagem_NaINBOXENoRotulo_ContaUmaVez()
        {
            // Um rótulo do Gmail mostra a mesma mensagem da caixa de entrada: UIDs diferentes,
            // mesmo X-GM-MSGID. Triar as duas dobraria o aviso.
            uint uid = PastasDoEmail.Codificar(1, 40);

            var (vigia, _, email, _) = MontarComPasta(
                new[] { Msg(uid: 500, assunto: "Contrato") with { IdGmail = "987" } },
                "[{\"uid\":500,\"urgencia\":\"media\",\"resumo\":\"a\"}]",
                ajuste: c => c.MailAccounts[0].Pastas.Add(Rotulo));

            email.Extras = new[] { DoRotulo(7, 40, Msg(uid, assunto: "Contrato") with { IdGmail = "987" }) };

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            vigia.Ultimo.Itens.Should().ContainSingle();
        }

        [Fact]
        public async Task INBOXForaDoAr_NaoImpede_AsPastasDeAvancar()
        {
            uint uid = PastasDoEmail.Codificar(1, 40);

            var (vigia, _, email, pasta) = MontarComPasta(
                Array.Empty<MensagemDeEmail>(),
                $"[{{\"uid\":{uid},\"urgencia\":\"media\",\"resumo\":\"b\"}}]",
                ajuste: c => c.MailAccounts[0].Pastas.Add(Rotulo));

            var estado = new EstadoDasCaixas(pasta);
            estado.Gravar("eu@empresa.com", new EstadoDaCaixa { UidValidity = 1, LastTriagedUid = 400 });

            email.UidValidity = 0;   // a INBOX não foi lida
            email.Extras = new[] { DoRotulo(7, 40, Msg(uid, assunto: "No rotulo")) };

            await vigia.ExecutarAsync(comModelo: true, CancellationToken.None);

            var depois = estado.Ler("eu@empresa.com")!;
            depois.LastTriagedUid.Should().Be(400, "o ponteiro da INBOX não é tocado quando ela não foi lida");
            depois.Pastas[Rotulo].LastTriagedUid.Should().Be(40);
        }

        [Fact]
        public void OIndiceDaPasta_NaoMuda_QuandoOutraSaiDaLista()
        {
            // O índice vai nos UIDs gravados no arquivo das conversas. Se tirar "B" da lista
            // mudasse o de "C", as mensagens já vistas passariam a parecer outras.
            var tres = PastasDoEmail.Indices(new[] { "A", "B", "C" });
            var duas = PastasDoEmail.Indices(new[] { "A", "C" });

            duas["C"].Should().Be(tres["C"]);
            duas["A"].Should().Be(tres["A"]);
            tres.Values.Should().OnlyHaveUniqueItems().And.OnlyContain(i => i >= 1 && i <= 255);
        }

        [Fact]
        public void UidCodificado_VoltaAoReal_EAINBOXNaoMuda()
        {
            PastasDoEmail.Codificar(0, 11883).Should().Be(11883u, "a INBOX é o índice zero");
            PastasDoEmail.Real(PastasDoEmail.Codificar(3, 40)).Should().Be(40u);
            PastasDoEmail.Codificar(3, 40).Should().NotBe(PastasDoEmail.Codificar(4, 40));
            PastasDoEmail.Codificar(1, PastasDoEmail.MaiorUid + 1).Should().Be(0u,
                "UID que não cabe fica de fora em vez de colidir");
        }

        // ─────────────────────────────────────────────────────────────────
        // Andaimes
        // ─────────────────────────────────────────────────────────────────

        private static (MailDigestService, ProviderFalso) Montar(
            IReadOnlyList<MensagemDeEmail> lidas, string? resposta, bool modeloQuebra = false)
        {
            var (vigia, provider, _) = MontarCompleto(true, lidas, resposta, modeloQuebra);
            return (vigia, provider);
        }

        private static (MailDigestService, ProviderFalso, EmailFalso, string) MontarComPasta(
            IReadOnlyList<MensagemDeEmail> lidas, string? resposta, bool modeloQuebra = false,
            Action<UserAppSettings>? ajuste = null)
        {
            var (v, prov, mail) = MontarCompleto(
                true, lidas, resposta, modeloQuebra, out string pasta, ajuste);

            return (v, prov, mail, pasta);
        }

        private static (MailDigestService, ProviderFalso, EmailFalso) MontarCompleto(
            bool triagemLigada, IReadOnlyList<MensagemDeEmail> lidas, string? resposta,
            bool modeloQuebra = false)
            => MontarCompleto(triagemLigada, lidas, resposta, modeloQuebra, out _);

        /// <param name="ajuste">
        /// Mexe na configuração ANTES de o serviço existir. Tem de ser antes: o
        /// <see cref="SettingsService"/> guarda o que leu em cache, então reescrever o arquivo
        /// com outra instância depois não chega ao vigia — ele segue com a cópia da abertura.
        /// </param>
        private static (MailDigestService, ProviderFalso, EmailFalso) MontarCompleto(
            bool triagemLigada, IReadOnlyList<MensagemDeEmail> lidas, string? resposta,
            bool modeloQuebra, out string pastaUsada, Action<UserAppSettings>? ajuste = null)
        {
            string pasta = Path.Combine(Path.GetTempPath(), "aib-vigia-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pasta);
            pastaUsada = pasta;

            var settings = new SettingsService(Path.Combine(pasta, "settings.json"));
            var config = settings.LoadSettings();
            config.ShadowHandlesMail = triagemLigada;

            // O par que reproduz o defeito de producao: um 9B na conversa e um 0.8b no campo
            // do Shadow. A triagem tem de escolher o primeiro.
            config.ModelName = "qwen3.5:9b";
            config.MailAccounts = new List<MailAccountSettings>
            {
                new() { Address = "eu@empresa.com", ImapHost = "imap.gmail.com", ImapPort = 993, IsPrimary = true }
            };
            ajuste?.Invoke(config);
            settings.SaveSettings(config);

            var cofre = new MailVault(pasta);
            cofre.Guardar("eu@empresa.com", "abcdefghijklmnop");

            var email = new EmailFalso(lidas);
            var provider = new ProviderFalso(resposta, modeloQuebra);
            UltimaFabrica = new FabricaFixa(provider);

            var vigia = new MailDigestService(
                settings, email, UltimaFabrica,
                cofre, new EstadoDasCaixas(pasta),
                agora: () => new DateTime(2026, 9, 4, 13, 0, 0),
                caminhoDasRegras: Path.Combine(pasta, "regras.md"),
                vigias: new VigiasDoEmail(pasta),
                raizDeDados: pasta);

            return (vigia, provider, email);
        }

        private sealed class EmailFalso : IMailService
        {
            private IReadOnlyList<MensagemDeEmail> _lidas;
            public EmailFalso(IReadOnlyList<MensagemDeEmail> lidas) => _lidas = lidas;

            /// <summary>Troca o que a próxima leitura devolve — a passada seguinte.</summary>
            public IReadOnlyList<MensagemDeEmail> Lidas { set => _lidas = value; }

            public int Chamadas { get; private set; }
            public bool Disponivel => true;
            public string MotivoDaIndisponibilidade => "";

            public Task<MailLoginResult> TestLoginAsync(string e, string s, CancellationToken ct) =>
                Task.FromResult(new MailLoginResult(true, default, "", true));

            public Task<MailScanResult> VarrerAsync(
                string e, string s, ImapEndpoint ep, DateTime d, EstadoDaCaixa? g, CancellationToken ct) =>
                Task.FromResult(new MailScanResult(true, 0, 0, false, 1, 0, ""));

            /// <summary>Faz a leitura estourar, para o ensaio do caminho de erro.</summary>
            public bool Explode { get; set; }

            public Task<LeituraDaCaixa> LerAsync(
                string e, string s, ImapEndpoint ep, DateTime d, EstadoDaCaixa? g,
                string eu, CancellationToken ct)
            {
                Chamadas++;
                if (Explode) throw new InvalidOperationException("caixa fora do ar");
                return Task.FromResult(new LeituraDaCaixa(_lidas, UidValidity));
            }

            /// <summary>O que as pastas extras devolvem, ditado pelo ensaio.</summary>
            public IReadOnlyList<LeituraDePasta> Extras { get; set; } = Array.Empty<LeituraDePasta>();

            public int ChamadasDePastas { get; private set; }

            public Task<IReadOnlyList<LeituraDePasta>> LerPastasAsync(
                string e, string s, ImapEndpoint ep, DateTime d, EstadoDaCaixa? g,
                string eu, IReadOnlyList<string> pastas, CancellationToken ct)
            {
                ChamadasDePastas++;
                return Task.FromResult(Extras);
            }

            /// <summary>Selo da caixa, para o ensaio poder simular renumeracao.</summary>
            public uint UidValidity { get; set; } = 1;

            /// <summary>As conversas em que o usuario escreveu, ditadas pelo ensaio.</summary>
            public IReadOnlyList<ThreadRespondida> Respondidas { get; set; } =
                Array.Empty<ThreadRespondida>();

            public Task<IReadOnlyList<ThreadRespondida>> ThreadsRespondidasAsync(
                string e, string s, ImapEndpoint ep, DateTime d, CancellationToken ct) =>
                Task.FromResult(Respondidas);
        }

        private sealed class ProviderFalso : IChatProvider
        {
            private readonly string? _resposta;
            private readonly bool _quebra;

            public ProviderFalso(string? resposta, bool quebra)
            {
                _resposta = resposta;
                _quebra = quebra;
            }

            public int Chamadas { get; private set; }
            public string Name => "falso";
            public string Model => "modelo-de-teste";

            public async IAsyncEnumerable<StreamChunk> StreamAsync(
                IReadOnlyList<ChatMessage> m, IReadOnlyList<ChatTool> t, ChatRequestOptions o,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                await Task.CompletedTask;
                yield break;
            }

            public Task<ChatCompletionResult> CompleteAsync(
                IReadOnlyList<ChatMessage> m, IReadOnlyList<ChatTool> t,
                ChatRequestOptions o, CancellationToken ct)
            {
                Chamadas++;
                if (_quebra) throw new InvalidOperationException("provedor fora do ar");
                return Task.FromResult(new ChatCompletionResult(_resposta ?? "", null, null));
            }

            public Task WarmupAsync(CancellationToken ct) => Task.CompletedTask;
        }

        private sealed class FabricaFixa : IChatProviderFactory
        {
            private readonly IChatProvider _provider;
            public FabricaFixa(IChatProvider provider) => _provider = provider;

            /// <summary>As configuracoes da ultima vez que alguem pediu um provider.</summary>
            public UserAppSettings? Ultimas { get; private set; }

            public IChatProvider GetProvider(UserAppSettings settings)
            {
                Ultimas = settings;
                return _provider;
            }
        }
    }
}
