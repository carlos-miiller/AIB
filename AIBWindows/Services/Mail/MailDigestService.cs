using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIB.Services.Ai;

using Timer = System.Threading.Timer;   // WinForms entra junto com o WPF e traz homonimo.

namespace AIB.Services.Mail;

/// <summary>
/// O vigia: lê as caixas fora da tela, tria e entrega o digest.
/// <para>
/// Até aqui a leitura só acontecia com a tela de configurações aberta, e só contava mensagens.
/// É este serviço que transforma isso em produto — ele roda com a janela fechada, e é a única
/// parte do programa que vê conteúdo de e-mail.
/// </para>
/// <para>
/// REGRA 3, e ela mora aqui: o conteúdo entra pelo <see cref="IMailService.LerAsync"/>, é
/// oferecido ao triador e MORRE no fim do método. Não passa pela conversa, não vai para o
/// <c>raw.jsonl</c>, não vira capítulo. O que sai daqui é <see cref="DigestoDeEmail"/>, que
/// carrega veredito — assunto e remetente para o usuário se achar, nunca corpo.
/// </para>
/// <para>
/// REGRA 2: nada é enviado, arquivado, marcado nem apagado. Toda a leitura é feita com a INBOX
/// em <c>EXAMINE</c>.
/// </para>
/// </summary>
public sealed class MailDigestService : IDisposable
{
    /// <summary>
    /// De quanto em quanto tempo o relógio bate. Não é o intervalo do trabalho: é a resolução
    /// com que se pergunta se chegou a hora. Um minuto é fino o bastante para o digest sair no
    /// horário e grosso o bastante para não custar nada.
    /// </summary>
    public static readonly TimeSpan Batida = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Teto de mensagens num lote de triagem. Acima disso o prefill fica longo demais para uma
    /// máquina pequena, e o digest levaria minutos para começar a sair. O que passa do teto
    /// espera o digest seguinte — as MAIS RECENTES entram primeiro.
    /// </summary>
    public const int TetoDoLote = 25;

    private readonly SettingsService _settings;
    private readonly MailVault _cofre;
    private readonly EstadoDasCaixas _estado;
    private readonly IMailService _email;
    private readonly IChatProviderFactory _provedores;
    private readonly Func<DateTime> _agora;
    private readonly string _caminhoDasRegras;
    private readonly VigiasDoEmail _vigias;
    private readonly MarcoDoVigia _marco;
    private readonly DiarioDeTriagem _diario;
    private readonly ArquivoDeConversas _conversas;

    private readonly CancellationTokenSource _parada = new();
    private Timer? _relogio;
    private int _trabalhando;

    private DateTime? _ultimaSondagem;

    /// <summary>
    /// Por que a última batida não fez nada. Só vira linha de log quando MUDA.
    /// <para>
    /// Existe por um dia inteiro perdido: em sete horas o vigia não deu uma passada, com a chave
    /// ligada e dois horários de digest dentro da janela, e o registro de execução não tinha uma
    /// única linha explicando. Deu para provar pelos arquivos de estado que ele não rodou, e não
    /// deu para saber por quê — as três saídas de <see cref="BaterAsync"/> eram todas mudas.
    /// </para>
    /// <para>
    /// Uma linha por MUDANÇA de estado, e não por batida: a batida é de minuto em minuto, e
    /// anunciar "nada a fazer" 1.440 vezes por dia afogaria o log que ela deveria salvar.
    /// </para>
    /// </summary>
    private string _porqueParado = "";

    /// <summary>Quantas o modelo marcou como baixa na última passada. Vira linha auditável.</summary>
    private int _ignoradasPeloModelo;

    /// <summary>
    /// TODAS as triadas da última passada, inclusive as de urgência baixa. A tela recebe só o
    /// que pede ação; o diário recebe o conjunto inteiro, porque "quantos foram tratados hoje"
    /// é uma pergunta sobre o trabalho feito, e não sobre o que sobrou na tela.
    /// </summary>
    private IReadOnlyList<EmailTriado> _anotados = Array.Empty<EmailTriado>();

    public MailDigestService(
        SettingsService settings,
        IMailService email,
        IChatProviderFactory provedores,
        MailVault? cofre = null,
        EstadoDasCaixas? estado = null,
        Func<DateTime>? agora = null,
        string? caminhoDasRegras = null,
        VigiasDoEmail? vigias = null,
        string? raizDeDados = null,
        DiarioDeTriagem? diario = null,
        ArquivoDeConversas? conversas = null,
        ConversasIgnoradas? ignoradas = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _email = email ?? throw new ArgumentNullException(nameof(email));
        _provedores = provedores ?? throw new ArgumentNullException(nameof(provedores));
        _cofre = cofre ?? new MailVault();
        _estado = estado ?? new EstadoDasCaixas();
        _agora = agora ?? (() => DateTime.Now);
        _caminhoDasRegras = caminhoDasRegras ?? RegrasDoVigia.CaminhoPadrao();
        _vigias = vigias ?? new VigiasDoEmail();
        _diario = diario ?? new DiarioDeTriagem(raizDeDados);
        _conversas = conversas ?? new ArquivoDeConversas(raizDeDados);
        _ignoradas = ignoradas ?? new ConversasIgnoradas(raizDeDados);
        _marco = new MarcoDoVigia(raizDeDados);
    }

    private readonly ConversasIgnoradas _ignoradas;

    /// <summary>
    /// O botão "Ignorar" de §3.10: tira a conversa da tela até chegar mensagem nova nela.
    /// <para>
    /// Sai de <see cref="Ultimo"/> na hora, e não na próxima passada: quem clica espera ver a
    /// linha sumir. Não dispara <see cref="Pronto"/> — tirar um item não é novidade para anunciar.
    /// </para>
    /// </summary>
    public void Ignorar(MailSummary item)
    {
        if (item == null) return;

        _ignoradas.Ignorar(item);

        // Linha de log por clique: o registro de execução é onde se confere, depois, por que uma
        // conversa sumiu da tela.
        //
        // Um HASH curto da chave, e não a chave: sem thread, ChaveDe carrega o ASSUNTO, e o
        // registro de execução é disco — assunto de e-mail alheio num log que ninguém apaga.
        // O hash ainda casa uma linha com a outra (é o mesmo SHA-256 do nome das pastas).
        string marca = ArquivoDeConversas.NomeDaPasta(ConversasIgnoradas.ChaveDe(item))[..12];
        Console.WriteLine($"[VIGIA] conversa ignorada por você: #{marca} " +
                          "— volta quando chegar mensagem nova.");

        Ultimo = Ultimo with { Itens = _ignoradas.Filtrar(Ultimo.Itens).Visiveis };
    }

    /// <summary>Um digest ficou pronto e tem algo a dizer.</summary>
    public event Action<DigestoDeEmail>? Pronto;

    /// <summary>Começou a trabalhar — o Shadow acende o anel enquanto isso dura.</summary>
    public event Action? Trabalhando;

    /// <summary>
    /// A passada acabou, tendo ela achado algo ou não.
    /// <para>
    /// Existe porque <see cref="Pronto"/> não serve para apagar o anel: ele só dispara quando o
    /// digest TEM ALGO A DIZER, e a passada silenciosa é o caso comum — uma sondagem sem rajada
    /// nem chega a publicar. Visto em produção: "1 lida(s), 0 na tela, 0 rajada(s)" e o anel do
    /// Shadow girando para sempre, porque o começo era incondicional e o fim não.
    /// </para>
    /// <para>
    /// Dispara no <c>finally</c>, e por isso vale também quando a leitura estoura no meio.
    /// Quem acende tem que apagar, inclusive quando dá errado.
    /// </para>
    /// </summary>
    public event Action? Terminou;

    /// <summary>Diagnóstico e ensaio: quantas vezes o laço acordou o modelo.</summary>
    public int DigestosFeitos { get; private set; }

    /// <summary>
    /// O último digest com conteúdo. É o que o modo e-mail da janela de conversa mostra.
    /// <para>
    /// Fica em MEMÓRIA e morre com o programa. O que vai a disco da triagem é só o
    /// <see cref="DiarioDeTriagem"/> — remetente, assunto e resumo, desligável por
    /// <c>MailJournalDays = 0</c>; o corpo da mensagem nunca.
    /// </para>
    /// </summary>
    public DigestoDeEmail Ultimo { get; private set; } = DigestoDeEmail.Vazio;

    public void Iniciar()
    {
        if (_relogio != null) return;
        _relogio = new Timer(_ => _ = BaterAsync(), null, Batida, Batida);
        Console.WriteLine($"[VIGIA] Ligado. Digest às {string.Join(", ", AgendaDoVigia.Horarios.Select(h => h.ToString(@"hh\:mm")))}; " +
                          $"sondagem a cada {AgendaDoVigia.IntervaloDaSondagem.TotalMinutes:0} min.");
    }

    public void Parar()
    {
        _relogio?.Dispose();
        _relogio = null;
    }

    /// <summary>Uma batida do relógio. Público para os ensaios não esperarem um minuto.</summary>
    public async Task BaterAsync()
    {
        // Uma passada por vez. Uma leitura demorada não pode acumular batidas atrás dela e
        // disparar três triagens em fila quando a primeira terminar.
        if (Interlocked.Exchange(ref _trabalhando, 1) == 1)
        {
            // Passada anterior ainda de pé. Se for uma leitura demorada, é normal; se for uma
            // que travou, esta linha é o ÚNICO aviso de que o vigia emudeceu de vez.
            Anotar("a passada anterior ainda não terminou");
            return;
        }

        try
        {
            var config = _settings.LoadSettings();
            if (!config.ShadowHandlesMail)
            {
                Anotar("a chave 'Deixar a AIB triar os e-mails' está desligada");
                return;
            }

            var agora = _agora();

            // Uma leitura só do marco: ele é um arquivo em disco, e a batida é de minuto a
            // minuto.
            bool digest = AgendaDoVigia.HoraDoDigest(agora, _marco.UltimoDigest);
            bool sondagem = AgendaDoVigia.HoraDaSondagem(agora, _ultimaSondagem);

            if (!digest && !sondagem)
            {
                var proximo = _ultimaSondagem + AgendaDoVigia.IntervaloDaSondagem;
                Anotar($"fora de hora; próxima sondagem por volta de {proximo:HH:mm}");
                return;
            }

            Anotar("");

            if (digest)
            {
                // Gravado ANTES de rodar. Se o digest falhar no meio, ele não fica repetindo a
                // cada minuto até dar certo — espera o próximo horário, como faria alguém.
                _marco.GravarDigest(agora);
                _ultimaSondagem = agora;
                await ExecutarAsync(comModelo: true, _parada.Token).ConfigureAwait(false);
                return;
            }

            if (sondagem)
            {
                _ultimaSondagem = agora;
                await ExecutarAsync(comModelo: false, _parada.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // O vigia não pode derrubar o programa. Ele falha calado no log e tenta de novo na
            // batida seguinte: um erro de rede às 8h25 não pode custar o dia inteiro.
            Console.WriteLine($"[VIGIA] batida falhou — {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _trabalhando, 0);
        }
    }

    /// <summary>
    /// Registra por que o vigia está parado, uma vez por mudança de motivo. Motivo vazio quer
    /// dizer "vai trabalhar agora", e volta a permitir o próximo aviso.
    /// </summary>
    private void Anotar(string motivo)
    {
        if (motivo == _porqueParado) return;

        _porqueParado = motivo;
        if (motivo.Length > 0) Console.WriteLine($"[VIGIA] parado: {motivo}.");
    }

    /// <summary>
    /// Uma passada completa: lê as caixas, passa pelo funil e, se for digest, acorda o modelo.
    /// </summary>
    /// <param name="comModelo">
    /// <c>false</c> é a sondagem de 20 min: só código. Ela existe para achar RAJADA, que é o
    /// único caso em que interromper na hora se justifica — um incidente às 9h14 descoberto no
    /// digest das 12h55 não vale nada.
    /// </param>
    public async Task<DigestoDeEmail> ExecutarAsync(bool comModelo, CancellationToken ct)
    {
        var config = _settings.LoadSettings();
        var caixas = (config.MailAccounts ?? new List<MailAccountSettings>())
            .Where(c => !string.IsNullOrWhiteSpace(c.Address) && _cofre.Existe(c.Address))
            .ToList();

        if (caixas.Count == 0) return DigestoDeEmail.Vazio;

        Trabalhando?.Invoke();

        try
        {
            return await PassadaAsync(config, caixas, comModelo, ct).ConfigureAwait(false);
        }
        finally
        {
            // O par do Invoke acima. Num finally porque a passada tem quatro saídas — sondagem
            // sem rajada, digest vazio, digest cheio e exceção — e três delas não passam pelo
            // Publicar.
            Terminou?.Invoke();
        }
    }

    private async Task<DigestoDeEmail> PassadaAsync(
        UserAppSettings config,
        IReadOnlyList<MailAccountSettings> caixas,
        bool comModelo,
        CancellationToken ct)
    {
        var regras = RegrasDoVigia.Ler(_caminhoDasRegras);
        var lidas = new List<MensagemDeEmail>();
        var respondidas = new List<ThreadRespondida>();
        var progresso = new List<(string Endereco, EstadoDaCaixa? Guardado, LeituraDaCaixa Leitura,
            IReadOnlyList<LeituraDePasta> Extras)>();

        foreach (var caixa in caixas)
        {
            ct.ThrowIfCancellationRequested();

            string? senha = _cofre.Ler(caixa.Address);
            if (string.IsNullOrEmpty(senha)) continue;

            var endpoint = new ImapEndpoint(caixa.ImapHost, caixa.ImapPort, caixa.UseSsl);
            var guardado = _estado.Ler(caixa.Address);

            var leitura = await _email.LerAsync(
                caixa.Address, senha, endpoint,
                DateTime.UtcNow.AddDays(-config.MailWindowDays),
                guardado, caixa.Address, ct).ConfigureAwait(false);

            lidas.AddRange(leitura.Mensagens);

            // As pastas que o usuário escolheu além da INBOX: o filtro do Gmail que tira a
            // conversa da caixa de entrada a deixa só num rótulo, e dali ela nunca era vista.
            var extras = caixa.Pastas is { Count: > 0 }
                ? await _email.LerPastasAsync(
                    caixa.Address, senha, endpoint,
                    DateTime.UtcNow.AddDays(-config.MailWindowDays),
                    guardado, caixa.Address, caixa.Pastas, ct).ConfigureAwait(false)
                : Array.Empty<LeituraDePasta>();

            lidas.AddRange(SemRepetidas(extras, leitura.Mensagens));

            // O progresso só é gravado se esta passada TRIAR — ver o fim do laço.
            progresso.Add((caixa.Address, guardado, leitura, extras));

            // A pasta de enviados diz em que conversas ELE escreveu. Sai de graça, sem modelo,
            // e é o que sustenta "quem responde geralmente espera retorno".
            var minhas = await _email.ThreadsRespondidasAsync(
                caixa.Address, senha, endpoint,
                DateTime.UtcNow.AddDays(-VigiasDoEmail.DiasDeVigia), ct).ConfigureAwait(false);

            respondidas.AddRange(minhas);

            // E agora também viram ESTADO: uma mensagem sua não é triada — não há o que decidir
            // sobre o que você mesmo escreveu — mas ela vira a vez da conversa, de "Nova
            // mensagem" para "Aguardando retorno". Sem isto, responder não mudava nada na tela.
            foreach (var minha in minhas)
            {
                if (string.IsNullOrWhiteSpace(minha.Thrid)) continue;

                // A hora vem da MENSAGEM, e não de agora: a passada roda de vinte em vinte
                // minutos, e carimbar tudo com o instante da varredura faria a conversa parecer
                // mais recente do que é — justamente o campo que a tela ordena.
                //
                // Uid 0 porque a mensagem enviada não tem uid na caixa de entrada. Ela conta
                // como UMA mensagem da conversa, e o dedupe por (uid, origem) impede que a
                // mesma resposta sua entre a cada passada.
                _conversas.Anotar(
                    ArquivoDeConversas.Chave(caixa.Address, minha.Thrid, 0),
                    new EntradaDaConversa(
                        ArquivoDeConversas.Agora(minha.QuandoUtc),
                        Uid: 0,
                        De: caixa.Address,
                        Assunto: minha.Assunto,
                        Minha: true,
                        Origem: "enviados",
                        Para: minha.Para,
                        Abriu: minha.Abriu),
                    config.MailJournalDays);
            }
        }

        var agoraUtc = DateTime.UtcNow;
        var vigiadas = SemAsRespondidas(VigiasDoEmail.Atualizar(_vigias.Ler(), respondidas, agoraUtc), agoraUtc);
        _vigias.Gravar(vigiadas);

        // Só as ATIVAS abrem o funil: a vencida e a parada ficam no arquivo para a lista
        // "Aguardando retorno", não para furar o filtro.
        var threadsVigiadas = new HashSet<string>(
            vigiadas.Where(v => v.Ativa(agoraUtc)).Select(v => v.Thrid), StringComparer.Ordinal);

        // TER HISTÓRICO é motivo de vigia. Sem isto, a resposta a uma conversa já triada podia
        // ser descartada pelo funil — mala-direta, envio em massa, remetente desconhecido — e o
        // arquivo da conversa ficaria parado sem ninguém notar, com a tela mostrando uma
        // contagem que parou de crescer e nenhum sinal de que algo foi perdido.
        foreach (string thrid in _conversas.ThreadsComHistorico())
            threadsVigiadas.Add(thrid);

        // A rajada é vista sobre o conjunto, e não caixa a caixa: o mesmo firewall pode estar
        // mandando para as duas contas, e contar separado esconderia metade do incidente.
        var rajadas = DetectorDeRajada.Encontrar(lidas, regras);

        var (sobem, descartadas) = PassarPeloFunil(lidas, regras, threadsVigiadas);

        // Sondagem sem rajada não tem por que acordar ninguém nem falar com o usuário: no
        // estado estável ela não encontra nada, e é justamente por isso que ela é barata.
        //
        // Aqui NÃO há rajada para publicar, por mais que a leitura do código sugerisse: é a
        // rajada que torna a passada urgente (ver Urgente), então chegar a este ponto já
        // significa rajadas vazias. O ramo que publicava um digest de rajada daqui era
        // inalcançável, e escondia que o caminho da rajada é o de baixo — com modelo,
        // resumindo o incidente.
        //
        // E SEM GRAVAR O PROGRESSO. A sondagem lê as mensagens novas mas não as tria; marcar
        // até onde leu fazia o digest seguinte partir dali e nunca ver o que ela tinha lido.
        // Com a sondagem de vinte em vinte minutos, o digest das 12:55 só triava o que chegara
        // depois das 12:40 — tudo o que entrou de manhã ficava marcado como triado sem ter
        // passado pelo modelo. Sem gravar, a sondagem seguinte relê o mesmo trecho; é só IMAP.
        if (!comModelo && !Urgente(rajadas))
        {
            AnunciarRespostas(lidas, config);
            return DigestoDeEmail.Vazio;
        }

        foreach (var (endereco, guardado, leitura, extras) in progresso)
            GravarProgresso(endereco, guardado, leitura, extras);

        _ignoradasPeloModelo = 0;
        var itens = await ResumirAsync(sobem, config, ct).ConfigureAwait(false);
        DigestosFeitos++;

        if (_ignoradasPeloModelo > 0)
            descartadas.Add(new Descartada("(triagem)",
                $"{_ignoradasPeloModelo} mensagem(ns) lida(s) e sem pedido",
                "o modelo leu e concluiu que não pedem nada agora",
                _ignoradasPeloModelo));

        // Anota ANTES de publicar. Publicar dispara evento de interface; anotar é disco, e o
        // que a conversa vai consultar depois não pode depender de a tela ter aceitado o aviso.
        // As conversas paradas saem junto com o diário, pela mesma chave. O arquivo de e-mail é
        // APAGÁVEL, ao contrário do raw.jsonl da conversa com a IA.
        _conversas.Limpar(config.MailJournalDays);

        _diario.Gravar(
            new PassadaAnotada(
                DateTime.UtcNow.ToString("o"),
                lidas.Count,
                descartadas.Where(d => d.De != "(triagem)").Sum(d => d.Quantas),
                _anotados),
            config.MailJournalDays);

        return Publicar(new DigestoDeEmail(itens, lidas.Count, descartadas, rajadas, DateTime.UtcNow));
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Se esta sondagem merece acordar o modelo antes da hora.
    /// <para>
    /// A rajada, e só ela: um incidente às 9h14 descoberto no digest das 12h55 não vale nada.
    /// Resposta chegando numa conversa vigiada NÃO acorda — ela espera o próximo digest, que é
    /// o normal de quem respondeu e aguarda retorno.
    /// </para>
    /// <para>
    /// Havia aqui um segundo motivo, o <c>acorda9b</c> da vigia. Ele nunca disparou: quem
    /// escreve as vigias gravava o campo sempre falso, e não havia interface para mudá-lo. O
    /// campo saiu, e com ele a condição morta.
    /// </para>
    /// </summary>
    public static bool Urgente(IReadOnlyList<Rajada> rajadas) => rajadas.Count > 0;

    // ─────────────────────────────────────────────────────────────────────────
    // Recarregar uma conversa — §3.11
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Relê uma conversa no servidor, refaz o resumo e ACRESCENTA o veredito ao histórico dela.
    /// <para>
    /// É o botão "Recarregar" de <c>tela-chat-v3.html §3.11</c>. Existe porque a passada
    /// automática só olha <c>MailWindowDays</c> para trás: uma conversa mais antiga que a janela
    /// nunca é revisitada sozinha, e o arquivo dela envelhece. Este é o caminho de volta, a
    /// pedido.
    /// </para>
    /// <para>
    /// ACRESCENTA, nunca sobrescreve. O veredito pode ter mudado — e guardar a mudança é o
    /// ponto: a regra 6 pede poder conferir quando a triagem mudou de ideia, e sobrescrever
    /// apagaria justamente isso.
    /// </para>
    /// <para>
    /// CUSTA UMA CHAMADA AO MODELO, e nesta máquina isso é minutos. Quem chama tem de
    /// desabilitar o botão enquanto roda — a spec já pede o ícone girando.
    /// </para>
    /// <para>
    /// O corpo desce para o modelo e morre aqui. Nada dele entra no arquivo: quem grava é o
    /// <see cref="ArquivoDeConversas"/>, e <see cref="EntradaDaConversa"/> não tem onde pôr.
    /// </para>
    /// </summary>
    /// <returns>O estado atualizado da conversa, ou <c>null</c> quando não deu para reler.</returns>
    public async Task<ArquivoDeConversas.Estado?> RecarregarConversaAsync(
        string conta, string threadId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conta) || string.IsNullOrWhiteSpace(threadId)) return null;

        var config = _settings.LoadSettings();

        var caixa = (config.MailAccounts ?? new List<MailAccountSettings>())
            .FirstOrDefault(c => string.Equals(c.Address, conta, StringComparison.OrdinalIgnoreCase));

        if (caixa == null)
        {
            Console.WriteLine($"[VIGIA] recarregar: a caixa {conta} não está conectada.");
            return null;
        }

        string? senha = _cofre.Ler(caixa.Address);
        if (string.IsNullOrEmpty(senha))
        {
            Console.WriteLine($"[VIGIA] recarregar: sem senha no cofre para {conta}.");
            return null;
        }

        string chave = ArquivoDeConversas.Chave(conta, threadId, 0);

        var mensagens = await _email.LerConversaAsync(
            caixa.Address, senha, new ImapEndpoint(caixa.ImapHost, caixa.ImapPort, caixa.UseSsl),
            threadId, ct).ConfigureAwait(false);

        if (mensagens.Count == 0) return _conversas.EstadoDe(chave);

        IReadOnlyList<VereditoDeEmail> vereditos = Array.Empty<VereditoDeEmail>();

        try
        {
            vereditos = await new TriadorDeEmail(
                    _provedores.GetProvider(config.ParaTriagem()), config.MailTriageThinking)
                .TriarAsync(mensagens, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Modelo fora do ar não pode apagar o que já se sabia da conversa. Sem veredito, o
            // histórico fica como estava e a tela mostra o de antes.
            Console.WriteLine($"[VIGIA] recarregar: triagem falhou — {ex.GetType().Name}: {ex.Message}");
            return _conversas.EstadoDe(chave);
        }

        var porUid = vereditos.GroupBy(v => v.Uid).ToDictionary(g => g.Key, g => g.First());

        foreach (var m in mensagens)
        {
            // Só o que NÃO é seu ganha veredito: não há o que triar no que você mesmo escreveu.
            bool minha = string.Equals(
                ConversaDeEmail.Endereco(m.De), conta, StringComparison.OrdinalIgnoreCase);

            bool achou = porUid.TryGetValue(m.Uid, out var v);
            bool temVeredito = !minha && achou;

            _conversas.Anotar(chave, new EntradaDaConversa(
                ArquivoDeConversas.Agora(m.RecebidaUtc),
                m.Uid, m.De, m.Assunto,
                temVeredito ? v.Urgencia.ToString() : "",
                temVeredito ? v.Resumo ?? "" : "",
                Minha: minha,
                Origem: "recarregar"), config.MailJournalDays);
        }

        return _conversas.EstadoDe(chave);
    }

    /// <summary>
    /// O mesmo recarregar, devolvendo a LINHA da tela em vez do estado cru — §3.11.
    /// <para>
    /// A conversão mora aqui, e não na janela, porque é a janela que tem o item na mão e o
    /// serviço que sabe o que cada campo do arquivo significa. Deixar a tela montar o
    /// <see cref="MailSummary"/> a partir de <see cref="ArquivoDeConversas.Estado"/> faria a
    /// regra de "urgência vem da última mensagem que não é sua" ser reescrita lá.
    /// </para>
    /// <para>
    /// PRESERVA o que o arquivo não guarda: <c>Url</c>, <c>Account</c>, <c>ThreadId</c> e
    /// <c>ContextTokens</c> vêm do item de entrada. E preserva o que voltou vazio: modelo fora
    /// do ar devolve estado sem veredito, e sobrescrever com vazio apagaria da tela o resumo
    /// que já estava certo.
    /// </para>
    /// </summary>
    /// <returns>A linha atualizada, ou <c>null</c> quando não deu para reler.</returns>
    public async Task<MailSummary?> RecarregarItemAsync(
        MailSummary item, CancellationToken ct = default)
    {
        if (item == null) return null;

        var estado = await RecarregarConversaAsync(item.Account, item.ThreadId, ct)
            .ConfigureAwait(false);

        if (estado == null) return null;

        return item with
        {
            Name = Preferir(estado.Assunto, item.Name),
            Description = Preferir(estado.Resumo, item.Description),
            Urgency = Enum.TryParse<MailUrgency>(estado.Urgencia, true, out var u)
                ? u
                : item.Urgency,
            De = Preferir(estado.De, item.De),
            LastMessageAt = estado.UltimaEm == default
                ? item.LastMessageAt
                : estado.UltimaEm.ToLocalTime(),
            MessageCount = Math.Max(estado.Mensagens, item.MessageCount),
            AwaitingMe = estado.EsperandoVoce
        };
    }

    private static string Preferir(string? novo, string antigo) =>
        string.IsNullOrWhiteSpace(novo) ? antigo : novo;

    /// <summary>
    /// Degraus 0 e 1, sobre a lista inteira.
    /// <para>
    /// Separa o que sobe do que cai e guarda o porquê de cada queda. A lista de descartados é o
    /// que torna a triagem auditável — sem ela, confiar nela é fé.
    /// </para>
    /// </summary>
    public static (List<MensagemDeEmail> Sobem, List<Descartada> Caem) PassarPeloFunil(
        IEnumerable<MensagemDeEmail> mensagens, RegrasDoVigia regras,
        ISet<string>? vigiadas = null)
    {
        var sobem = new List<MensagemDeEmail>();
        var caem = new List<Descartada>();

        foreach (var m in mensagens ?? Array.Empty<MensagemDeEmail>())
        {
            var decisao = FiltroDeTriagem.Avaliar(m, regras, vigiadas);

            if (decisao.Sobe) sobem.Add(m);
            else caem.Add(new Descartada(m.De, m.Assunto, decisao.Motivo));
        }

        return (sobem, caem);
    }

    /// Os endereços das caixas conectadas.
    /// <para>
    /// É contra eles que se decide "Nova mensagem" ou "Aguardando retorno": se quem escreveu
    /// por último foi você, a bola está com o outro lado. Sem a lista, TODA conversa apareceria
    /// como esperando resposta sua — inclusive as que você acabou de responder.
    /// </para>
    /// </summary>
    private static IReadOnlyList<string> EnderecosDoUsuario(UserAppSettings config) =>
        (config?.MailAccounts ?? new List<MailAccountSettings>())
            .Select(c => c.Address ?? "")
            .Where(e => e.Length > 0)
            .ToList();

    /// <summary>
    /// <summary>
    /// Degrau 3. Manda o lote ao modelo e casa cada veredito com a mensagem dele.
    /// <para>
    /// Mensagem que voltou SEM veredito não some: ganha um resumo de código com o próprio
    /// assunto e urgência média. O modelo esquecer uma linha do JSON não pode ser o mesmo que
    /// a mensagem não existir — é exatamente o falso negativo invisível que a regra 5 proíbe.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<MailSummary>> ResumirAsync(
        List<MensagemDeEmail> sobem, UserAppSettings config, CancellationToken ct)
    {
        if (sobem.Count == 0) return Array.Empty<MailSummary>();

        var lote = sobem
            .OrderByDescending(m => m.RecebidaUtc)
            .Take(LimitesDoProvedor.Para(config.ParaTriagem().AiProvider).LoteDaTriagem)
            .ToList();

        IReadOnlyList<VereditoDeEmail> vereditos = Array.Empty<VereditoDeEmail>();

        try
        {
            // O MODELO PRINCIPAL, e não o do Shadow. Visto em produção: com um 0.8b no campo, a
            // triagem classificou um cupom de marketing como MÁXIMA e escreveu um resumo que
            // não estava em lugar nenhum da mensagem. É exatamente o que a §"O degrau 2 é
            // invertido de propósito" prevê — modelo pequeno é confiante até quando erra, e por
            // isso ele nunca decide o que sobe. O degrau 3 é do 9B.
            // O provedor DA TRIAGEM, que pode não ser o da conversa: é ele que decide para onde vão
            // os trechos dos e-mails.
            var provider = _provedores.GetProvider(config.ParaTriagem());
            vereditos = await new TriadorDeEmail(provider, config.MailTriageThinking)
                .TriarAsync(lote, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Modelo fora do ar não pode apagar a caixa do usuário da tela. Sem veredito, todo
            // mundo desce com o resumo de código abaixo.
            Console.WriteLine($"[VIGIA] triagem sem modelo — {ex.GetType().Name}: {ex.Message}");
        }

        var porUid = vereditos.GroupBy(v => v.Uid).ToDictionary(g => g.Key, g => g.First());

        // A lista da tela é por CONVERSA, e não por mensagem. Cinco respostas da mesma thread
        // eram cinco itens repetindo o mesmo assunto; agora são um, com "5 respostas" e a data
        // da última. Ver tela-chat-v3.html §3.10.
        var conversas = ConversaDeEmail.Agrupar(lote, EnderecosDoUsuario(config));

        var todos = conversas
            .Select(c =>
            {
                var m = c.Recente;

                var baseDaLinha = porUid.TryGetValue(m.Uid, out var v)
                    // Account é a CAIXA (m.Conta) e De é o REMETENTE (m.De). Já foram o mesmo
                    // campo: o rótulo "Abrir no Gmail" passou a seguir o provedor de quem mandou,
                    // e §3.11 não tinha como achar a conta para reler a conversa.
                    ? new MailSummary(m.Assunto, v.Resumo, v.Urgencia,
                                      LinkDoEmail.Para(m.Conta, m.ThreadId), m.Conta, De: m.De)
                    : new MailSummary(m.Assunto, $"De {m.NomeDoRemetente}. O resumo não saiu desta vez.",
                                      MailUrgency.Media, LinkDoEmail.Para(m.Conta, m.ThreadId), m.Conta, De: m.De);

                string chave = ArquivoDeConversas.Chave(m.Conta, m.ThreadId, m.Uid);

                // O veredito desta mensagem vai para o histórico da conversa ANTES de a linha
                // ser montada: é dele que "3 respostas" passa a ser verdade na passada seguinte.
                _conversas.Anotar(chave, new EntradaDaConversa(
                    ArquivoDeConversas.Agora(m.RecebidaUtc),
                    m.Uid, m.De, m.Assunto,
                    baseDaLinha.Urgency.ToString(), baseDaLinha.Description,
                    Minha: EhDaPropriaConta(m), Origem: "vigia"), config.MailJournalDays);

                // Derivado do ARQUIVO, nunca do lote. O agrupamento por lote só enxerga UMA
                // passada: a thread triada ontem que recebe resposta hoje chegaria como
                // "1 mensagem" numa conversa de três.
                var estado = _conversas.EstadoDe(chave);

                bool iniciada = estado?.Iniciada ?? false;

                return baseDaLinha with
                {
                    Urgency = Piso(baseDaLinha.Urgency, iniciada),
                    Iniciada = iniciada,
                    LastMessageAt = (estado?.UltimaEm ?? m.RecebidaUtc).ToLocalTime(),
                    MessageCount = Math.Max(estado?.Mensagens ?? 0, c.Mensagens),
                    AwaitingMe = estado?.EsperandoVoce ?? c.EsperandoVoce,
                    ThreadId = m.ThreadId ?? "",

                    // Só sem thread: ali cada mensagem é a própria conversa, e o UID é o que a
                    // distingue das outras da caixa — ver ArquivoDeConversas.ChaveDaConversa.
                    Uid = string.IsNullOrWhiteSpace(m.ThreadId) ? m.Uid : 0
                };
            })
            .ToList();

        // BAIXA não vai para a tela. Visto em produção: de 21 mensagens triadas, o modelo
        // marcou 20 como baixa e acertou — e as 20 foram para o painel assim mesmo. Mostrar
        // tudo o que se leu é o oposto de triar; quem faz o trabalho e depois entrega a pilha
        // inteira de volta não entregou nada.
        //
        // Elas continuam CONTADAS e vão para a lista auditável: a regra 6 pede poder conferir
        // o que a triagem deixou de fora, e "o modelo achou que não pedia nada" é uma decisão
        // tão conferível quanto a do funil.
        _ignoradasPeloModelo = todos.Count(i => i.Urgency == MailUrgency.Baixa);

        // O diário fica com o lote INTEIRO — a de urgência baixa foi trabalho feito tanto
        // quanto a máxima, e sem ela a resposta a "quantos e-mails você tratou hoje" seria
        // menor que a verdade.
        _anotados = lote.Select(m => Anotar(m, porUid)).ToList();

        return Ordenar(todos.Where(i => i.Urgency != MailUrgency.Baixa));
    }

    /// <summary>
    /// A linha do diário de uma mensagem. Sem corpo — nunca. É a única coisa que sobrou da
    /// regra 3 como regra absoluta, e ela vive aqui: o objeto que vai para o disco não tem o
    /// campo, então não há descuido possível.
    /// </summary>
    private static EmailTriado Anotar(
        MensagemDeEmail m, IReadOnlyDictionary<uint, VereditoDeEmail> porUid)
    {
        bool teveVeredito = porUid.TryGetValue(m.Uid, out var v);

        return new EmailTriado(
            Remetente: m.De,
            Nome: m.NomeDoRemetente,
            Assunto: m.Assunto,
            Resumo: teveVeredito ? v.Resumo : "o resumo não saiu desta vez",
            Urgencia: (teveVeredito ? v.Urgencia : MailUrgency.Media).ToString().ToLowerInvariant(),
            Conta: m.Conta,
            RecebidaUtc: m.RecebidaUtc.ToString("o"));
    }

    /// <summary>
    /// A mensagem saiu da própria caixa: a cópia do que você enviou que volta para a caixa de
    /// entrada. Não é resposta de ninguém, e anotá-la como "da outra parte" tirava a conversa de
    /// "Aguardando retorno".
    /// </summary>
    private static bool EhDaPropriaConta(MensagemDeEmail m) =>
        string.Equals(ConversaDeEmail.Endereco(m.De), m.Conta, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Guarda até onde o VIGIA triou, sem tocar no ponteiro da contagem.
    /// <para>
    /// Os dois ponteiros são separados por um defeito visto em produção: eram o mesmo campo, e
    /// abrir a tela de configurações — que só conta — avançava o marcador. O vigia, rodando
    /// depois, encontrava a caixa "em dia" e não triava nada. Setecentas mensagens por ler
    /// viraram uma.
    /// </para>
    /// <para>
    /// Selo trocado descarta o ponteiro em vez de preservar o maior: numeração nova não se
    /// compara com a antiga. Leitura vazia não zera nada.
    /// </para>
    /// </summary>
    private void GravarProgresso(
        string endereco, EstadoDaCaixa? guardado, LeituraDaCaixa leitura,
        IReadOnlyList<LeituraDePasta> extras)
    {
        var pastas = ProgressoDasPastas(guardado, extras);

        if (leitura.UidValidity == 0)
        {
            // A INBOX não foi lida (servidor fora do ar, por exemplo): o ponteiro dela fica
            // como estava, e só as pastas extras que foram lidas avançam.
            if (!extras.Any(p => p.UidValidity != 0)) return;

            var antes = guardado ?? new EstadoDaCaixa();
            antes.Pastas = pastas;
            _estado.Gravar(endereco, antes);
            return;
        }

        bool renumerou = guardado != null && guardado.UidValidity != leitura.UidValidity;

        uint maiorVisto = leitura.Mensagens.Count == 0 ? 0 : leitura.Mensagens.Max(m => m.Uid);

        uint triado = renumerou || guardado == null
            ? maiorVisto
            : Math.Max(guardado.LastTriagedUid, maiorVisto);

        _estado.Gravar(endereco, new EstadoDaCaixa
        {
            UidValidity = leitura.UidValidity,

            // O ponteiro da CONTAGEM é da tela; o vigia o carrega adiante sem alterá-lo, a não
            // ser que o selo tenha trocado — aí ele não vale mais para ninguém.
            LastUid = renumerou ? 0 : guardado?.LastUid ?? 0,
            LastReadUtc = guardado?.LastReadUtc,

            LastTriagedUid = triado,
            LastTriageUtc = DateTime.UtcNow,
            Pastas = pastas
        });
    }

    /// <summary>
    /// O ponteiro de cada pasta extra depois desta leitura. Mesma regra da INBOX: selo trocado
    /// descarta o ponteiro, leitura vazia não zera nada, e pasta que não foi lida desta vez
    /// (ou saiu da configuração) conserva o que tinha.
    /// </summary>
    private static Dictionary<string, EstadoDaPasta> ProgressoDasPastas(
        EstadoDaCaixa? guardado, IReadOnlyList<LeituraDePasta> extras)
    {
        var pastas = guardado?.Pastas != null
            ? new Dictionary<string, EstadoDaPasta>(guardado.Pastas)
            : new Dictionary<string, EstadoDaPasta>();

        foreach (var e in extras)
        {
            if (e.UidValidity == 0) continue;

            pastas.TryGetValue(e.Pasta, out var anterior);
            bool renumerou = anterior != null && anterior.UidValidity != e.UidValidity;

            pastas[e.Pasta] = new EstadoDaPasta
            {
                UidValidity = e.UidValidity,
                LastTriagedUid = renumerou || anterior == null
                    ? e.UltimoUid
                    : Math.Max(anterior.LastTriagedUid, e.UltimoUid)
            };
        }

        return pastas;
    }

    /// <summary>
    /// As mensagens das pastas extras que ainda não vieram da INBOX nem de outra pasta. A mesma
    /// mensagem num rótulo e na caixa de entrada tem UIDs diferentes e o mesmo X-GM-MSGID;
    /// triar as duas triplicaria o aviso. Sem id (servidor que não é Gmail) não há como saber, e
    /// a mensagem entra.
    /// </summary>
    private static IEnumerable<MensagemDeEmail> SemRepetidas(
        IReadOnlyList<LeituraDePasta> extras, IReadOnlyList<MensagemDeEmail> daInbox)
    {
        var vistos = new HashSet<string>(
            daInbox.Where(m => m.IdGmail.Length > 0).Select(m => m.IdGmail), StringComparer.Ordinal);

        foreach (var m in extras.SelectMany(e => e.Mensagens))
            if (m.IdGmail.Length == 0 || vistos.Add(m.IdGmail))
                yield return m;
    }

    /// <summary>
    /// Repovoa <see cref="Ultimo"/> a partir do que está gravado, na abertura do programa.
    /// <para>
    /// O digesto vive em memória e morre com o processo. Os VEREDITOS, não: eles ficam em
    /// <see cref="ArquivoDeConversas"/> desde que o arquivo por conversa passou a existir. Sem
    /// esta leitura, reabrir o AIB mostrava caixa vazia com o trabalho todo no disco — e a
    /// passada seguinte NÃO trazia nada de volta, porque o ponteiro de UID já tinha avançado e
    /// só mensagem nova é triada. Na prática, cada reinicialização apagava a triagem da tela
    /// para sempre.
    /// </para>
    /// <para>
    /// NÃO é uma passada: nada foi lido do servidor agora, nada foi descartado agora, e por
    /// isso <c>Lidas</c> e <c>Descartadas</c> ficam zerados — escrever "21 lidas" aqui seria
    /// creditar a este arranque o trabalho do anterior. Também NÃO dispara <c>Pronto</c>: o
    /// orbe anunciaria e-mail velho como novidade toda vez que o programa abrisse.
    /// </para>
    /// <para>
    /// Com <c>MailJournalDays = 0</c> não há diário e não há o que restaurar — é a regra 3
    /// estrita, e ela continua valendo aqui.
    /// </para>
    /// </summary>
    /// <returns>Quantas linhas voltaram para a tela.</returns>
    public int Reconstituir()
    {
        try
        {
            var config = _settings.LoadSettings();
            if (config.MailJournalDays <= 0) return 0;

            var itens = new List<MailSummary>();

            foreach (var g in _conversas.Guardadas())
            {
                var e = g.Estado;

                // BAIXA não vai para a tela, aqui pelo MESMO motivo da passada viva: mostrar
                // tudo o que se leu é o oposto de triar. Se as duas regras divergissem, a
                // caixa mudaria de conteúdo só por ter reiniciado.
                if (!Enum.TryParse<MailUrgency>(e.Urgencia, true, out var urgencia)) continue;

                // O piso ANTES do corte da baixa: a resposta a uma conversa sua tem de voltar
                // do disco como voltou da passada viva.
                urgencia = Piso(urgencia, e.Iniciada);
                if (urgencia == MailUrgency.Baixa) continue;

                itens.Add(new MailSummary(
                    Name: e.Assunto,
                    Description: e.Resumo,
                    Urgency: urgencia,
                    // Era "": o botão "Abrir no Gmail" das conversas que voltavam do disco não
                    // abria nada.
                    Url: LinkDoEmail.Para(g.Conta, g.ThreadId),
                    Account: g.Conta,
                    LastMessageAt: e.UltimaEm == default ? default : e.UltimaEm.ToLocalTime(),
                    MessageCount: Math.Max(1, e.Mensagens),
                    AwaitingMe: e.EsperandoVoce,
                    ThreadId: g.ThreadId,
                    De: e.De,
                    // A chave gravada é conta|uid:N quando não há thread. Sem recuperar o N,
                    // a conversa com a IA de toda linha sem thread voltaria a ser uma só.
                    Uid: string.IsNullOrWhiteSpace(g.ThreadId)
                        ? ArquivoDeConversas.UidDaChave(g.Chave)
                        : 0,
                    Iniciada: e.Iniciada));
            }

            // As ignoradas ficam de fora também no arranque: sem isto, cada reinicialização
            // devolvia à tela tudo o que o usuário tinha mandado ignorar.
            var (visiveis, ignoradas) = _ignoradas.Filtrar(itens);
            if (ignoradas > 0)
                Console.WriteLine($"[VIGIA] {ignoradas} conversa(s) ignorada(s) por você ficaram fora da tela.");

            if (visiveis.Count == 0) return 0;

            Ultimo = new DigestoDeEmail(
                Ordenar(visiveis),
                Lidas: 0,
                Descartadas: Array.Empty<Descartada>(),
                Rajadas: Array.Empty<Rajada>(),
                QuandoUtc: visiveis.Max(i => i.LastMessageAt).ToUniversalTime());

            Console.WriteLine($"[VIGIA] {visiveis.Count} conversa(s) de volta do disco.");
            return visiveis.Count;
        }
        catch (Exception ex)
        {
            // Caixa vazia é ruim; não abrir é pior. Restaurar é conforto, não pré-requisito.
            Console.WriteLine($"[VIGIA] não consegui reconstituir a caixa — " +
                              $"{ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Tira as vencidas que JÁ TIVERAM resposta. A vencida fica no arquivo para a lista
    /// "Aguardando retorno" — mas, respondida, ela não aguarda mais nada, e guardá-la só faria o
    /// arquivo crescer para sempre.
    /// </summary>
    private IReadOnlyList<VigiaDeThread> SemAsRespondidas(IReadOnlyList<VigiaDeThread> vigias, DateTime agoraUtc)
    {
        if (!vigias.Any(v => v.Vencida(agoraUtc))) return vigias;

        var respondidas = new HashSet<string>(
            _conversas.Guardadas().Where(g => g.Estado.EsperandoVoce).Select(g => g.ThreadId),
            StringComparer.Ordinal);

        return vigias.Where(v => !(v.Vencida(agoraUtc) && respondidas.Contains(v.Thrid))).ToList();
    }

    /// <summary>
    /// A seção "Aguardando retorno": as conversas vigiadas em que a última palavra é sua.
    /// <para>
    /// Vigia (o prazo) cruzada com o histórico (assunto, destinatário, quem iniciou). Sem
    /// histórico — diário desligado — a linha sai sem assunto e sem conta, mas sai: o prazo é
    /// o que importa, e ele mora na vigia.
    /// </para>
    /// <para>
    /// Ordem: vencida, vencendo e, dentro de cada uma, a mais recente primeiro. É a ordem do
    /// que pede decisão sua; a tela mostra as três primeiras.
    /// </para>
    /// </summary>
    public IReadOnlyList<EsperaDeRetorno> Esperas(DateTime? agora = null)
    {
        var agoraUtc = agora ?? DateTime.UtcNow;

        try
        {
            var vigias = _vigias.Ler().Where(v => !v.Parada).ToList();
            if (vigias.Count == 0) return Array.Empty<EsperaDeRetorno>();

            var guardadas = _conversas.Guardadas()
                .Where(g => g.ThreadId.Length > 0)
                .GroupBy(g => g.ThreadId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var saida = new List<EsperaDeRetorno>();

            foreach (var v in vigias)
            {
                guardadas.TryGetValue(v.Thrid, out var g);

                // A outra parte já respondeu: a conversa está em "Para você responder".
                if (g != null && g.Estado.EsperandoVoce) continue;

                saida.Add(new EsperaDeRetorno(
                    Conta: g?.Conta ?? "",
                    ThreadId: v.Thrid,
                    Assunto: g?.Estado.Assunto ?? "",
                    Para: g?.Estado.Para ?? "",
                    EnviadaEm: v.RespondidaEm,
                    Ate: v.Ate,
                    Mensagens: Math.Max(1, g?.Estado.Mensagens ?? 1),
                    Iniciada: g?.Estado.Iniciada ?? false));
            }

            return saida
                .OrderByDescending(e => e.Vencida(agoraUtc))
                .ThenByDescending(e => e.Vencendo(agoraUtc))
                .ThenByDescending(e => e.EnviadaEm)
                .ToList();
        }
        catch (Exception ex)
        {
            // A seção é conforto; a caixa não pode deixar de abrir por causa dela.
            Console.WriteLine($"[VIGIA] não consegui montar as conversas em espera — {ex.GetType().Name}: {ex.Message}");
            return Array.Empty<EsperaDeRetorno>();
        }
    }

    /// <summary>"+7 dias" de uma espera: mais uma semana, contada de hoje se já venceu.</summary>
    public bool EstenderEspera(string thrid)
    {
        bool feito = _vigias.Estender(thrid, VigiasDoEmail.DiasDeVigia, DateTime.UtcNow);
        Console.WriteLine($"[VIGIA] espera estendida por você: {(feito ? "ok" : "conversa não achada")}.");
        return feito;
    }

    /// <summary>"Parar de vigiar" e "Dispensar": a conversa sai da seção e do funil.</summary>
    public bool PararEspera(string thrid)
    {
        bool feito = _vigias.Parar(thrid);
        Console.WriteLine($"[VIGIA] espera parada por você: {(feito ? "ok" : "conversa não achada")}.");
        return feito;
    }

    /// <summary>
    /// A urgência mínima de uma conversa que VOCÊ começou: Média.
    /// <para>
    /// Caso real (16/10/2026): duas propostas de parceria enviadas pelo usuário, "extremamente
    /// importantes". Uma resposta curta ("recebido, vamos analisar") seria lida pelo modelo como
    /// sem pedido, marcada Baixa e sumiria da tela — justamente a resposta que ele esperava.
    /// O modelo pode subir; descer abaixo de Média, não.
    /// </para>
    /// </summary>
    public static MailUrgency Piso(MailUrgency urgencia, bool iniciada) =>
        iniciada && urgencia < MailUrgency.Media ? MailUrgency.Media : urgencia;

    /// <summary>O resumo de uma resposta que a sondagem pôs na tela antes de o modelo ler.</summary>
    public const string RespostaPendente = "Resposta recebida. O resumo sai no próximo digest.";

    /// <summary>
    /// Põe na tela, NA HORA, a resposta a uma conversa que você começou — sem esperar o digest.
    /// <para>
    /// A sondagem não chama o modelo, e por isso a resposta entra com o resumo pendente e
    /// urgência Média (o piso). O digest seguinte a tria normalmente — esta anotação tem origem
    /// <c>sondagem</c>, e a dele, <c>vigia</c>, entra ao lado sem contar a mensagem duas vezes.
    /// Sem isto, a resposta que chega às 10h esperava o digest das 12:55 para aparecer.
    /// </para>
    /// <para>
    /// Só quem tem histórico: é ele que diz quem iniciou. Com <c>MailJournalDays = 0</c> não há
    /// histórico, e a resposta espera o digest como qualquer outra.
    /// </para>
    /// </summary>
    private void AnunciarRespostas(IReadOnlyList<MensagemDeEmail> lidas, UserAppSettings config)
    {
        if (config.MailJournalDays <= 0) return;

        var meus = new HashSet<string>(
            EnderecosDoUsuario(config).Select(ConversaDeEmail.Endereco),
            StringComparer.OrdinalIgnoreCase);

        var novas = new Dictionary<string, MailSummary>(StringComparer.Ordinal);

        foreach (var m in lidas.OrderBy(m => m.RecebidaUtc))
        {
            if (string.IsNullOrWhiteSpace(m.ThreadId)) continue;
            if (meus.Contains(ConversaDeEmail.Endereco(m.De))) continue;

            string chave = ArquivoDeConversas.Chave(m.Conta, m.ThreadId, 0);
            var entradas = _conversas.Ler(chave);

            // Já anotada (por esta sondagem antes, ou por um digest): não é novidade. A
            // sondagem relê o mesmo trecho até o digest, e sem isto anunciaria a cada 20 min.
            if (entradas.Count == 0 || entradas.Any(e => !e.Minha && e.Uid == m.Uid)) continue;
            if (!ArquivoDeConversas.Resumir(entradas).Iniciada) continue;

            _conversas.Anotar(chave, new EntradaDaConversa(
                ArquivoDeConversas.Agora(m.RecebidaUtc), m.Uid, m.De, m.Assunto,
                nameof(MailUrgency.Media), RespostaPendente,
                Minha: EhDaPropriaConta(m), Origem: "sondagem"), config.MailJournalDays);

            var estado = _conversas.EstadoDe(chave);
            if (estado == null) continue;

            novas[chave] = new MailSummary(
                Name: estado.Assunto,
                Description: RespostaPendente,
                Urgency: MailUrgency.Media,
                Url: LinkDoEmail.Para(m.Conta, m.ThreadId),
                Account: m.Conta,
                LastMessageAt: estado.UltimaEm.ToLocalTime(),
                MessageCount: Math.Max(1, estado.Mensagens),
                AwaitingMe: true,
                ThreadId: m.ThreadId,
                De: m.De,
                Iniciada: true);
        }

        if (novas.Count == 0) return;

        var visiveis = _ignoradas.Filtrar(novas.Values.ToList()).Visiveis;
        if (visiveis.Count == 0) return;

        var trocadas = new HashSet<string>(
            visiveis.Select(i => ArquivoDeConversas.Chave(i.Account, i.ThreadId, 0)), StringComparer.Ordinal);

        Ultimo = Ultimo with
        {
            Itens = Ordenar(Ultimo.Itens
                .Where(i => !trocadas.Contains(ArquivoDeConversas.Chave(i.Account, i.ThreadId, 0)))
                .Concat(visiveis))
        };

        Console.WriteLine($"[VIGIA] {visiveis.Count} resposta(s) a conversa(s) que você iniciou — " +
                          "na tela antes do digest.");

        // O aviso leva SÓ as respostas: o orbe mostraria a caixa inteira como se fosse novidade.
        Pronto?.Invoke(new DigestoDeEmail(
            visiveis, visiveis.Count, Array.Empty<Descartada>(), Array.Empty<Rajada>(), DateTime.UtcNow));
    }

    /// <summary>
    /// A ordem da tela: urgência decrescente e, dentro do nível, a mais recente no topo.
    /// <para>
    /// Um lugar só para a passada viva e para o que volta do disco. Enquanto a ordenação morava
    /// na View, ela sumiu junto com a aba do painel e a lista da área central passou a sair na
    /// ordem em que o agrupamento devolveu.
    /// </para>
    /// </summary>
    public static IReadOnlyList<MailSummary> Ordenar(IEnumerable<MailSummary> itens) =>
        itens.OrderByDescending(i => i.Urgency)
             .ThenByDescending(i => i.LastMessageAt)
             .ToList();

    private DigestoDeEmail Publicar(DigestoDeEmail digesto)
    {
        // As que o usuário mandou ignorar saem da tela e do orbe, e entram na lista de
        // descartados com o motivo: a regra 6 não aceita que algo suma sem deixar rastro. Uma
        // resposta nova numa conversa ignorada NÃO sai — ver ConversasIgnoradas.Filtrar.
        var (visiveis, ignoradas) = _ignoradas.Filtrar(digesto.Itens);
        if (ignoradas > 0)
        {
            digesto = digesto with
            {
                Itens = visiveis,
                Descartadas = digesto.Descartadas
                    .Append(new Descartada("(você)", $"{ignoradas} conversa(s) ignorada(s)",
                        "ignorada por você; volta quando chegar mensagem nova", ignoradas))
                    .ToList()
            };
        }

        // MensagensDescartadas, e não Descartadas.Count: a linha da triagem vale por dezenas.
        Console.WriteLine($"[VIGIA] {digesto.Lidas} lida(s), {digesto.Itens.Count} na tela, " +
                          $"{digesto.MensagensDescartadas} descartada(s) em " +
                          $"{digesto.Descartadas.Count} linha(s), {digesto.Rajadas.Count} rajada(s).");

        // Sondagem sem novidade não apaga o digest da manhã: a lista continua mostrando o
        // que ainda não foi tratado, em vez de esvaziar sozinho às 9h20.
        //
        // E um digest com novidade SOMA à lista, não a substitui: cada passada só tria o que
        // chegou depois da anterior, então trocar tudo pelos itens dela deixava a tela com três
        // linhas no lugar das dezenas que já estavam ali (visto ao rodar "Ler os e-mails agora"
        // com a caixa cheia). A conversa que voltou a ser triada troca a linha antiga pela nova.
        if (digesto.Itens.Count > 0 || digesto.Rajadas.Count > 0)
        {
            var trocadas = new HashSet<string>(
                digesto.Itens.Select(ArquivoDeConversas.ChaveDaConversa), StringComparer.Ordinal);

            var mantidas = _ignoradas.Filtrar(
                Ultimo.Itens.Where(i => !trocadas.Contains(ArquivoDeConversas.ChaveDaConversa(i))).ToList())
                .Visiveis;

            Ultimo = digesto with { Itens = Ordenar(mantidas.Concat(digesto.Itens)) };
        }

        if (digesto.TemAlgoADizer) Pronto?.Invoke(digesto);
        return digesto;
    }

    public void Dispose()
    {
        Parar();
        try { _parada.Cancel(); } catch { }
        _parada.Dispose();
    }
}
