using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace AIB.Services.Mail;

/// <summary>
/// O cliente IMAP de verdade — §9 passo 4 de tela-configuracoes.
/// <para>
/// SOMENTE LEITURA, e não por disciplina: a INBOX é aberta com
/// <see cref="FolderAccess.ReadOnly"/>, que manda <c>EXAMINE</c> em vez de <c>SELECT</c>. Num
/// EXAMINE o servidor não altera flag nenhuma, então nem um <c>FETCH BODY[]</c> por engano
/// marcaria mensagem como lida. A regra 1 do vigia pede <c>BODY.PEEK</c> sempre; abrir a pasta
/// em modo de leitura é a mesma garantia um nível acima, onde ela não depende de nós
/// lembrarmos.
/// </para>
/// <para>
/// Além disso não se baixa corpo de mensagem: o <c>Fetch</c> pede envelope e flags, que são
/// <c>FETCH (UID FLAGS ENVELOPE)</c>. Nada do conteúdo entra em memória, em disco ou em log.
/// </para>
/// </summary>
public sealed class MailKitMailService : IMailService
{
    /// <summary>§9 passo 4: quinze segundos por caixa. Servidor mudo não segura a tela.</summary>
    private readonly TimeSpan _paciencia;

    /// <param name="segundosDeEspera">
    /// Quanto esperar por caixa. Configurável porque só importa em rede ruim — e é exatamente
    /// em rede ruim que quinze segundos deixam de bastar.
    /// </param>
    public MailKitMailService(int segundosDeEspera = UserAppSettings.PadraoDoTempoLimiteImapEmSegundos)
    {
        if (segundosDeEspera < 1) segundosDeEspera = 1;
        _paciencia = TimeSpan.FromSeconds(segundosDeEspera);
    }

    /// <summary>
    /// O que desce do servidor: identificador, flags e data de chegada —
    /// <c>FETCH (UID FLAGS INTERNALDATE)</c>. Nem corpo, nem assunto, nem remetente.
    /// </summary>
    private const MessageSummaryItems ItensDaVarredura =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate;

    public bool Disponivel => true;

    public string MotivoDaIndisponibilidade => "";

    // ─────────────────────────────────────────────────────────────────────────
    // Login
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tenta os candidatos de <see cref="ImapHostGuesser"/> em ordem e para no primeiro que
    /// autenticar.
    /// <para>
    /// Os três modos de falha que a §6.5 manda distinguir chegam do servidor como o mesmo tipo
    /// de erro genérico se ninguém os separar: IMAP desligado no Gmail, senha de app errada e
    /// conta bloqueada pelo admin. A escada abaixo separa pelo ESTÁGIO em que a coisa quebrou —
    /// conectar, autenticar ou abrir a INBOX — que é o único sinal confiável que existe.
    /// </para>
    /// </summary>
    public async Task<MailLoginResult> TestLoginAsync(string endereco, string senhaDeApp, CancellationToken ct)
    {
        var candidatos = ImapHostGuesser.Candidatos(endereco);

        if (candidatos.Count == 0)
            return new MailLoginResult(false, default, $"não encontramos o servidor de {endereco}", false);

        string ultimoErroDeAutenticacao = "";
        bool algumConectou = false;

        foreach (var candidato in candidatos)
        {
            ct.ThrowIfCancellationRequested();

            using var cliente = NovoCliente();

            try
            {
                await cliente.ConnectAsync(candidato.Host, candidato.Port,
                    candidato.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Host que não existe é o caso NORMAL aqui: a dedução tenta imap.{dominio} e
                // mail.{dominio} antes do Gmail, e num domínio de Workspace os dois primeiros
                // não respondem mesmo. Só vira erro se nenhum responder.
                Console.WriteLine($"[EMAIL] {candidato.Host}:{candidato.Port} não respondeu ({ex.GetType().Name}).");
                continue;
            }

            algumConectou = true;

            try
            {
                await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);
            }
            catch (AuthenticationException ex)
            {
                // A mensagem do servidor vai para o CONSOLE, nunca para a tela: o Gmail devolve
                // um texto longo com link de ajuda, e §3.12 pede linguagem de usuário na linha.
                Console.WriteLine($"[EMAIL] {candidato.Host}: autenticação recusada — {ex.Message}");
                ultimoErroDeAutenticacao = MensagemDeAutenticacao(ex.Message);
                await DesconectarAsync(cliente).ConfigureAwait(false);
                continue;
            }

            try
            {
                // Abrir a INBOX é o que separa "senha ok" de "IMAP habilitado". Uma conta pode
                // autenticar e ainda assim não ter acesso à pasta.
                await cliente.Inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EMAIL] {candidato.Host}: INBOX inacessível — {ex.Message}");
                await DesconectarAsync(cliente).ConfigureAwait(false);
                return new MailLoginResult(false, candidato,
                    "entrou, mas a caixa de entrada está inacessível — o IMAP pode estar desligado", false);
            }

            await DesconectarAsync(cliente).ConfigureAwait(false);
            return new MailLoginResult(true, candidato, "", Verificado: true);
        }

        if (!algumConectou)
            return new MailLoginResult(false, default,
                $"não encontramos o servidor de {endereco}", false);

        return new MailLoginResult(false, default,
            ultimoErroDeAutenticacao.Length > 0
                ? ultimoErroDeAutenticacao
                : "senha de app recusada — gere uma nova e tente de novo",
            false);
    }

    /// <summary>
    /// Traduz o que o servidor disse para uma frase acionável.
    /// <para>
    /// O Gmail é específico o suficiente para valer a leitura: ele avisa quando o IMAP está
    /// desligado e quando a senha comum foi usada no lugar da senha de app. As duas coisas têm
    /// conserto diferente, e mandar "senha recusada" nas duas manda o usuário para o lado errado.
    /// </para>
    /// </summary>
    public static string MensagemDeAutenticacao(string doServidor)
    {
        string m = (doServidor ?? "").ToLowerInvariant();

        if (m.Contains("imap access is disabled") || m.Contains("imap is disabled"))
            return "o IMAP está desligado nesta conta — ative em Gmail > Configurações > POP/IMAP";

        if (m.Contains("application-specific password") || m.Contains("app password"))
            return "esta conta exige senha de app — a senha normal não serve aqui";

        if (m.Contains("account has been disabled") || m.Contains("disabled by administrator"))
            return "conta bloqueada pelo administrador do domínio";

        return "senha de app recusada — gere uma nova e tente de novo";
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Varredura
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<MailScanResult> VarrerAsync(
        string endereco,
        string senhaDeApp,
        ImapEndpoint endpoint,
        DateTime desdeUtc,
        EstadoDaCaixa? guardado,
        CancellationToken ct)
    {
        using var cliente = NovoCliente();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            // READONLY: EXAMINE em vez de SELECT. O servidor não muda flag nenhuma nesta sessão.
            var inbox = cliente.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            // O selo de validade de AGORA. Só aqui dá para saber se o estado guardado ainda
            // descreve esta caixa — por isso a decisão entre as duas buscas mora neste método, e
            // não em quem chamou.
            uint validade = inbox.UidValidity;
            bool incremental = guardado != null && guardado.ServeParaPartir(validade);

            var uids = incremental
                ? await inbox.SearchAsync(AcimaDe(guardado!.LastUid), ct).ConfigureAwait(false)
                // O SINCE conta em DIAS e pela hora do SERVIDOR, então a busca por data sai com
                // um dia de folga: pedir a data exata perderia mensagem na virada de fuso. O
                // excesso é aparado logo abaixo, pelo NaJanela.
                : await inbox.SearchAsync(SearchQuery.DeliveredAfter(desdeUtc.Date.AddDays(-1)), ct)
                    .ConfigureAwait(false);

            // FETCH (UID FLAGS INTERNALDATE). NÃO é BODY[] — nada do conteúdo desce, e nada é
            // marcado como lido.
            var resumos = uids.Count == 0
                ? new List<IMessageSummary>()
                : (await inbox.FetchAsync(uids, ItensDaVarredura, ct).ConfigureAwait(false)).ToList();

            // O aparo por data vale SÓ na busca por data. Na incremental, UID acima do último
            // lido JÁ significa "chegou depois", e filtrar por data ali esconderia mensagem
            // recebida agora com carimbo antigo — o que acontece em migração de caixa e em
            // APPEND. O critério da busca e o critério do corte têm de ser o mesmo.
            if (!incremental)
                resumos = resumos.Where(r => NaJanela(r.InternalDate, desdeUtc)).ToList();

            int naoLidas = resumos.Count(r => r.Flags.HasValue && !r.Flags.Value.HasFlag(MessageFlags.Seen));

            // Zero aqui significa "não vi nada", e NÃO "recomece do zero". Quem decide o que
            // guardar é o chamador.
            uint ultimoUid = resumos.Count == 0 ? 0 : resumos.Max(r => r.UniqueId.Id);

            await DesconectarAsync(cliente).ConfigureAwait(false);

            return new MailScanResult(true, resumos.Count, naoLidas, incremental, validade, ultimoUid, "");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[EMAIL] {endereco}: varredura falhou — {ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return new MailScanResult(false, 0, 0, false, 0, 0, "não consegui ler a caixa agora");
        }
    }

    /// <summary>
    // ─────────────────────────────────────────────────────────────────────────
    // Leitura com conteúdo — o que a triagem lê
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// O que desce quando o vigia vai TRIAR: além de identificador, flags e data, o envelope
    /// (remetente, destinatários, assunto), a estrutura do corpo e os dois campos que o Gmail
    /// dá de graça — a conversa e os rótulos.
    /// <para>
    /// Os rótulos são o degrau 0 do funil: Promoções, Social, Atualizações e Fóruns já vêm
    /// classificados pelo servidor, e o <c>\Important</c> também. Não há por que reimplementar
    /// heurística de newsletter aqui.
    /// </para>
    /// </summary>
    /// <summary>
    /// De quantas mensagens o corpo é baixado numa passada, das mais recentes para trás.
    /// <para>
    /// Não é economia de disco: é o tempo até o primeiro digest sair. Baixar corpo de tudo o
    /// que se acumulou desde a última leitura deixaria o vigia minutos preso no IMAP antes de
    /// acordar o modelo. E o que não desce não pode vazar.
    /// </para>
    /// </summary>
    public const int TetoDeCorpos = 40;

    private const MessageSummaryItems ItensDaTriagem =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Flags |
        MessageSummaryItems.InternalDate | MessageSummaryItems.Envelope |
        MessageSummaryItems.BodyStructure |
        MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailLabels |
        MessageSummaryItems.GMailMessageId;

    /// <summary>
    /// O FETCH da triagem, com os três headers que denunciam disparo para lista.
    /// <para>
    /// Pede header POR NOME, e não <see cref="MessageSummaryItems.Headers"/>: nomeados viram um
    /// <c>BODY.PEEK[HEADER.FIELDS (...)]</c>, que traz três linhas; o outro baixaria o cabeçalho
    /// inteiro de cada mensagem — dezenas de linhas de Received e DKIM que ninguém lê.
    /// </para>
    /// <para>
    /// Continua PEEK, continua dentro do EXAMINE: nada é marcado como lido.
    /// </para>
    /// <para>
    /// Público porque é puro e não precisa de servidor: é o único jeito de um ensaio conferir
    /// que o pedido sai montado, e foi exatamente aqui que um NullReferenceException derrubou
    /// a leitura de uma caixa inteira sem que a suíte visse.
    /// </para>
    /// </summary>
    public static FetchRequest PedidoDaTriagem()
    {
        // O HeaderSet e CONSTRUIDO aqui, e nao presumido. FetchRequest.Headers nasce null nos
        // dois construtores do MailKit 4.17 — verificado por reflexao —, e a versao anterior
        // deste metodo chamava Add() direto na propriedade. O NullReferenceException estourava
        // antes de tocar o servidor, e a caixa inteira voltava vazia com "leitura falhou".
        var pedido = new FetchRequest(ItensDaTriagem)
        {
            Headers = new HeaderSet
            {
                HeaderId.ListUnsubscribe,
                HeaderId.ListId,
                HeaderId.Precedence
            }
        };

        return pedido;
    }

    public async Task<LeituraDaCaixa> LerAsync(
        string endereco,
        string senhaDeApp,
        ImapEndpoint endpoint,
        DateTime desdeUtc,
        EstadoDaCaixa? guardado,
        string enderecoDoUsuario,
        CancellationToken ct)
    {
        using var cliente = NovoCliente();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            var inbox = cliente.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            // Parte do ponteiro da TRIAGEM, não do da contagem. Eram o mesmo campo, e o
            // resultado era que abrir a tela de configurações contava as mensagens, avançava o
            // marcador e o vigia encontrava a caixa "em dia" sem ter triado nada.
            bool incremental = guardado != null && guardado.ServeParaTriar(inbox.UidValidity);

            var uids = incremental
                ? await inbox.SearchAsync(AcimaDe(guardado!.LastTriagedUid), ct).ConfigureAwait(false)
                : await inbox.SearchAsync(SearchQuery.DeliveredAfter(desdeUtc.Date.AddDays(-1)), ct)
                    .ConfigureAwait(false);

            if (uids.Count == 0)
            {
                await DesconectarAsync(cliente).ConfigureAwait(false);
                return new LeituraDaCaixa(Array.Empty<MensagemDeEmail>(), inbox.UidValidity);
            }

            var resumos = await inbox.FetchAsync(uids, PedidoDaTriagem(), ct).ConfigureAwait(false);

            var candidatas = resumos
                .Where(r => incremental || NaJanela(r.InternalDate, desdeUtc))
                .OrderByDescending(r => r.InternalDate ?? DateTimeOffset.MinValue)
                .ToList();

            var lidas = new List<MensagemDeEmail>();
            string eu = (enderecoDoUsuario ?? endereco ?? "").Trim().ToLowerInvariant();
            int comCorpo = 0;

            foreach (var r in candidatas)
            {
                ct.ThrowIfCancellationRequested();

                // O CORPO só desce das mais recentes. Uma caixa com 700 mensagens acumuladas
                // significaria 700 downloads antes de qualquer triagem começar — minutos de
                // IMAP para um lote que, no fim, leva 25 mensagens ao modelo. As demais entram
                // com envelope e flags, que é o que o funil usa para decidir; se alguma delas
                // subir, ela chega ao modelo com assunto e remetente, sem corpo.
                string corpo = comCorpo < TetoDeCorpos
                    ? await CorpoAsync(inbox, r, ct).ConfigureAwait(false)
                    : "";

                if (corpo.Length > 0) comCorpo++;
                lidas.Add(Converter(r, eu, corpo));
            }

            uint validade = inbox.UidValidity;
            await DesconectarAsync(cliente).ConfigureAwait(false);

            Console.WriteLine($"[VIGIA] {endereco}: {lidas.Count} mensagem(ns) para triar, " +
                              $"{comCorpo} com corpo. " +
                              (incremental
                                  ? $"a partir do UID {guardado!.LastTriagedUid}."
                                  : "primeira triagem, pela data."));

            return new LeituraDaCaixa(lidas, validade);
        }
        catch (OperationCanceledException)
        {
            await DesconectarAsync(cliente).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // O ENDEREÇO vai para o log; o conteúdo nunca. Regra 3 do vigia vale também para o
            // caminho de erro, que é onde é mais fácil esquecer dela.
            Console.WriteLine($"[VIGIA] {endereco}: leitura falhou — {ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return LeituraDaCaixa.Nada;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Pastas além da INBOX
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> ListarPastasAsync(
        string endereco, string senhaDeApp, ImapEndpoint endpoint, CancellationToken ct)
    {
        using var cliente = NovoCliente();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            var todas = await cliente.GetFoldersAsync(cliente.PersonalNamespaces[0], false, ct)
                .ConfigureAwait(false);

            var nomes = todas
                .Where(p => OferecePasta(p))
                .Select(p => p.FullName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            await DesconectarAsync(cliente).ConfigureAwait(false);
            return nomes;
        }
        catch (OperationCanceledException)
        {
            await DesconectarAsync(cliente).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[EMAIL] {endereco}: não consegui listar as pastas — {ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Se a tela pode oferecer a pasta. Fora: a que não guarda mensagem (só agrupa), a INBOX
    /// (sempre lida), Enviados (tem leitura própria), Rascunhos, Spam, Lixeira e "Todos os
    /// e-mails" do Gmail: ela tem tudo o que não é Spam nem Lixeira, e escolhida traria de volta à
    /// triagem cada conversa arquivada da janela. A releitura de uma conversa já a usa por conta
    /// própria (<see cref="AcrescentarSemRepetir"/>).
    /// </summary>
    private static bool OferecePasta(IMailFolder pasta) => OferecePasta(pasta.FullName, pasta.Attributes);

    /// <inheritdoc cref="OferecePasta(IMailFolder)"/>
    public static bool OferecePasta(string nome, FolderAttributes atributos)
    {
        if (atributos.HasFlag(FolderAttributes.NoSelect)) return false;
        if (string.Equals(nome, "INBOX", StringComparison.OrdinalIgnoreCase)) return false;

        const FolderAttributes fora = FolderAttributes.Sent | FolderAttributes.Drafts |
                                      FolderAttributes.Junk | FolderAttributes.Trash |
                                      FolderAttributes.All;
        return (atributos & fora) == 0;
    }

    public async Task<IReadOnlyList<LeituraDePasta>> LerPastasAsync(
        string endereco,
        string senhaDeApp,
        ImapEndpoint endpoint,
        DateTime desdeUtc,
        EstadoDaCaixa? guardado,
        string enderecoDoUsuario,
        IReadOnlyList<string> pastas,
        CancellationToken ct)
    {
        if (pastas == null || pastas.Count == 0) return Array.Empty<LeituraDePasta>();

        using var cliente = NovoCliente();
        var saida = new List<LeituraDePasta>();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            string eu = (enderecoDoUsuario ?? endereco ?? "").Trim().ToLowerInvariant();
            var indices = PastasDoEmail.Indices(pastas);
            int comCorpo = 0;

            foreach (string nome in pastas)
            {
                ct.ThrowIfCancellationRequested();

                // Uma pasta que sumiu (apagada no Gmail) não derruba as outras.
                try
                {
                    var pasta = await cliente.GetFolderAsync(nome, ct).ConfigureAwait(false);
                    await pasta.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

                    var estado = guardado != null && guardado.Pastas.TryGetValue(nome, out var g) ? g : null;
                    bool incremental = estado != null && estado.ServeParaTriar(pasta.UidValidity);

                    var uids = incremental
                        ? await pasta.SearchAsync(AcimaDe(estado!.LastTriagedUid), ct).ConfigureAwait(false)
                        : await pasta.SearchAsync(SearchQuery.DeliveredAfter(desdeUtc.Date.AddDays(-1)), ct)
                            .ConfigureAwait(false);

                    var lidas = new List<MensagemDeEmail>();
                    uint ultimo = 0;

                    if (uids.Count > 0)
                    {
                        var resumos = await pasta.FetchAsync(uids, PedidoDaTriagem(), ct).ConfigureAwait(false);

                        // O ponteiro avança por TUDO o que a busca trouxe, e não só pelo que cabe
                        // na janela: o que ficou de fora não pode voltar na passada seguinte.
                        ultimo = resumos.Select(r => r.UniqueId.Id).DefaultIfEmpty(0u).Max();

                        // A janela vale SEMPRE aqui, ao contrário da INBOX. Numa pasta do Gmail o
                        // UID nasce quando o rótulo é aplicado, não quando o e-mail chegou: um
                        // filtro aplicado a conversas existentes (ou um rótulo novo) dá UID novo a
                        // mensagem de meses atrás, e "UID acima do ponteiro" a trazia como se fosse
                        // nova — 401 mensagens de junho a setembro numa passada só.
                        var candidatas = resumos
                            .Where(r => NaJanela(r.InternalDate, desdeUtc))
                            .OrderByDescending(r => r.InternalDate ?? DateTimeOffset.MinValue)
                            .ToList();

                        foreach (var r in candidatas)
                        {
                            ct.ThrowIfCancellationRequested();

                            // Zero é UID que não cabe no índice da pasta: fica de fora em vez de
                            // colidir com outra mensagem.
                            if (PastasDoEmail.Codificar(indices[nome], r.UniqueId.Id) == 0) continue;

                            string corpo = comCorpo < TetoDeCorpos
                                ? await CorpoAsync(pasta, r, ct).ConfigureAwait(false)
                                : "";

                            if (corpo.Length > 0) comCorpo++;
                            lidas.Add(Converter(r, eu, corpo, indices[nome]));
                        }
                    }

                    Console.WriteLine($"[VIGIA] {endereco}: pasta {nome} — {lidas.Count} mensagem(ns) para triar" +
                                      (incremental ? $", a partir do UID {estado!.LastTriagedUid}." : ", pela data."));

                    saida.Add(new LeituraDePasta(nome, lidas, pasta.UidValidity, ultimo));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[VIGIA] {endereco}: pasta {nome} ilegível — {ex.GetType().Name}: {ex.Message}");
                }
            }

            await DesconectarAsync(cliente).ConfigureAwait(false);
            return saida;
        }
        catch (OperationCanceledException)
        {
            await DesconectarAsync(cliente).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VIGIA] {endereco}: pastas ilegíveis — {ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return saida;
        }
    }

    /// <summary>
    /// O texto da mensagem, já encurtado.
    /// <para>
    /// Busca a parte de TEXTO, nunca o HTML nem os anexos: um e-mail de marketing tem 300 KB de
    /// HTML e nada dentro, e baixar anexo de uma caixa inteira para resumir seria trocar a
    /// leitura por um download.
    /// </para>
    /// <para>
    /// O MailKit pede a parte com <c>BODY.PEEK</c>, e a pasta já está em EXAMINE: dois níveis
    /// garantindo que ler não marque nada como lido.
    /// </para>
    /// </summary>
    private static async Task<string> CorpoAsync(
        IMailFolder inbox, IMessageSummary r, CancellationToken ct, int teto = MensagemDeEmail.TetoDoCorpo)
    {
        var parte = r.TextBody ?? r.HtmlBody;
        if (parte == null) return "";

        try
        {
            var entidade = await inbox.GetBodyPartAsync(r.UniqueId, parte, ct).ConfigureAwait(false);
            if (entidade is not TextPart texto) return "";

            // A limpeza vale para os DOIS: a parte de texto de um e-mail de marketing também
            // vem cheia de URL de rastreamento e de moldura de tabela em ASCII.
            return MensagemDeEmail.Encurtar(texto.Text, teto);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Corpo ilegível não pode derrubar a triagem das outras: a mensagem sobe só com
            // assunto e remetente, que já é mais do que não subir.
            return "";
        }
    }

    /// <summary>
    /// Tira as tags de um corpo em HTML. Grosseiro de propósito: o destino é um modelo que vai
    /// resumir, não um renderizador.
    /// </summary>
    public static string SemMarcacao(string? html)
    {
        string h = html ?? "";
        var sb = new System.Text.StringBuilder(h.Length);
        bool dentroDeTag = false;

        foreach (char c in h)
        {
            if (c == '<') { dentroDeTag = true; continue; }
            if (c == '>') { dentroDeTag = false; sb.Append(' '); continue; }
            if (!dentroDeTag) sb.Append(c);
        }

        // Espaço em excesso vira token em excesso, e o prefill é o que custa caro aqui.
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static MensagemDeEmail Converter(
        IMessageSummary r, string enderecoDoUsuario, string corpo, int indiceDaPasta = 0)
    {
        var de = r.Envelope?.From?.Mailboxes?.FirstOrDefault();

        bool direto = r.Envelope?.To?.Mailboxes?
            .Any(m => string.Equals(m.Address, enderecoDoUsuario, StringComparison.OrdinalIgnoreCase))
            ?? false;

        var rotulos = r.GMailLabels?.ToArray() ?? Array.Empty<string>();

        return new MensagemDeEmail(
            Uid: PastasDoEmail.Codificar(indiceDaPasta, r.UniqueId.Id),
            ThreadId: r.GMailThreadId?.ToString() ?? "",
            De: (de?.Address ?? "").Trim().ToLowerInvariant(),
            NomeDoRemetente: string.IsNullOrWhiteSpace(de?.Name) ? (de?.Address ?? "?") : de!.Name,
            Assunto: r.Envelope?.Subject ?? "(sem assunto)",
            RecebidaUtc: r.InternalDate?.UtcDateTime ?? DateTime.UtcNow,
            Direto: direto,
            Importante: rotulos.Any(l => string.Equals(l, "\\Important", StringComparison.OrdinalIgnoreCase)),
            Rotulos: rotulos,
            NaoLida: r.Flags.HasValue && !r.Flags.Value.HasFlag(MessageFlags.Seen),
            Corpo: corpo,
            EnvioEmMassa: EhDeLista(r.Headers),
            Conta: enderecoDoUsuario,
            IdGmail: r.GMailMessageId?.ToString() ?? "");
    }

    /// <summary>
    /// Se os headers dizem que a mensagem saiu de um disparador, e não de um teclado.
    /// <para>
    /// <c>List-Unsubscribe</c> é o sinal forte: nenhuma pessoa o escreve, e todo disparador o
    /// põe — a maioria das plataformas por obrigação legal. <c>List-Id</c> pega lista de
    /// discussão, e <c>Precedence: bulk</c>/<c>list</c> pega o que é antigo o bastante para não
    /// usar nenhum dos dois.
    /// </para>
    /// </summary>
    public static bool EhDeLista(HeaderList? headers)
    {
        if (headers == null) return false;

        if (headers.Contains(HeaderId.ListUnsubscribe)) return true;
        if (headers.Contains(HeaderId.ListId)) return true;

        string precedencia = (headers[HeaderId.Precedence] ?? "").Trim().ToLowerInvariant();
        return precedencia is "bulk" or "list" or "junk";
    }

    // ─────────────────────────────────────────────────────────────────────────

    // ─────────────────────────────────────────────────────────────────────────
    // Uma conversa só — o "Recarregar" de §3.11
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<MensagemDeEmail>> LerConversaAsync(
        string endereco,
        string senhaDeApp,
        ImapEndpoint endpoint,
        string threadId,
        CancellationToken ct,
        int tetoDoCorpo = MensagemDeEmail.TetoDoCorpo,
        bool comEnviados = false)
    {
        // Sem X-GM-THRID não existe "a conversa" para reler: cada mensagem é a própria, e
        // buscar por assunto traria mensagens de outras pessoas com o mesmo título.
        if (string.IsNullOrWhiteSpace(threadId) || !ulong.TryParse(threadId, out ulong thrid))
            return Array.Empty<MensagemDeEmail>();

        using var cliente = NovoCliente();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            // ReadOnly de novo: EXAMINE, e não SELECT. Recarregar não pode marcar como lido o
            // que o usuário ainda não abriu.
            var inbox = cliente.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            var lidas = new List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)>();
            await LerDaPastaAsync(inbox, thrid, endereco, tetoDoCorpo, lidas, ct).ConfigureAwait(false);

            // A pasta de enviados, pelo PAPEL e não pelo nome (muda com o idioma da conta). Sem
            // ela, a conversa que você começou e ninguém respondeu não tem o que ler.
            if (comEnviados && cliente.GetFolder(SpecialFolder.Sent) is { } enviados)
            {
                await enviados.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
                await LerDaPastaAsync(enviados, thrid, endereco, tetoDoCorpo, lidas, ct).ConfigureAwait(false);
            }

            // Mensagem que um filtro tirou da caixa de entrada: no Gmail ela continua em "Todos os
            // e-mails", e só lá. SEMPRE se olha, e não só quando nada foi achado: a conversa que
            // você começou já tem a sua mensagem em Enviados, e a resposta, num rótulo, ficava de
            // fora — o mail_read relia "1 mensagem" e a Ellen dizia que ninguém respondeu.
            if (cliente.GetFolder(SpecialFolder.All) is { } todos)
            {
                await todos.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

                var doTodos = new List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)>();
                await LerDaPastaAsync(todos, thrid, endereco, tetoDoCorpo, doTodos, ct).ConfigureAwait(false);

                AcrescentarSemRepetir(lidas, doTodos, comEnviados);
            }

            if (lidas.Count == 0)
            {
                Console.WriteLine($"[VIGIA] {endereco}: conversa {threadId} não está mais na caixa.");
                await DesconectarAsync(cliente).ConfigureAwait(false);
                return Array.Empty<MensagemDeEmail>();
            }

            var mensagens = lidas.OrderBy(l => l.Quando).Select(l => l.Mensagem).ToList();

            Console.WriteLine($"[VIGIA] {endereco}: conversa {threadId} relida — " +
                              $"{mensagens.Count} mensagem(ns).");

            await DesconectarAsync(cliente).ConfigureAwait(false);
            return mensagens;
        }
        catch (OperationCanceledException)
        {
            await DesconectarAsync(cliente).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Recarregar é um pedido do usuário sobre UMA conversa. Falhar aqui não pode
            // derrubar a caixa inteira nem a triagem automática.
            Console.WriteLine($"[VIGIA] {endereco}: não consegui reler a conversa {threadId} — " +
                              $"{ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return Array.Empty<MensagemDeEmail>();
        }
    }

    /// <summary>
    /// Junta o que veio de "Todos os e-mails" ao que já se leu, sem repetir. A INBOX e Enviados
    /// também estão lá, com UIDs diferentes e o mesmo X-GM-MSGID. Sem <paramref name="comEnviados"/>
    /// o que você mesmo escreveu (rótulo <c>\Sent</c>) fica de fora, como já ficava: o
    /// "Recarregar" tria, e não há o que triar no que você escreveu.
    /// </summary>
    public static void AcrescentarSemRepetir(
        List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)> lidas,
        IEnumerable<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)> doTodos,
        bool comEnviados)
    {
        var vistos = new HashSet<string>(
            lidas.Select(l => l.Mensagem.IdGmail).Where(i => i.Length > 0), StringComparer.Ordinal);

        foreach (var item in doTodos)
        {
            var m = item.Mensagem;

            if (m.IdGmail.Length > 0 && !vistos.Add(m.IdGmail)) continue;

            bool minha = m.Rotulos.Any(r => string.Equals(r, "\\Sent", StringComparison.OrdinalIgnoreCase));
            if (minha && !comEnviados) continue;

            lidas.Add(item);
        }
    }

    /// <summary>
    /// As mensagens de uma thread numa pasta já aberta, com o corpo encurtado. A pasta tem de
    /// estar aberta em ReadOnly: EXAMINE, nada marcado como lido.
    /// </summary>
    private async Task LerDaPastaAsync(
        IMailFolder pasta, ulong thrid, string endereco, int tetoDoCorpo,
        List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)> saida, CancellationToken ct)
    {
        var uids = await pasta.SearchAsync(SearchQuery.GMailThreadId(thrid), ct).ConfigureAwait(false);
        if (uids.Count == 0) return;

        var resumos = await pasta.FetchAsync(uids, PedidoDaTriagem(), ct).ConfigureAwait(false);

        foreach (var r in resumos)
        {
            ct.ThrowIfCancellationRequested();

            string corpo = await CorpoAsync(pasta, r, ct, tetoDoCorpo).ConfigureAwait(false);
            saida.Add((r.InternalDate, Converter(r, endereco, corpo)));
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // A pasta de enviados — quem espera retorno
    // ─────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ThreadRespondida>> ThreadsRespondidasAsync(
        string endereco,
        string senhaDeApp,
        ImapEndpoint endpoint,
        DateTime desdeUtc,
        CancellationToken ct)
    {
        using var cliente = NovoCliente();

        try
        {
            await cliente.ConnectAsync(endpoint.Host, endpoint.Port,
                endpoint.UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct)
                .ConfigureAwait(false);

            await cliente.AuthenticateAsync(endereco, senhaDeApp, ct).ConfigureAwait(false);

            // A pasta de enviados é pedida pelo PAPEL dela, e não pelo nome. "[Gmail]/Sent Mail"
            // muda com o idioma da conta — em português é "[Gmail]/E-mails enviados" —, e
            // procurar pelo nome quebraria em toda caixa que não estivesse em inglês.
            var enviados = cliente.GetFolder(SpecialFolder.Sent);
            if (enviados == null)
            {
                // Sem esta linha o vigia ficava sem conversas vigiadas E sem diagnóstico: o
                // vigias.json vazio parecia "ninguém respondeu nada", quando o que houve foi
                // um servidor que não anuncia SPECIAL-USE.
                Console.WriteLine($"[VIGIA] {endereco}: o servidor não expõe a pasta de enviados " +
                                  "(sem SPECIAL-USE). Sem ela não há conversa vigiada.");
                await DesconectarAsync(cliente).ConfigureAwait(false);
                return Array.Empty<ThreadRespondida>();
            }

            await enviados.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);

            var uids = await enviados
                .SearchAsync(SearchQuery.DeliveredAfter(desdeUtc.Date.AddDays(-1)), ct)
                .ConfigureAwait(false);

            if (uids.Count == 0)
            {
                Console.WriteLine($"[VIGIA] {endereco}: nada enviado em {VigiasDoEmail.DiasDeVigia} " +
                                  $"dia(s) na pasta {enviados.FullName}. Nenhuma conversa a vigiar.");
                await DesconectarAsync(cliente).ConfigureAwait(false);
                return Array.Empty<ThreadRespondida>();
            }

            // A conversa, a data e o ENVELOPE — assunto e destinatários. O corpo, nunca. Já foi
            // só conversa e data, e a lista "Aguardando retorno" não tinha como dizer qual
            // conversa esperava: as duas propostas enviadas no mesmo dia eram duas linhas iguais.
            // O X-GM-MSGID diz quem começou a conversa (ver ThreadRespondida.Abriu).
            var resumos = await enviados.FetchAsync(
                uids,
                MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate |
                MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailMessageId |
                MessageSummaryItems.Envelope,
                ct).ConfigureAwait(false);

            var respondidas = resumos
                .Where(r => r.GMailThreadId.HasValue)
                .Select(r => new ThreadRespondida(
                    r.GMailThreadId!.Value.ToString(),
                    r.InternalDate?.UtcDateTime ?? DateTime.UtcNow,
                    (r.Envelope?.Subject ?? "").Trim(),
                    Destinatario(r.Envelope?.To.Mailboxes.Select(m => m.Address)),
                    Abriu: r.GMailMessageId.HasValue && r.GMailMessageId == r.GMailThreadId))
                .ToList();

            Console.WriteLine($"[VIGIA] {endereco}: {respondidas.Count} conversa(s) em que você " +
                              $"escreveu, de {uids.Count} enviada(s) em {enviados.FullName}.");

            await DesconectarAsync(cliente).ConfigureAwait(false);
            return respondidas;
        }
        catch (OperationCanceledException)
        {
            await DesconectarAsync(cliente).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Sem a pasta de enviados o vigia perde as conversas vigiadas, não a triagem. Uma
            // caixa que não expõe SPECIAL-USE continua sendo triada normalmente.
            Console.WriteLine($"[VIGIA] {endereco}: enviados ilegíveis — {ex.GetType().Name}: {ex.Message}");
            await DesconectarAsync(cliente).ConfigureAwait(false);
            return Array.Empty<ThreadRespondida>();
        }
    }

    /// <summary>
    /// O primeiro destinatário, e "+N" quando há mais: "ana@x.com +2". Uma linha da tela não
    /// comporta a lista inteira, e a lista inteira não diz mais do que isto sobre a quem se espera.
    /// </summary>
    public static string Destinatario(IEnumerable<string>? enderecos)
    {
        var lista = (enderecos ?? Array.Empty<string>())
            .Select(e => (e ?? "").Trim())
            .Where(e => e.Length > 0)
            .ToList();

        return lista.Count switch
        {
            0 => "",
            1 => lista[0],
            _ => $"{lista[0]} +{lista.Count - 1}"
        };
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// A busca dos UIDs acima do último já lido — <c>SEARCH UID {n+1}:*</c>.
    /// <para>
    /// É o que faz a segunda visita à mesma caixa custar quase nada: sem isto, abrir a tela de
    /// configurações relê a janela inteira toda vez, e o estado guardado com tanto cuidado não
    /// poupa trabalho nenhum — só serve para rotular como "novo" o que já tinha sido baixado.
    /// </para>
    /// </summary>
    private static SearchQuery AcimaDe(uint ultimoLido)
    {
        // Saturar em vez de estourar: com o último UID no teto do uint, somar 1 daria zero e a
        // busca voltaria a caixa inteira. É impossível na prática e barato de garantir.
        uint primeiro = ultimoLido == uint.MaxValue ? uint.MaxValue : ultimoLido + 1;
        return SearchQuery.Uids(new UniqueIdRange(new UniqueId(primeiro), UniqueId.MaxValue));
    }

    /// <summary>
    /// Se a mensagem cabe mesmo na janela pedida.
    /// <para>
    /// Existe porque a busca no servidor é GROSSA de propósito: o <c>SINCE</c> conta em dias e
    /// leva um dia de folga para não perder nada na virada de fuso. Sem aparar o excesso aqui, a
    /// tela diria "3 dias" mostrando a contagem de quase cinco — e o número da tela tem de ser o
    /// número da janela.
    /// </para>
    /// <para>
    /// Mensagem sem data de chegada FICA. O servidor já a considerou dentro do intervalo, e
    /// descartá-la por falta de um campo opcional esconderia mensagem de verdade.
    /// </para>
    /// </summary>
    public static bool NaJanela(DateTimeOffset? recebido, DateTime desdeUtc)
    {
        if (recebido == null) return true;

        DateTime limite = desdeUtc.Kind == DateTimeKind.Utc ? desdeUtc : desdeUtc.ToUniversalTime();
        return recebido.Value.UtcDateTime >= limite;
    }

    // ─────────────────────────────────────────────────────────────────────────

    private ImapClient NovoCliente() => new()
    {
        Timeout = (int)_paciencia.TotalMilliseconds
    };

    /// <summary>
    /// Desconecta sem deixar exceção escapar. Falhar ao dizer LOGOUT não desfaz o que já foi
    /// lido, e derrubar a varredura por causa disso trocaria um resultado bom por um erro.
    /// </summary>
    private static async Task DesconectarAsync(ImapClient cliente)
    {
        try
        {
            if (cliente.IsConnected) await cliente.DisconnectAsync(true).ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
