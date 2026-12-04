using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIB.Services;
using AIB.Services.Mail;
using AIB.Services.Memory;

namespace AIB.Views;

/// <summary>Qual página abrir — §3.10, "rota direta".</summary>
public enum PaginaDeConfiguracoes
{
    Identidade,
    Conexao,
    Email,
    Shadow,

    /// <summary>
    /// O que a IA pode fazer na máquina, e onde. Nasceu porque o confinamento de pasta e a
    /// lista de "sempre permitir" são decisões de segurança, e segurança sem tela própria
    /// acaba sendo uma linha esquecida no meio do Avançado.
    /// </summary>
    Ferramentas,

    /// <summary>Segredos que a IA usa no shell pelo nome, sem ver o valor. Ver <see cref="AIB.Services.Cofre"/>.</summary>
    Cofre,

    /// <summary>O que a conversa lembra: compactação, fatia de contexto e onde isso mora.</summary>
    Memoria,

    Avancado,

    /// <summary>
    /// Diagnóstico: o que a AIB registra e onde. Última da lista de propósito — é a página que
    /// se procura quando algo deu errado, não a que se configura no primeiro dia.
    /// </summary>
    Logs
}

/// <summary>
/// Tela de Configurações — implementação de refactor-interface/tela-configuracoes (3).html.
/// <para>
/// A lista de campos é normativa (§5, contrato O1): nada é acrescentado, removido, renomeado
/// ou reordenado, e os rótulos são copiados verbatim. O que muda de tela para tela é só o
/// visual; o caminho de persistência continua sendo o <see cref="SettingsService"/>.
/// </para>
/// <para>
/// A revisão com menu lateral trocou a página rolável única por oito páginas. O ViewModel
/// continua sendo UM (§7 A11): trocar de página só troca Visibility, e o estado sujo é global —
/// mexer em "E-mail", voltar em "Avançado" e salvar grava as duas coisas.
/// </para>
/// </summary>
public partial class SettingsWindow : Window
{
    /// <summary>
    /// O perfil de cada provedor enquanto a tela está aberta. Trocar o provedor no combo guarda
    /// aqui o que estava na tela e mostra o do outro; só o "Salvar" leva ao disco.
    /// </summary>
    private readonly Dictionary<string, PerfilDeProvedor> _perfis = new(StringComparer.Ordinal);

    /// <summary>O provedor cujos campos estão na tela agora.</summary>
    private string _provedorNaTela = ProvedoresDeIa.Ollama;

    /// <summary>O catálogo do OpenRouter, quando já chegou. Dá a janela e o preço do modelo escolhido.</summary>
    private IReadOnlyList<AIB.Services.Ai.ModeloDoOpenRouter> _catalogo = Array.Empty<AIB.Services.Ai.ModeloDoOpenRouter>();

    /// <summary>Os modelos do Google: a lista fixa até a chave trazer a de verdade (<see cref="CarregarModelosDoGoogleAsync"/>).</summary>
    private IReadOnlyList<string> _modelosDoGoogle = ProvedoresDeIa.ModelosDoGoogle;
    private bool _googleConsultado;

    private static readonly System.Net.Http.HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly SettingsService _settingsService;
    private UserAppSettings _currentSettings;

    /// <summary>
    /// As caixas de e-mail, com as invariantes de §7 A15/A16 aplicadas na própria coleção.
    /// </summary>
    private readonly MailAccountList _contas = new();

    private readonly MailVault _cofre;
    private readonly IMailService _servicoDeEmail;
    private readonly EstadoDasCaixas _estado;

    /// <summary>
    /// Cancela as varreduras em andamento quando a janela fecha. Sem isto, fechar a tela no
    /// meio de uma leitura deixaria sockets abertos esperando o teto de 15s de um servidor
    /// mudo.
    /// </summary>
    private readonly System.Threading.CancellationTokenSource _cancelamento = new();

    /// <summary>
    /// Janela de arranque, em dias — §Decisões do vigia: triar backlog é trabalho jogado fora,
    /// ninguém lê 300 pendências de três meses. Backlog vira comando manual explícito.
    /// <para>
    /// Sai da configuração e é lida A CADA varredura, não guardada no construtor: quem muda o
    /// número é a própria tela, e um valor capturado na abertura faria a varredura seguinte
    /// olhar uma janela que já não é a que a linha da conta anuncia.
    /// </para>
    /// </summary>
    private int JanelaDeArranqueEmDias => _currentSettings.MailWindowDays;

    /// <summary>§9 passo 4: no máximo três caixas lidas ao mesmo tempo.</summary>
    private const int CaixasEmParalelo = 3;

    /// <summary>
    /// Conta cuja senha está sendo trocada. <c>null</c> = o formulário está criando uma conta
    /// nova. O formulário é o MESMO nos dois casos: são os mesmos dois campos, e uma segunda
    /// tela para trocar senha teria de repetir a validação e o fluxo de conexão inteiros.
    /// </summary>
    private MailAccount? _contaEmTrocaDeSenha;

    /// <summary>
    /// Enquanto os valores estão sendo carregados nos controles, os eventos de mudança
    /// disparam sozinhos. Sem esta trava, "Salvar" nasceria habilitado — que é justamente o
    /// que A8 proíbe.
    /// </summary>
    private bool _carregando;

    private bool _sujo;

    /// <summary>
    /// Refaz o processamento do primeiro envio de uma conversa nova e devolve o corpo JSON.
    /// Nulo quando a janela não foi aberta pelo chat: sem o serviço de conversa não há com o
    /// que simular, e o botão diz isso em vez de montar uma aproximação.
    /// </summary>
    public Func<string>? SimularPrimeiroEnvio { get; set; }

    public SettingsWindow(SettingsService settingsService,
                          PaginaDeConfiguracoes pagina = PaginaDeConfiguracoes.Identidade,
                          IMailService? servicoDeEmail = null,
                          MailVault? cofre = null,
                          EstadoDasCaixas? estado = null)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _currentSettings = _settingsService.LoadSettings();

        // Injetáveis para os ensaios. O cofre real fica em ~/.AIB/credentials/mail, e um
        // ensaio que escrevesse lá mexeria nas senhas de verdade do usuário.
        _servicoDeEmail = servicoDeEmail
            ?? new MailKitMailService(_currentSettings.MailTimeoutSeconds);
        _cofre = cofre ?? new MailVault();
        _estado = estado ?? new EstadoDasCaixas();

        ListaDeContas.ItemsSource = _contas.Contas;

        LoadUiValues();
        IrPara(pagina);

        // A varredura de abertura roda SOLTA, em segundo plano. É o que dá sentido ao ponto
        // âmbar: "Verificando…" tem de significar que alguém está verificando, e não um estado
        // parado esperando o usuário adivinhar o que fazer.
        _ = VarrerTodasAsync();

        // Não bloqueia o UI Thread.
        Dispatcher.BeginInvoke(new Action(async () => await RefreshModelsAsync()));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Carga
    // ─────────────────────────────────────────────────────────────────────

    private void LoadUiValues()
    {
        _carregando = true;
        try
        {
            LoadCharacters();
            TemaComboBox.ItemsSource = OpcoesDeTema;
            TemaComboBox.SelectedValue = AIB.Ui.Tema.Normalizar(_currentSettings.Tema);
            NomeDoUsuarioTextBox.Text = _currentSettings.NomeDoUsuario;
            LoadProviders();

            SendSystemPromptSwitch.IsChecked = _currentSettings.SendSystemPrompt;
            SemColetaSwitch.IsChecked = _currentSettings.OpenRouterSemColetaDeDados;
            ProvedorFixoComboBox.Text = _currentSettings.OpenRouterProvedorFixo;
            VerboseLoggingSwitch.IsChecked = _currentSettings.VerboseConsoleLogging;

            ShadowAssistantSwitch.IsChecked = _currentSettings.ShadowAssistantEnabled;
            ShadowMailSwitch.IsChecked = _currentSettings.ShadowHandlesMail;
            AtualizarAjudaDoShadow();

            IntelligentToolsSwitch.IsChecked = _currentSettings.EnableIntelligentTools;
            ConfirmDangerousSwitch.IsChecked = _currentSettings.ConfirmDangerousCommands;
            FiltrarSaidaSwitch.IsChecked = _currentSettings.FiltrarSaidaDeComandos;
            PastasSemConfirmacaoTextBox.Text = _currentSettings.PastasSemConfirmacao;
            AtualizarResumoDasPastas();
            AtualizarAutorizacoes();
            ExecutionLogSwitch.IsChecked = _currentSettings.ExecutionLogging;
            CompactionLogSwitch.IsChecked = _currentSettings.CompactionLogging;
        KeepAssistantSpeechSwitch.IsChecked = _currentSettings.KeepAssistantSpeech;
        ThinkingInHistorySwitch.IsChecked = _currentSettings.ThinkingInHistory;
        MailTriageThinkingSwitch.IsChecked = _currentSettings.MailTriageThinking;
        EmailSoLocalSwitch.IsChecked = _currentSettings.EmailSoLocal;

            TriagemProvedorComboBox.ItemsSource = ProvedoresDeIa.Todos.ToList();
            TriagemProvedorComboBox.SelectedItem = _currentSettings.MailTriageProvider;
            TriagemModeloComboBox.Text = _currentSettings.MailTriageModel;
            AtualizarAvisoDaTriagem();

            ShadowMailPreviewTextBox.Text = _currentSettings.ShadowMailPreviewCount.ToString();
            IniciativaSwitch.IsChecked = _currentSettings.IniciativaLigada;
            IniciativaResumo.Text = App.ResumoDaIniciativa();
            MensagensPorDiaTextBox.Text = _currentSettings.MensagensPorDia.ToString();
            IniciativaLogSwitch.IsChecked = _currentSettings.IniciativaLogging;
            HabitosSwitch.IsChecked = _currentSettings.AprenderHabitos;
            MostrarHabitos();
            SilencioInicioTextBox.Text = _currentSettings.SilencioInicio;
            SilencioFimTextBox.Text = _currentSettings.SilencioFim;
            MailWindowTextBox.Text = _currentSettings.MailWindowDays.ToString();
            MailTimeoutTextBox.Text = _currentSettings.MailTimeoutSeconds.ToString();
        MailJournalTextBox.Text = _currentSettings.MailJournalDays.ToString();
            MaxIterationsTextBox.Text = _currentSettings.MaxTurnIterations.ToString();
            CompactionTriggerTextBox.Text = ParaPorcento(_currentSettings.CompactionTrigger);
            MemoryFractionTextBox.Text = ParaPorcento(_currentSettings.MemoryFraction);
            MostrarMemoria(_currentSettings);
            _fatosAbertos = new AIB.Services.Memory.FactStore().Texto();
            FatosTextBox.Text = _fatosAbertos;

            RefreshKeyTextBoxLabel();
            CarregarContas();
        }
        finally
        {
            _carregando = false;
        }

        MarcarLimpo();
    }

    private void LoadCharacters()
    {
        var personagens = new List<string> { "Ayano" };

        try
        {
            string dir = DirectoryService.CharactersDir;
            if (System.IO.Directory.Exists(dir))
            {
                personagens = System.IO.Directory.GetDirectories(dir)
                    .Select(System.IO.Path.GetFileName)
                    .Where(nome => !string.IsNullOrEmpty(nome))
                    .Select(nome => nome!)
                    .ToList();

                if (!personagens.Contains("Ayano")) personagens.Insert(0, "Ayano");
            }
        }
        catch
        {
            // Pasta de personagens ilegível: a lista mínima ainda deixa a tela utilizável.
            personagens = new List<string> { "Ayano" };
        }

        CharacterComboBox.ItemsSource = personagens;
        CharacterComboBox.SelectedItem = personagens.Contains(_currentSettings.ActiveCharacter ?? "")
            ? _currentSettings.ActiveCharacter
            : personagens[0];
    }

    /// <summary>As opções do seletor de tema: o valor gravado e o rótulo da tela.</summary>
    private static readonly OpcaoDeTema[] OpcoesDeTema =
    [
        new(AIB.Ui.Tema.Escuro, "Escuro"),
        new(AIB.Ui.Tema.Claro, "Claro"),
        new(AIB.Ui.Tema.Sistema, "Seguir o Windows"),
    ];

    /// <summary>Record, e não tupla: o ComboBox liga por propriedade, e tupla só tem campo.</summary>
    private sealed record OpcaoDeTema(string Valor, string Rotulo);

    private void LoadProviders()
    {
        _perfis.Clear();
        foreach (var provedor in ProvedoresDeIa.Todos)
            _perfis[provedor] = _currentSettings.PerfilDe(provedor);

        // Provedor gravado que a AIB não fala mais já foi convertido ao carregar as configurações
        // (UserAppSettings.Sanear); aqui só existem os dois.
        string salvo = ProvedoresDeIa.Todos.Contains(_currentSettings.AiProvider)
            ? _currentSettings.AiProvider
            : ProvedoresDeIa.Ollama;

        ProviderComboBox.ItemsSource = ProvedoresDeIa.Todos.ToList();
        _provedorNaTela = salvo;
        ProviderComboBox.SelectedItem = salvo;
        MostrarPerfil(salvo);
    }

    /// <summary>
    /// Põe na tela o perfil de <paramref name="provedor"/>: os campos dele, com a ajuda no sentido
    /// dele. Os campos do outro provedor somem — nada de keep-alive no OpenRouter, nem de chave no
    /// Ollama.
    /// </summary>
    private void MostrarPerfil(string provedor)
    {
        bool antes = _carregando;
        _carregando = true;
        try
        {
            var perfil = _perfis[provedor];
            bool openRouter = provedor == ProvedoresDeIa.OpenRouter;
            bool google = provedor == ProvedoresDeIa.Google;
            bool nuvem = ProvedoresDeIa.EhNuvem(provedor);

            PainelOllama.Visibility = nuvem ? Visibility.Collapsed : Visibility.Visible;
            PainelOpenRouter.Visibility = openRouter ? Visibility.Visible : Visibility.Collapsed;
            PainelGoogle.Visibility = google ? Visibility.Visible : Visibility.Collapsed;

            if (openRouter)
            {
                OpenRouterUrlTextBox.Text = ProvedoresDeIa.UrlDoOpenRouter;
                OpenRouterModelComboBox.Text = perfil.Modelo;
                _modeloDaJanela = perfil.Modelo;
            }
            else if (google)
            {
                GoogleUrlTextBox.Text = ProvedoresDeIa.UrlDoGoogle;
                GoogleModelComboBox.ItemsSource = _modelosDoGoogle.ToList();
                GoogleModelComboBox.Text = perfil.Modelo;
            }
            else
            {
                UrlTextBox.Text = perfil.Url;
                ModelComboBox.Text = perfil.Modelo;
                SelecionarKeepAlive(perfil.KeepAlive);
            }

            JanelaTextBox.Text = perfil.JanelaDeContexto.ToString();
            JanelaAjuda.Text = nuvem
                ? "Quanto da conversa a AIB manda por turno — base dos orçamentos por nível. Não passa da janela do modelo, e cada token dela é pago."
                : "O num_ctx pedido ao Ollama, e a base dos orçamentos por nível. Sem GPU, cada 16 mil tokens custam ~0,65 GB de RAM; mudar recarrega o modelo.";

            RaciocinioComboBox.ItemsSource = ProvedoresDeIa.OpcoesDeRaciocinio(provedor)
                .Select(o => new { o.Valor, o.Rotulo }).ToList();
            RaciocinioComboBox.SelectedValue = perfil.Raciocinio;
            RaciocinioAjuda.Text = google
                ? "Esforço de raciocínio pedido ao Gemini (reasoning_effort). Os tokens de raciocínio são cobrados como saída. Os modelos Pro não desligam: neles, \"Desligado\" vale o padrão do modelo."
                : openRouter
                ? "Esforço de raciocínio pedido ao modelo (parâmetro reasoning). Os tokens de raciocínio são cobrados como saída. O resumo e a triagem sempre pedem desligado."
                : "O modelo pensa antes de responder. Sem GPU custa minutos por turno — medido: 953 tokens de pensamento em 12 minutos para zero texto.";

            AtualizarOrcamento();
            AtualizarAjudaDoModelo();
        }
        finally
        {
            _carregando = antes;
        }

        _ = openRouterOuOllama(provedor);

        async System.Threading.Tasks.Task openRouterOuOllama(string p)
        {
            if (p == ProvedoresDeIa.OpenRouter) await CarregarCatalogoAsync();
            else if (p == ProvedoresDeIa.Google) await CarregarModelosDoGoogleAsync();
            else if (p == ProvedoresDeIa.Ollama) await RefreshModelsAsync();
        }
    }

    /// <summary>Recolhe o que está na tela para o perfil do provedor mostrado.</summary>
    private void ColherPerfil(string provedor)
    {
        var perfil = _perfis[provedor];
        bool openRouter = provedor == ProvedoresDeIa.OpenRouter;

        if (openRouter)
        {
            perfil.Modelo = (OpenRouterModelComboBox.Text ?? "").Trim();
        }
        else if (provedor == ProvedoresDeIa.Google)
        {
            perfil.Modelo = (GoogleModelComboBox.Text ?? "").Trim();
        }
        else
        {
            perfil.Url = (UrlTextBox.Text ?? "").Trim();
            perfil.Modelo = (ModelComboBox.Text ?? "").Trim();
            if (KeepAliveComboBox.SelectedItem is ComboBoxItem ka && ka.Tag != null)
                perfil.KeepAlive = ka.Tag.ToString() ?? perfil.KeepAlive;
        }

        perfil.JanelaDeContexto = Numero(JanelaTextBox, perfil.JanelaDeContexto);
        if (RaciocinioComboBox.SelectedValue is string r) perfil.Raciocinio = r;

        perfil.Sanear(provedor);
    }

    /// <summary>O orçamento do nível acompanha a janela digitada, antes mesmo de salvar.</summary>
    private void AtualizarOrcamento()
    {
        if (MaxHistoryTextBox == null) return;

        int janela = int.TryParse(JanelaTextBox.Text, out int j)
            ? Math.Clamp(j, PerfilDeProvedor.JanelaMinima, PerfilDeProvedor.JanelaMaxima)
            : PerfilDeProvedor.JanelaPadrao;

        int nivel = LevelService.GetLevel(_currentSettings.MessageCount);

        // A conta do LevelService, sobre a janela da TELA e não a em vigor. Era uma cópia da
        // conta aqui; a próxima mudança da escala mudaria o programa e deixaria a tela mentindo.
        MaxHistoryTextBox.Text = LevelService.GetMaxTokensForLevel(nivel, janela).ToString();
    }

    private void Janela_Mudou(object sender, TextChangedEventArgs e)
    {
        MarcarSujo();
        AtualizarOrcamento();
        AtualizarAjudaDoModelo();
    }

    /// <summary>
    /// A linha de ajuda do modelo do OpenRouter: janela, preço e se raciocina — e o aviso quando a
    /// janela pedida passa da do modelo, que o OpenRouter recusaria.
    /// </summary>
    private void AtualizarAjudaDoModelo()
    {
        if (OpenRouterModeloAjuda == null) return;

        string id = (OpenRouterModelComboBox.Text ?? "").Trim();
        var modelo = _catalogo.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        const string padrao = "Só aparecem modelos que aceitam ferramentas — sem elas a IA não lê nem grava nada. Dá para digitar o id.";

        if (modelo == null)
        {
            OpenRouterModeloAjuda.Text = id.Length > 0 && _catalogo.Count > 0
                ? "Este id não está no catálogo do OpenRouter. Confira a grafia."
                : padrao;
            return;
        }

        string texto = modelo.Resumo();
        if (int.TryParse(JanelaTextBox.Text, out int janela) && modelo.Janela > 0 && janela > modelo.Janela)
            texto += $". A janela de contexto abaixo ({janela:N0}) passa da deste modelo.";

        OpenRouterModeloAjuda.Text = texto;
    }

    /// <summary>
    /// O modelo cuja janela está na tela. Trocar de modelo traz a janela dele; perder o foco da
    /// caixa com o mesmo modelo não mexe no número que você ajustou à mão.
    /// </summary>
    private string _modeloDaJanela = "";

    private void OpenRouterModelo_Mudou(object sender, RoutedEventArgs e)
    {
        MarcarSujo();

        string id = (OpenRouterModelComboBox.SelectedItem as string ?? OpenRouterModelComboBox.Text ?? "").Trim();

        // A janela segue o modelo escolhido: o catálogo diz quanto ele aguenta, e 32 mil num
        // modelo de 160 mil desperdiçava a folga que no OpenRouter não custa minutos de prefill.
        if (!_carregando && id.Length > 0 && !string.Equals(id, _modeloDaJanela, StringComparison.OrdinalIgnoreCase))
        {
            var modelo = _catalogo.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            if (modelo is { Janela: > 0 })
            {
                _modeloDaJanela = id;
                JanelaTextBox.Text = Math.Clamp(modelo.Janela, PerfilDeProvedor.JanelaMinima, PerfilDeProvedor.JanelaMaxima).ToString();
            }
        }

        AtualizarAjudaDoModelo();
        _ = CarregarProvedoresDoModeloAsync(id);
    }

    /// <summary>
    /// A lista do "Provedor preferido": os provedores que servem o modelo na tela. Só sugere — a
    /// caixa continua editável, e o que estiver escrito fica mesmo que o modelo não o liste.
    /// </summary>
    private async System.Threading.Tasks.Task CarregarProvedoresDoModeloAsync(string? id = null)
    {
        id ??= (OpenRouterModelComboBox.Text ?? "").Trim();
        var provedores = await AIB.Services.Ai.CatalogoDoOpenRouter.ProvedoresDoModeloAsync(_http, id);

        // O modelo pode ter mudado enquanto a lista vinha.
        if (!string.Equals(id, (OpenRouterModelComboBox.Text ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return;

        _provedoresDoModelo = provedores;

        bool antes = _carregando;
        _carregando = true;
        try
        {
            string atual = ProvedorFixoComboBox.Text;
            ProvedorFixoComboBox.ItemsSource = provedores.Count == 0
                ? null
                : new[] { AIB.Services.Ai.ProvedorDoModelo.Automatico }.Concat(provedores).ToList();
            ProvedorFixoComboBox.Text = atual;
        }
        finally
        {
            _carregando = antes;
        }

        AtualizarAjudaDoProvedor();
    }

    /// <summary>Os provedores do modelo na tela, como vieram da última consulta.</summary>
    private IReadOnlyList<AIB.Services.Ai.ProvedorDoModelo> _provedoresDoModelo = Array.Empty<AIB.Services.Ai.ProvedorDoModelo>();

    private void ProvedorFixo_Mudou(object sender, RoutedEventArgs e)
    {
        MarcarSujo();
        AtualizarAjudaDoProvedor();
    }

    /// <summary>
    /// O resumo do provedor escolhido embaixo da caixa: preço, cache, quantização, disponibilidade.
    /// E o aviso quando o nome digitado não serve este modelo — com o fallback ligado a conversa
    /// não quebra, mas a preferência não vale nada e o cache continua trocando de casa.
    /// </summary>
    private void AtualizarAjudaDoProvedor()
    {
        if (ProvedorFixoAjuda == null) return;

        string nome = (ProvedorFixoComboBox.SelectedItem as AIB.Services.Ai.ProvedorDoModelo)?.Nome
                      ?? (ProvedorFixoComboBox.Text ?? "").Trim();

        var escolhido = _provedoresDoModelo.FirstOrDefault(p => string.Equals(p.Nome, nome, StringComparison.OrdinalIgnoreCase));

        ProvedorFixoAjuda.Text = nome.Length == 0
            ? ""
            : escolhido != null
                ? escolhido.Resumo
                : _provedoresDoModelo.Count > 0
                    ? $"\"{nome}\" não serve este modelo. O OpenRouter vai escolher outro, e a preferência não vale."
                    : "";

        ProvedorFixoAjuda.Visibility = ProvedorFixoAjuda.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>O catálogo do OpenRouter nas duas listas que o usam: modelo da conversa e da triagem.</summary>
    private async System.Threading.Tasks.Task CarregarCatalogoAsync()
    {
        if (_catalogo.Count > 0) { EncherModelosDaTriagem(); await CarregarProvedoresDoModeloAsync(); return; }

        OpenRouterLoadingProgress.Visibility = Visibility.Visible;
        try
        {
            var todos = await AIB.Services.Ai.CatalogoDoOpenRouter.ListarAsync(_http);
            _catalogo = todos.Where(m => m.ServeParaConversa).ToList();

            bool antes = _carregando;
            _carregando = true;
            try
            {
                string atual = OpenRouterModelComboBox.Text;
                OpenRouterModelComboBox.ItemsSource = _catalogo.Select(m => m.Id).ToList();
                OpenRouterModelComboBox.Text = atual;
            }
            finally
            {
                _carregando = antes;
            }

            AtualizarAjudaDoModelo();
            EncherModelosDaTriagem();
            await CarregarProvedoresDoModeloAsync();
        }
        finally
        {
            OpenRouterLoadingProgress.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Os modelos que a chave do Google enxerga, nas duas listas que os usam: conversa e triagem.
    /// Uma consulta por janela. Sem chave ou sem rede, fica a lista fixa, e a caixa aceita digitar.
    /// </summary>
    private async System.Threading.Tasks.Task CarregarModelosDoGoogleAsync()
    {
        if (_googleConsultado) return;
        _googleConsultado = true;

        string chave = AIB.Services.Ai.ChatProviderFactory.ChaveDe(ProvedoresDeIa.Google);
        var lista = await AIB.Services.Ai.CatalogoDoGoogle.ListarAsync(_http, chave);
        if (lista.Count == 0) return;

        _modelosDoGoogle = lista;

        bool antes = _carregando;
        _carregando = true;
        try
        {
            string atual = GoogleModelComboBox.Text;
            GoogleModelComboBox.ItemsSource = _modelosDoGoogle.ToList();
            GoogleModelComboBox.Text = atual;
        }
        finally
        {
            _carregando = antes;
        }

        EncherModelosDaTriagem();
    }

    /// <summary>Os campos da aba Memória que não são porcentagem.</summary>
    private void MostrarMemoria(UserAppSettings s)
    {
        SelecionarPorTag(MemoriaQuemEscreveComboBox, s.MemoriaComModelo ? "modelo" : "codigo");
        TurnosSoltosTextBox.Text = s.TurnosSoltos.ToString();
        TokensSoltosTextBox.Text = s.TokensSoltos.ToString();
        TurnosPorCapituloTextBox.Text = s.TurnosPorCapitulo.ToString();
        TokensPorCapituloTextBox.Text = s.TokensPorCapitulo.ToString();
        SelecionarPorTag(CapitulosPorAtoComboBox, s.CapitulosPorAto.ToString(), n => n);
        SelecionarPorTag(EsconderResultadosComboBox, s.EsconderResultadosDepoisDe.ToString(), n => $"Depois de {n} turnos");
    }

    /// <summary>
    /// Seleciona o item com a Tag. Valor que não está na lista cai no primeiro, que é sempre o
    /// padrão — A MENOS que <paramref name="rotuloDoValor"/> seja dado: aí o valor ganha um item
    /// próprio, no formato dos outros, e fica selecionado.
    /// <para>
    /// O rótulo existe para os números. O arquivo aceita 2 a 24 capítulos por ato e 2 a 50 turnos
    /// para esconder resultados, e a lista oferece alguns. Um 6 no arquivo caía no primeiro item
    /// ("Automático", "Nunca") e o próximo Salvar — de qualquer outra página — gravava 0 em
    /// silêncio. Mostrar o valor que está valendo é o que impede a tela de desfazê-lo.
    /// </para>
    /// </summary>
    private static void SelecionarPorTag(System.Windows.Controls.ComboBox combo, string valor,
                                         Func<string, string>? rotuloDoValor = null)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Tag?.ToString() == valor)
            {
                combo.SelectedItem = item;
                return;
            }
        }

        if (rotuloDoValor == null || !int.TryParse(valor, out int numero))
        {
            combo.SelectedIndex = 0;
            return;
        }

        // Na ordem numérica, entre os que já estão: a lista continua lida de cima para baixo.
        int posicao = combo.Items.Count;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem existente
                && int.TryParse(existente.Tag?.ToString(), out int dele) && dele > numero)
            {
                posicao = i;
                break;
            }
        }

        var novo = new ComboBoxItem { Content = rotuloDoValor(valor), Tag = valor };
        combo.Items.Insert(posicao, novo);
        combo.SelectedItem = novo;
    }

    private static string? TagDe(System.Windows.Controls.ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    private void SelecionarKeepAlive(string? valor)
    {
        foreach (ComboBoxItem item in KeepAliveComboBox.Items)
        {
            if (item.Tag?.ToString() == valor)
            {
                KeepAliveComboBox.SelectedItem = item;
                return;
            }
        }

        // Valor desconhecido cai no "Sempre carregado", que é o padrão e o que a tela recomenda.
        // Caía no índice 1, "5 Minutos": o próximo Salvar trocava o padrão por 5 minutos calado.
        foreach (ComboBoxItem item in KeepAliveComboBox.Items)
        {
            if (item.Tag?.ToString() == "-1")
            {
                KeepAliveComboBox.SelectedItem = item;
                return;
            }
        }
    }

    private void RefreshKeyTextBoxLabel()
    {
        // A chave nunca é exibida (§5 campo 4). O que aparece é o ESTADO dela, lido do cofre DO
        // OPENROUTER — o sentinela "use-vault" das configurações dizia "configurada" mesmo quando
        // a chave guardada era de outro serviço.
        bool configurada = AIB.Services.Ai.ChatProviderFactory.ChaveDe(ProvedoresDeIa.OpenRouter).Length > 0;

        // Marcadores em vez de frase: a coluna é dividida com o botão "Alterar".
        KeyTextBox.Text = configurada ? "••••••••••••" : "—";
        KeyTextBox.ToolTip = configurada ? "Configurada — guardada no cofre DPAPI" : "Não configurada";
        AlterarChaveBotao.Content = configurada ? "Alterar" : "Adicionar";

        // A do Google, lida do cofre DELE.
        bool doGoogle = AIB.Services.Ai.ChatProviderFactory.ChaveDe(ProvedoresDeIa.Google).Length > 0;
        GoogleKeyTextBox.Text = doGoogle ? "••••••••••••" : "—";
        GoogleKeyTextBox.ToolTip = doGoogle ? "Configurada — guardada no cofre DPAPI" : "Não configurada";
        GoogleAlterarChaveBotao.Content = doGoogle ? "Alterar" : "Adicionar";
    }

    // ── A chave do Google: as mesmas regras da do OpenRouter, no cofre dele ──

    private void GoogleAlterarChave_Click(object sender, RoutedEventArgs e)
    {
        GoogleNovaChaveLinha.Visibility = Visibility.Visible;
        GoogleNovaChaveBox.Focus();
    }

    private void GoogleNovaChave_Mudou(object sender, RoutedEventArgs e)
    {
        GoogleGuardarChaveBotao.IsEnabled = ProvedoresDeIa.ChaveValida(ProvedoresDeIa.Google, GoogleNovaChaveBox.Password);
        GoogleChaveErro.Visibility = Visibility.Collapsed;
    }

    private void GoogleCancelarChave_Click(object sender, RoutedEventArgs e)
    {
        GoogleNovaChaveBox.Clear();
        GoogleNovaChaveLinha.Visibility = Visibility.Collapsed;
        GoogleChaveErro.Visibility = Visibility.Collapsed;
    }

    /// <summary>Guarda a chave do Google AGORA, no cofre dele, sem esperar o "Salvar".</summary>
    private async void GoogleGuardarChave_Click(object sender, RoutedEventArgs e)
    {
        string chave = GoogleNovaChaveBox.Password.Trim();

        if (!ProvedoresDeIa.ChaveValida(ProvedoresDeIa.Google, chave))
        {
            GoogleChaveErro.Text = "Não parece uma chave do Google AI Studio: são pelo menos 30 letras, números, - ou _, sem espaço.";
            GoogleChaveErro.Visibility = Visibility.Visible;
            return;
        }

        string resultado = await CredentialService.StoreCredentialAsync(
            ProvedoresDeIa.SistemaDaChave(ProvedoresDeIa.Google)!, ProvedoresDeIa.NomeDaChave, chave);

        if (resultado.StartsWith("ERRO", StringComparison.Ordinal))
        {
            GoogleChaveErro.Text = resultado;
            GoogleChaveErro.Visibility = Visibility.Visible;
            return;
        }

        // Só os quatro últimos caracteres: o bastante para reconhecer qual chave foi, nada de uso.
        _ = AuditLogService.AppendAsync(new
        {
            ts = DateTime.UtcNow.ToString("o"),
            outcome = "chave_guardada",
            provider = ProvedoresDeIa.Google,
            key_last4 = chave[^4..]
        });

        GoogleNovaChaveBox.Clear();
        GoogleNovaChaveLinha.Visibility = Visibility.Collapsed;
        RefreshKeyTextBoxLabel();
    }

    private void NovaChave_Mudou(object sender, RoutedEventArgs e)
    {
        // O formato inteiro, o mesmo do primeiro arranque. Só o tamanho deixava o botão aceso
        // para um texto que o clique ia recusar.
        GuardarChaveBotao.IsEnabled = ProvedoresDeIa.ChaveValida(NovaChaveBox.Password);
        ChaveErro.Visibility = Visibility.Collapsed;
    }

    private void CancelarChave_Click(object sender, RoutedEventArgs e)
    {
        NovaChaveBox.Clear();
        NovaChaveLinha.Visibility = Visibility.Collapsed;
        ChaveErro.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Guarda a chave AGORA, no cofre do OpenRouter, como as senhas de e-mail — não espera o
    /// "Salvar". A chave não é uma preferência da tela: é uma credencial, e "Cancelar" a tela não
    /// deveria deixar para trás uma chave digitada e perdida.
    /// </summary>
    private async void GuardarChave_Click(object sender, RoutedEventArgs e)
    {
        string chave = NovaChaveBox.Password.Trim();

        if (!ProvedoresDeIa.ChaveValida(chave))
        {
            ChaveErro.Text = "Não parece uma chave do OpenRouter: elas começam com sk-or- e seguem com pelo menos 20 letras, números, - ou _.";
            ChaveErro.Visibility = Visibility.Visible;
            return;
        }

        string resultado = await CredentialService.StoreCredentialAsync(
            ProvedoresDeIa.SistemaDaChave(ProvedoresDeIa.OpenRouter)!, ProvedoresDeIa.NomeDaChave, chave);

        if (resultado.StartsWith("ERRO", StringComparison.Ordinal))
        {
            ChaveErro.Text = resultado;
            ChaveErro.Visibility = Visibility.Visible;
            return;
        }

        // Só os quatro últimos caracteres: o bastante para reconhecer qual chave foi, nada de uso.
        _ = AuditLogService.AppendAsync(new
        {
            ts = DateTime.UtcNow.ToString("o"),
            outcome = "chave_guardada",
            provider = ProvedoresDeIa.OpenRouter,
            key_last4 = chave[^4..]
        });

        NovaChaveBox.Clear();
        NovaChaveLinha.Visibility = Visibility.Collapsed;
        RefreshKeyTextBoxLabel();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Estado sujo — §4 "GATILHOS DE IsDirty"
    // ─────────────────────────────────────────────────────────────────────

    // ─────────────────────────────────────────────────────────────────────
    // §3.10  Menu lateral
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>Abre uma página específica — §3.10, "rota direta".</summary>
    public void IrPara(PaginaDeConfiguracoes pagina)
    {
        var botao = pagina switch
        {
            PaginaDeConfiguracoes.Conexao => NavConexao,
            PaginaDeConfiguracoes.Email => NavEmail,
            PaginaDeConfiguracoes.Shadow => NavShadow,
            PaginaDeConfiguracoes.Ferramentas => NavFerramentas,
            PaginaDeConfiguracoes.Cofre => NavCofre,
            PaginaDeConfiguracoes.Memoria => NavMemoria,
            PaginaDeConfiguracoes.Avancado => NavAvancado,
            PaginaDeConfiguracoes.Logs => NavLogs,
            _ => NavIdentidade
        };

        botao.IsChecked = true;
    }

    /// <summary>Página visível agora. Diagnóstico e ensaio.</summary>
    public PaginaDeConfiguracoes PaginaAtiva =>
        NavConexao.IsChecked == true ? PaginaDeConfiguracoes.Conexao :
        NavEmail.IsChecked == true ? PaginaDeConfiguracoes.Email :
        NavShadow.IsChecked == true ? PaginaDeConfiguracoes.Shadow :
        NavFerramentas.IsChecked == true ? PaginaDeConfiguracoes.Ferramentas :
        NavCofre.IsChecked == true ? PaginaDeConfiguracoes.Cofre :
        NavMemoria.IsChecked == true ? PaginaDeConfiguracoes.Memoria :
        NavAvancado.IsChecked == true ? PaginaDeConfiguracoes.Avancado :
        NavLogs.IsChecked == true ? PaginaDeConfiguracoes.Logs :
        PaginaDeConfiguracoes.Identidade;

    /// <summary>
    /// Troca de página. Só mexe em Visibility — §7 A11: não instanciar um ViewModel por
    /// página e não resetar campo nenhum ao navegar. Trocar de página NÃO suja e NÃO descarta.
    /// </summary>
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        // Durante o InitializeComponent o IsChecked="True" do primeiro item dispara antes de
        // as páginas existirem.
        if (PaginaIdentidade == null) return;

        PaginaIdentidade.Visibility = Visibilidade(NavIdentidade);
        PaginaConexao.Visibility = Visibilidade(NavConexao);
        PaginaEmail.Visibility = Visibilidade(NavEmail);
        PaginaShadow.Visibility = Visibilidade(NavShadow);
        PaginaFerramentas.Visibility = Visibilidade(NavFerramentas);
        PaginaCofre.Visibility = Visibilidade(NavCofre);
        PaginaMemoria.Visibility = Visibilidade(NavMemoria);
        PaginaAvancado.Visibility = Visibilidade(NavAvancado);
        PaginaLogs.Visibility = Visibilidade(NavLogs);

        if (NavLogs.IsChecked == true) AtualizarPastaDeLogs();

        // Recalculado A CADA VISITA, e não uma vez na abertura: a lista de autorizações cresce
        // enquanto a tela está aberta, e a pasta de sessões também.
        if (NavFerramentas.IsChecked == true)
        {
            AtualizarResumoDasPastas();
            AtualizarAutorizacoes();
        }

        if (NavMemoria.IsChecked == true) AtualizarPastaDeMemoria();

        // O uso conta enquanto a tela está aberta: "usado 3×" se lê do disco a cada visita.
        if (NavCofre.IsChecked == true) CofrePagina.Atualizar();

        // A página Shadow depende de coisa que muda em OUTRA página: conectar uma caixa
        // acontece em E-mail. Reavaliar ao entrar é o que faz a ajuda parar de dizer "nenhuma
        // caixa conectada" assim que ela passa a existir, sem fechar e reabrir a tela.
        if (NavShadow.IsChecked == true) AtualizarAjudaDoShadow();
    }

    private static Visibility Visibilidade(System.Windows.Controls.Primitives.ToggleButton botao) =>
        botao.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    // ─────────────────────────────────────────────────────────────────────
    // §3.12  Lista de contas de e-mail
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>As contas na tela. Diagnóstico e ensaio.</summary>
    public MailAccountList Contas => _contas;

    private void CarregarContas()
    {
        var vindas = new List<MailAccount>();

        foreach (var gravada in _currentSettings.MailAccounts ?? new List<MailAccountSettings>())
        {
            var conta = new MailAccount
            {
                Address = gravada.Address,
                ImapHost = gravada.ImapHost,
                ImapPort = gravada.ImapPort,
                UseSsl = gravada.UseSsl,
                IsPrimary = gravada.IsPrimary,
                Pastas = gravada.Pastas?.ToList() ?? new List<string>(),
                HasPassword = _cofre.Existe(gravada.Address)
            };

            // Status NÃO é gravado (§9 passo 2): dizer "Conectada" na abertura seria afirmar
            // algo que ninguém verificou desde a sessão passada.
            conta.Status = MailAccountStatus.Checking;
            conta.StatusText = TextoDeEstadoEmRepouso(conta.HasPassword, gravada.ImapHost, gravada.ImapPort);

            vindas.Add(conta);
        }

        _contas.Repovoar(vindas);

        Console.WriteLine($"[EMAIL] {_contas.Count} caixa(s) configurada(s), "
                          + $"{_contas.Contas.Count(c => c.HasPassword)} com senha no cofre. "
                          + $"Leitura por IMAP: {(_servicoDeEmail.Disponivel ? "disponível" : "INDISPONÍVEL — " + _servicoDeEmail.MotivoDaIndisponibilidade)}.");
    }

    /// <summary>
    /// O que a segunda linha da conta diz quando nada está acontecendo com ela.
    /// <para>
    /// "Ainda não lida nesta sessão" PROMETE uma leitura que vem. Enquanto não existe serviço
    /// de IMAP, a frase certa é outra: não há ciclo de leitura para rodar. Dizer a primeira nos
    /// dois casos faz o usuário esperar por algo que nunca vai acontecer e, pior, desconfiar da
    /// própria senha — foi exatamente o que aconteceu.
    /// </para>
    /// <para>
    /// A escolha vem da CAPACIDADE do serviço, e não de uma constante: quando o MailKit entrar,
    /// a frase muda sozinha, sem ninguém ter de lembrar de trocar a string.
    /// </para>
    /// </summary>
    private string TextoDeEstadoEmRepouso(bool temSenha, string host, int porta)
    {
        if (!temSenha) return "senha de app ausente — use “alterar senha de app”";

        return _servicoDeEmail.Disponivel
            ? $"{host}:{porta} · ainda não lida nesta sessão"
            : $"{host}:{porta} · {_servicoDeEmail.MotivoDaIndisponibilidade}";
    }

    /// <summary>
    /// Grava a lista de contas AGORA — §7 A15: adicionar, remover e promover não esperam o
    /// "Salvar" do rodapé.
    /// <para>
    /// Grava a partir do que está EM DISCO, e não do objeto em edição. Se usasse o objeto em
    /// edição, acrescentar uma conta persistiria de carona qualquer alteração pendente nas
    /// outras páginas — exatamente o que o "Salvar" desabilitado promete que não aconteceu.
    /// </para>
    /// </summary>
    private void PersistirContas()
    {
        var doDisco = _settingsService.LoadSettings();
        doDisco.MailAccounts = _contas.Contas.Select(ParaGravacao).ToList();
        _settingsService.SaveSettings(doDisco);

        // O objeto em edição acompanha, senão um "Salvar" posterior gravaria a lista antiga.
        _currentSettings.MailAccounts = doDisco.MailAccounts.Select(c => c.Clone()).ToList();
    }

    private static MailAccountSettings ParaGravacao(MailAccount conta) => new()
    {
        Address = conta.Address,
        ImapHost = conta.ImapHost,
        ImapPort = conta.ImapPort,
        UseSsl = conta.UseSsl,
        IsPrimary = conta.IsPrimary,
        Pastas = conta.Pastas.ToList()
    };

    private void AdicionarConta_Click(object sender, RoutedEventArgs e)
    {
        _contaEmTrocaDeSenha = null;
        AbrirFormularioDeConta(enderecoFixo: null);
    }

    private void AlterarSenhaDaConta_Click(object sender, RoutedEventArgs e)
    {
        if (ContaDoBotao(sender) is not MailAccount conta) return;

        _contaEmTrocaDeSenha = conta;
        AbrirFormularioDeConta(enderecoFixo: conta.Address);
    }

    private void AbrirFormularioDeConta(string? enderecoFixo)
    {
        NovaContaEndereco.Text = enderecoFixo ?? "";

        // Trocando a senha, o endereço é a CHAVE da conta: editável, ele viraria "renomear a
        // conta", que é outra operação e deixaria o blob antigo órfão no cofre.
        NovaContaEndereco.IsReadOnly = enderecoFixo != null;

        NovaContaSenha.Clear();
        EsconderErroDaConta();

        BotaoAdicionarConta.Visibility = Visibility.Collapsed;
        FormularioDeConta.Visibility = Visibility.Visible;

        AtualizarBotaoConectar();
        (enderecoFixo == null ? (System.Windows.Controls.Control)NovaContaEndereco : NovaContaSenha).Focus();
    }

    private void CancelarNovaConta_Click(object sender, RoutedEventArgs e) => FecharFormularioDeConta();

    private void FecharFormularioDeConta()
    {
        NovaContaEndereco.Clear();
        NovaContaEndereco.IsReadOnly = false;
        NovaContaSenha.Clear();
        EsconderErroDaConta();

        _contaEmTrocaDeSenha = null;
        FormularioDeConta.Visibility = Visibility.Collapsed;
        BotaoAdicionarConta.Visibility = Visibility.Visible;
    }

    private void NovaConta_Mudou(object sender, RoutedEventArgs e) => AtualizarBotaoConectar();

    /// <summary>
    /// §3.12 campo 1: a validação de formato é em LostFocus, não a cada tecla — acusar
    /// "inválido" no terceiro caractere de um endereço que ainda está sendo digitado é ruído.
    /// </summary>
    private void NovaContaEndereco_LostFocus(object sender, RoutedEventArgs e)
    {
        string endereco = NovaContaEndereco.Text.Trim();
        if (endereco.Length == 0) { EsconderErroDaConta(); return; }

        if (!ImapHostGuesser.EnderecoParecevalido(endereco))
            MostrarErroDaConta("endereço de e-mail inválido");
        else if (_contaEmTrocaDeSenha == null && _contas.Contem(endereco))
            MostrarErroDaConta("esta conta já está na lista");
        else
            EsconderErroDaConta();
    }

    private void AtualizarBotaoConectar()
    {
        if (BotaoConectarConta == null) return;

        BotaoConectarConta.IsEnabled =
            NovaContaEndereco.Text.Trim().Length > 0 &&
            NovaContaSenha.Password.Length > 0;
    }

    private async void ConectarConta_Click(object sender, RoutedEventArgs e)
    {
        string endereco = NovaContaEndereco.Text.Trim();
        string senha = NovaContaSenha.Password;

        if (endereco.Length == 0 || senha.Length == 0) return;

        if (!ImapHostGuesser.EnderecoParecevalido(endereco))
        {
            MostrarErroDaConta("endereço de e-mail inválido");
            return;
        }

        if (_contaEmTrocaDeSenha == null && _contas.Contem(endereco))
        {
            MostrarErroDaConta("esta conta já está na lista");
            return;
        }

        EsconderErroDaConta();
        BotaoConectarConta.IsEnabled = false;
        BotaoConectarConta.Content = "Conectando…";

        // Rastro no terminal pelo mesmo motivo do pulso do turno: sem ele, "Conectando…" e um
        // ponto âmbar são tudo que se vê, e não dá para saber qual servidor foi tentado nem por
        // que o resultado foi o que foi. A SENHA nunca entra aqui.
        var candidatos = ImapHostGuesser.Candidatos(endereco);
        Console.WriteLine($"[EMAIL] Conectando {endereco} — candidatos: "
                          + string.Join(", ", candidatos.Select(c => $"{c.Host}:{c.Port}")));

        MailLoginResult resultado;
        try
        {
            resultado = await _servicoDeEmail.TestLoginAsync(
                endereco, senha, System.Threading.CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Exceção do cliente NÃO vai para a tela (§3.12): o usuário lê o que pode fazer,
            // não o stack. O detalhe fica no console.
            Console.WriteLine($"[EMAIL] {endereco}: exceção ao testar login — {ex.Message}");
            resultado = new MailLoginResult(
                false, default, "não foi possível entrar. Verifique o e-mail e a senha de app.", false);
        }

        BotaoConectarConta.Content = "Conectar conta";
        AtualizarBotaoConectar();

        if (!resultado.Ok)
        {
            // O formulário FICA aberto e a senha continua no campo — §9 passo 6. Nada é
            // gravado: nem conta, nem senha.
            string motivo = resultado.Erro.Length > 0
                ? resultado.Erro
                : "não foi possível entrar. Verifique o e-mail e a senha de app.";

            Console.WriteLine($"[EMAIL] {endereco}: RECUSADO — {motivo}. Nada gravado.");
            MostrarErroDaConta(motivo);
            return;
        }

        _cofre.Guardar(endereco, senha);

        var alvo = _contaEmTrocaDeSenha;
        if (alvo == null)
        {
            alvo = new MailAccount { Address = endereco };
            var entrada = _contas.Adicionar(alvo);
            if (!entrada.Ok)
            {
                MostrarErroDaConta(entrada.Erro);
                return;
            }
        }

        alvo.ImapHost = resultado.Endpoint.Host;
        alvo.ImapPort = resultado.Endpoint.Port;
        alvo.UseSsl = resultado.Endpoint.UseSsl;
        alvo.HasPassword = true;

        // Verificado = false é o caminho do esqueleto: a conta entra, mas a linha nasce âmbar
        // com "verificação pendente" — nunca verde. §7 A15 pede que só entre conta cujo login
        // passou; enquanto não há IMAP, o desvio fica VISÍVEL na tela em vez de escondido.
        alvo.Status = resultado.Verificado ? MailAccountStatus.Ok : MailAccountStatus.Checking;
        alvo.StatusText = resultado.Verificado
            ? $"{alvo.ImapHost}:{alvo.ImapPort} · conectada agora"
            : TextoDeEstadoEmRepouso(true, alvo.ImapHost, alvo.ImapPort);

        Console.WriteLine($"[EMAIL] {alvo.Address}: senha guardada no cofre, "
                          + $"servidor {alvo.ImapHost}:{alvo.ImapPort} "
                          + $"({(resultado.Verificado ? "login CONFIRMADO" : "login NÃO verificado")}).");

        PersistirContas();
        FecharFormularioDeConta();

        // §6.2.1 de tela-chat: "sucesso -> fecha o modal, a aba passa a mostrar a lista e a
        // PRIMEIRA VARREDURA começa". A senha já está em mão aqui, então não volta ao cofre.
        await VarrerAsync(alvo, senha);
    }

    private void TornarPrincipal_Click(object sender, RoutedEventArgs e)
    {
        if (ContaDoBotao(sender) is not MailAccount conta) return;

        _contas.TornarPrincipal(conta);
        PersistirContas();
    }

    /// <summary>
    /// Esquece até onde já se leu e triou nesta caixa.
    /// <para>
    /// Nasceu de uma necessidade de teste: sem isto, experimentar a triagem depende de chegar
    /// e-mail novo, e a caixa de quem já rodou o digest fica "em dia" o resto do dia. Apagar o
    /// marcador faz a próxima leitura voltar a varrer a janela inteira por data.
    /// </para>
    /// <para>
    /// Não toca na caixa do usuário: o que some é o NOSSO registro de progresso. Nenhuma
    /// mensagem é marcada, movida ou apagada — a leitura sempre foi em EXAMINE.
    /// </para>
    /// </summary>
    private void ResetarLeitura_Click(object sender, RoutedEventArgs e)
    {
        if (ContaDoBotao(sender) is not MailAccount conta) return;

        _estado.Remover(conta.Address);

        conta.Status = MailAccountStatus.Checking;
        conta.StatusText = $"{conta.ImapHost}:{conta.ImapPort} · leitura zerada — a próxima varre tudo";

        Console.WriteLine($"[EMAIL] {conta.Address}: progresso de leitura e triagem apagado; " +
                          "a próxima passada recomeça pela data.");
    }

    /// <summary>
    /// Escolhe as pastas que a triagem lê além da caixa de entrada.
    /// <para>
    /// A lista vem do servidor na hora do clique. Sem rede, a janela abre só com o que já estava
    /// marcado e avisa: nada é desmarcado por causa de uma listagem que falhou.
    /// </para>
    /// </summary>
    private async void PastasDaConta_Click(object sender, RoutedEventArgs e)
    {
        if (ContaDoBotao(sender) is not MailAccount conta) return;

        IReadOnlyList<string> oferecidas = Array.Empty<string>();
        string? senha = _cofre.Ler(conta.Address);

        if (_servicoDeEmail.Disponivel && !string.IsNullOrEmpty(senha))
        {
            string antes = conta.StatusText;
            conta.StatusText = $"{conta.ImapHost}:{conta.ImapPort} · listando as pastas…";

            try
            {
                oferecidas = await _servicoDeEmail.ListarPastasAsync(
                    conta.Address, senha,
                    new ImapEndpoint(conta.ImapHost, conta.ImapPort, conta.UseSsl),
                    _cancelamento.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;   // janela fechou no meio
            }
            finally
            {
                conta.StatusText = antes;
            }
        }

        var escolhidas = PastasDaContaWindow.Escolher(this, conta.Address, oferecidas, conta.Pastas);
        if (escolhidas == null) return;

        conta.Pastas = escolhidas;
        PersistirContas();

        Console.WriteLine($"[EMAIL] {conta.Address}: {escolhidas.Count} pasta(s) além da INBOX na triagem.");
    }

    private void RemoverConta_Click(object sender, RoutedEventArgs e)
    {
        if (ContaDoBotao(sender) is not MailAccount conta) return;

        if (!_contas.PodeRemover(conta))
        {
            AvisoWindow.Informar(this, AvisoWindow.Tom.Cuidado, "Não dá ainda",
                "Promova outra conta a principal antes de remover esta.",
                "A conta principal é a que a triagem usa por padrão.");
            return;
        }

        // Apaga uma credencial do disco: confirmação ANTES de executar.
        bool permitido = ConfirmDialog.Perguntar(
            this,
            "Remover esta conta de e-mail?",
            $"A caixa {conta.Address} sai da lista e a senha de app dela é apagada do cofre. "
                + "A conta de e-mail em si não é afetada.",
            dica: "apaga a senha guardada",
            acao: "Remover conta",
            temVolta: true,
            pill: "Dá para conectar de novo");

        if (!permitido) return;

        var saida = _contas.Remover(conta);
        if (!saida.Ok) return;

        // A senha sai no MESMO comando: conta removida com senha para trás seria credencial
        // órfã em disco, sem nada na interface que a mencionasse.
        _cofre.Remover(conta.Address);

        // O estado sai junto: deixar uidValidity e lastUid para trás faria a mesma caixa,
        // reconectada depois, começar de um UID que ela não tem mais motivo para confiar.
        _estado.Remover(conta.Address);

        Console.WriteLine($"[EMAIL] {conta.Address}: conta removida, senha apagada do cofre e estado descartado.");
        PersistirContas();

        if (ReferenceEquals(_contaEmTrocaDeSenha, conta)) FecharFormularioDeConta();
    }

    /// <summary>
    /// Lê todas as caixas que têm senha no cofre, no máximo três ao mesmo tempo.
    /// </summary>
    private async System.Threading.Tasks.Task VarrerTodasAsync()
    {
        if (!_servicoDeEmail.Disponivel) return;

        var comSenha = _contas.Contas.Where(c => c.HasPassword).ToList();
        if (comSenha.Count == 0) return;

        using var vaga = new System.Threading.SemaphoreSlim(CaixasEmParalelo);

        await System.Threading.Tasks.Task.WhenAll(comSenha.Select(async conta =>
        {
            await vaga.WaitAsync(_cancelamento.Token).ConfigureAwait(true);
            try { await VarrerAsync(conta, senha: null).ConfigureAwait(true); }
            finally { vaga.Release(); }
        })).ConfigureAwait(true);
    }

    /// <summary>
    /// Uma varredura. <paramref name="senha"/> nula manda buscar no cofre — o caminho de
    /// abertura não tem a senha em mão, o de conexão recém-feita tem.
    /// </summary>
    private async System.Threading.Tasks.Task VarrerAsync(MailAccount conta, string? senha)
    {
        if (!_servicoDeEmail.Disponivel) return;

        senha ??= _cofre.Ler(conta.Address);
        if (string.IsNullOrEmpty(senha))
        {
            conta.Status = MailAccountStatus.Error;
            conta.StatusText = "senha de app ausente — use “alterar senha de app”";
            return;
        }

        conta.Status = MailAccountStatus.Checking;
        conta.StatusText = $"{conta.ImapHost}:{conta.ImapPort} · lendo a caixa…";

        var guardado = _estado.Ler(conta.Address);
        uint partida = guardado?.LastUid ?? 0;

        // O "a partir de" impresso aqui é uma INTENÇÃO, não um fato: quem confirma é o selo de
        // validade, e ele só aparece depois de abrir a pasta. A linha de resultado abaixo diz o
        // que de fato aconteceu.
        Console.WriteLine(partida > 0
            ? $"[EMAIL] {conta.Address}: varrendo {conta.ImapHost}:{conta.ImapPort}, "
              + $"tentando partir do UID {partida}."
            : $"[EMAIL] {conta.Address}: varrendo {conta.ImapHost}:{conta.ImapPort}, "
              + $"primeira leitura — últimos {JanelaDeArranqueEmDias} dia(s).");

        MailScanResult r;
        try
        {
            r = await _servicoDeEmail.VarrerAsync(
                conta.Address, senha,
                new ImapEndpoint(conta.ImapHost, conta.ImapPort, conta.UseSsl),
                DateTime.UtcNow.AddDays(-JanelaDeArranqueEmDias),
                guardado,
                _cancelamento.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;   // janela fechou no meio
        }

        if (!r.Ok)
        {
            conta.Status = MailAccountStatus.Error;
            conta.StatusText = r.Erro;
            Console.WriteLine($"[EMAIL] {conta.Address}: varredura sem resultado — {r.Erro}");
            return;
        }

        if (guardado != null && guardado.UidValidity != r.UidValidity)
            Console.WriteLine($"[EMAIL] {conta.Address}: uidValidity mudou "
                              + $"({guardado.UidValidity} -> {r.UidValidity}); recomeçando pela data.");

        // Até onde se leu. Na incremental preserva-se o maior, porque uma busca VAZIA devolve
        // zero e gravar esse zero apagaria o progresso — um fim de semana sem e-mail bastaria
        // para a caixa inteira voltar a parecer novidade na segunda-feira. Na busca por data
        // não há o que preservar: ou é a primeira leitura, ou o selo trocou e o UID guardado é
        // de outra numeração, onde "maior" não quer dizer "mais recente".
        uint ultimoUid = r.Incremental ? Math.Max(partida, r.UltimoUid) : r.UltimoUid;

        // O ponteiro da TRIAGEM e os das pastas extras são do vigia: esta contagem só os
        // carrega adiante. Gravar um estado novo só com os campos da contagem zerava
        // LastTriagedUid a cada abertura das configurações (estado.json com lastTriagedUid 0
        // e o vigia reabrindo "primeira triagem, pela data" a cada arranque). Selo trocado
        // descarta tudo: numeração nova não se compara com a antiga.
        bool mesmoSelo = guardado != null && guardado.UidValidity == r.UidValidity;

        _estado.Gravar(conta.Address, new EstadoDaCaixa
        {
            UidValidity = r.UidValidity,
            LastUid = ultimoUid,
            LastReadUtc = DateTime.UtcNow,
            LastTriagedUid = mesmoSelo ? guardado!.LastTriagedUid : 0,
            LastTriageUtc = mesmoSelo ? guardado!.LastTriageUtc : null,
            Pastas = guardado?.Pastas ?? new Dictionary<string, EstadoDaPasta>()
        });

        conta.Status = MailAccountStatus.Ok;
        conta.LastReadUtc = DateTime.UtcNow;
        conta.StatusText = $"{conta.ImapHost}:{conta.ImapPort} · "
                           + $"{ResumoDaVarredura(r)} · leitura {DateTime.Now:HH:mm}";

        Console.WriteLine($"[EMAIL] {conta.Address}: "
                          + (r.Incremental
                              ? $"busca incremental a partir do UID {partida}"
                              : $"busca por data, últimos {JanelaDeArranqueEmDias} dia(s)")
                          + $" — {r.Mensagens} mensagem(ns), {r.NaoLidas} por ler. "
                          + $"uidValidity={r.UidValidity} últimoUid={ultimoUid}");
    }

    /// <summary>
    /// A frase que descreve o que a varredura OLHOU.
    /// <para>
    /// Duas buscas diferentes não podem sair com a mesma frase. "12 em 3d" depois de uma busca
    /// incremental diria que se conferiu três dias quando se conferiu só o que chegou desde a
    /// última vez — e "0 em 3d" numa caixa cheia seria simplesmente falso.
    /// </para>
    /// </summary>
    private string ResumoDaVarredura(MailScanResult r)
    {
        if (!r.Incremental)
            return $"{r.Mensagens} em {JanelaDeArranqueEmDias}d, {r.NaoLidas} por ler";

        return r.Mensagens == 0
            ? "em dia, nada novo"
            : $"{r.Mensagens} nova(s), {r.NaoLidas} por ler";
    }

    /// <summary>A conta da linha em que o botão clicado vive.</summary>
    private static MailAccount? ContaDoBotao(object sender) =>
        (sender as FrameworkElement)?.DataContext as MailAccount;

    private void MostrarErroDaConta(string mensagem)
    {
        ErroDaContaTexto.Text = mensagem;
        ErroDaConta.Visibility = Visibility.Visible;
    }

    private void EsconderErroDaConta()
    {
        ErroDaContaTexto.Text = "";
        ErroDaConta.Visibility = Visibility.Collapsed;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Estado sujo — §4 "GATILHOS DE IsDirty"
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Mudança de seleção, de texto ou de switch sujam. Foco, hover e rolagem não.
    /// </summary>
    private void Campo_Mudou(object sender, RoutedEventArgs e) => MarcarSujo();

    /// <summary>
    /// Esquece o que a iniciativa aprendeu. Vale na hora, sem "Salvar": não é configuração, é
    /// memória dela — e o arquivo é regravado pela instância viva, no App.
    /// </summary>
    private void ZerarIniciativa_Click(object sender, RoutedEventArgs e)
    {
        App.ZerarIniciativa();
        IniciativaResumo.Text = App.ResumoDaIniciativa();
    }

    /// <summary>
    /// Os hábitos do personagem ativo, cada um com o botão de tirar. Os que ainda não foram
    /// vistos de novo aparecem como "se firmando": estão guardados, mas não vão ao prompt.
    /// </summary>
    private void MostrarHabitos()
    {
        HabitosLista.Children.Clear();

        string personagem = _currentSettings.ActiveCharacter;
        var habitos = new Habitos();
        var todos = habitos.De(personagem);
        if (todos.Count == 0)
        {
            HabitosLista.Children.Add(new TextBlock
            {
                Text = "Nenhum hábito ainda.",
                Style = (Style)FindResource("FieldHelpText")
            });
            return;
        }

        var atributos = new StatusDosPersonagens().De(personagem, ConversationService.PerfilDoPersonagem(personagem)?.Atributos);
        var ativos = habitos.Ativos(personagem, DateTime.UtcNow, Temperamento.De(atributos).Esquecimento);

        foreach (var h in todos)
        {
            var linha = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };

            var esquecer = new System.Windows.Controls.Button
            {
                Content = "Esquecer",
                Tag = h.Texto,
                Margin = new Thickness(10, 0, 0, 0),
                Style = (Style)FindResource("QuietButton")
            };
            esquecer.Click += EsquecerHabito_Click;
            DockPanel.SetDock(esquecer, Dock.Right);
            linha.Children.Add(esquecer);

            linha.Children.Add(new TextBlock
            {
                Text = $"{(h.Evita ? "Evita" : "Faz")}: {h.Texto} · visto {h.Vezes}× · "
                       + (ativos.Any(a => a.Texto == h.Texto) ? "em uso" : "se firmando"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource("FieldHelpText")
            });

            HabitosLista.Children.Add(linha);
        }
    }

    /// <summary>Tira um hábito. Vale na hora, sem "Salvar", como zerar a iniciativa: é memória dela.</summary>
    private void EsquecerHabito_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string texto) return;

        new Habitos().Esquecer(_currentSettings.ActiveCharacter, texto);
        MostrarHabitos();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Restaurar padrões
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Devolve aos padrões os campos da página que pediu.
    /// <para>
    /// POR PÁGINA, e não um botão só para a tela: quem quer voltar um número de e-mail atrás
    /// não quer perder de quebra o provedor, o modelo e o personagem. E o padrão vem de um
    /// <c>UserAppSettings</c> recém-criado, que é a definição de padrão que já existe — uma
    /// segunda lista de valores aqui sairia de sincronia na primeira mudança.
    /// </para>
    /// <para>
    /// Restaura os controles, NÃO grava: sair sem salvar continua desfazendo, como em qualquer
    /// outra edição da tela.
    /// </para>
    /// </summary>
    private void Restaurar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string alvo) return;
        if (!Enum.TryParse<PaginaDeConfiguracoes>(alvo, out var pagina)) return;

        var padrao = new UserAppSettings();

        switch (pagina)
        {
            case PaginaDeConfiguracoes.Identidade:
                if (CharacterComboBox.ItemsSource is System.Collections.IEnumerable itens)
                    foreach (var item in itens)
                        if (string.Equals(item?.ToString(), padrao.ActiveCharacter, StringComparison.Ordinal))
                            CharacterComboBox.SelectedItem = item;
                TemaComboBox.SelectedValue = padrao.Tema;
                NomeDoUsuarioTextBox.Text = padrao.NomeDoUsuario;
                break;

            case PaginaDeConfiguracoes.Conexao:
                // Keep-alive, teto de contexto e system prompt vieram do Avançado: são
                // parâmetros da CONEXÃO com o modelo, e moravam longe do modelo que configuram.
                SendSystemPromptSwitch.IsChecked = padrao.SendSystemPrompt;
                SemColetaSwitch.IsChecked = padrao.OpenRouterSemColetaDeDados;
                ProvedorFixoComboBox.Text = padrao.OpenRouterProvedorFixo;
                // O perfil de fábrica DO PROVEDOR NA TELA. O provedor e a chave ficam: restaurar
                // não é trocar de provedor nem apagar credencial.
                {
                    ColherPerfil(_provedorNaTela);
                    var restaurado = ProvedoresDeIa.PerfilPadrao(_provedorNaTela);

                    // O OpenRouter não tem modelo de fábrica — o padrão é vazio. Restaurar ali
                    // apagava o modelo escolhido e deixava a conversa sem ter com quem falar;
                    // o modelo é escolha, como o provedor, e fica.
                    if (restaurado.Modelo.Length == 0) restaurado.Modelo = _perfis[_provedorNaTela].Modelo;

                    _perfis[_provedorNaTela] = restaurado;
                    MostrarPerfil(_provedorNaTela);
                }
                break;

            case PaginaDeConfiguracoes.Email:
                // As CONTAS ficam de fora. "Restaurar padrões" não é "apagar minhas caixas e
                // as senhas do cofre" — remover conta tem botão próprio, com confirmação.
                MailWindowTextBox.Text = padrao.MailWindowDays.ToString();
                MailTimeoutTextBox.Text = padrao.MailTimeoutSeconds.ToString();
                MailJournalTextBox.Text = padrao.MailJournalDays.ToString();
                MailTriageThinkingSwitch.IsChecked = padrao.MailTriageThinking;
                EmailSoLocalSwitch.IsChecked = padrao.EmailSoLocal;
                TriagemProvedorComboBox.SelectedItem = padrao.MailTriageProvider;
                TriagemModeloComboBox.Text = padrao.MailTriageModel;
                break;

            case PaginaDeConfiguracoes.Shadow:
                ShadowAssistantSwitch.IsChecked = padrao.ShadowAssistantEnabled;
                ShadowMailSwitch.IsChecked = padrao.ShadowHandlesMail;
                ShadowMailPreviewTextBox.Text = padrao.ShadowMailPreviewCount.ToString();
                IniciativaSwitch.IsChecked = padrao.IniciativaLigada;
                MensagensPorDiaTextBox.Text = padrao.MensagensPorDia.ToString();
                IniciativaLogSwitch.IsChecked = padrao.IniciativaLogging;
                HabitosSwitch.IsChecked = padrao.AprenderHabitos;
                SilencioInicioTextBox.Text = padrao.SilencioInicio;
                SilencioFimTextBox.Text = padrao.SilencioFim;
                AtualizarAjudaDoShadow();
                break;

            case PaginaDeConfiguracoes.Ferramentas:
                IntelligentToolsSwitch.IsChecked = padrao.EnableIntelligentTools;
                ConfirmDangerousSwitch.IsChecked = padrao.ConfirmDangerousCommands;
                FiltrarSaidaSwitch.IsChecked = padrao.FiltrarSaidaDeComandos;
                MaxIterationsTextBox.Text = padrao.MaxTurnIterations.ToString();
                // A lista de dispensa volta ao padrão, que é VAZIA — tudo volta a perguntar.
                // Restaurar APERTA a segurança aqui, mas o texto abaixo do campo diz na hora o
                // que passou a valer de qualquer forma: mudança calada é o que não pode existir.
                PastasSemConfirmacaoTextBox.Text = padrao.PastasSemConfirmacao;
                AtualizarResumoDasPastas();
                break;

            case PaginaDeConfiguracoes.Memoria:
                KeepAssistantSpeechSwitch.IsChecked = padrao.KeepAssistantSpeech;
                CompactionTriggerTextBox.Text = ParaPorcento(padrao.CompactionTrigger);
                MemoryFractionTextBox.Text = ParaPorcento(padrao.MemoryFraction);
                MostrarMemoria(padrao);
                break;

            case PaginaDeConfiguracoes.Avancado:
                ThinkingInHistorySwitch.IsChecked = padrao.ThinkingInHistory;
                break;

            case PaginaDeConfiguracoes.Logs:
                VerboseLoggingSwitch.IsChecked = padrao.VerboseConsoleLogging;
                ExecutionLogSwitch.IsChecked = padrao.ExecutionLogging;
                CompactionLogSwitch.IsChecked = padrao.CompactionLogging;
                break;
        }

        MarcarSujo();
    }

    /// <summary>
    /// Diz onde os arquivos de log ficam, e quantos são.
    /// <para>
    /// Uma chave que grava em disco e não diz ONDE obriga o usuário a procurar. Recalculado a
    /// cada visita à página, e não uma vez na abertura: os arquivos nascem enquanto a tela está
    /// aberta.
    /// </para>
    /// </summary>
    private void AtualizarPastaDeLogs()
    {
        string pasta = DirectoryService.LogsDir;

        try
        {
            var arquivos = System.IO.Directory.Exists(pasta)
                ? System.IO.Directory.GetFiles(pasta, "execucao-*.log")
                : Array.Empty<string>();

            long bytes = arquivos.Sum(a => { try { return new System.IO.FileInfo(a).Length; } catch { return 0L; } });

            PastaDeLogsTexto.Text = arquivos.Length == 0
                ? pasta + Environment.NewLine + "(nenhum registro de execução gravado ainda)"
                : pasta + Environment.NewLine
                  + $"{arquivos.Length} arquivo(s), {bytes / 1024.0 / 1024:0.#} MB. "
                  + $"Os {RegistroDeExecucao.ArquivosMantidos} mais recentes ficam; os antigos são apagados.";
        }
        catch (Exception ex)
        {
            PastaDeLogsTexto.Text = pasta + Environment.NewLine
                                    + $"(não consegui ler a pasta: {ex.Message})";
        }
    }


    // ─────────────────────────────────────────────────────────────────────
    // Ferramentas — pastas sem confirmação e autorizações da sessão
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Diz, em português, o que a lista de pastas passou a significar.
    /// <para>
    /// O campo é texto livre: uma linha com erro de digitação some da lista sem avisar, e o
    /// usuário sairia da tela achando que dispensou a confirmação de uma pasta quando não
    /// dispensou. Mostrar as pastas que de fato valeram é a única forma de ele perceber.
    /// </para>
    /// </summary>
    private void AtualizarResumoDasPastas()
    {
        var raizes = PastasSemConfirmacao.Analisar(PastasSemConfirmacaoTextBox.Text);

        if (raizes.Count == 0)
        {
            PastasSemConfirmacaoResumo.Text =
                "Nenhuma pasta configurada: toda gravação e toda edição pedem confirmação.";
            return;
        }

        var faltando = raizes.Where(r => !System.IO.Directory.Exists(r)).ToList();

        PastasSemConfirmacaoResumo.Text =
            $"Sem confirmação agora: {string.Join(" | ", raizes)}."
            + (faltando.Count == 0
                ? ""
                : Environment.NewLine
                  + $"Ainda não existe(m) no disco: {string.Join(" | ", faltando)}. "
                  + "Confira se digitou certo — uma pasta errada aqui só faz o card continuar aparecendo.");
    }

    /// <summary>Reavalia a ajuda a cada tecla: o efeito da linha digitada aparece na hora.</summary>
    private void PastasSemConfirmacao_Mudou(object sender, TextChangedEventArgs e)
    {
        if (PastasSemConfirmacaoResumo == null) return;
        AtualizarResumoDasPastas();
        MarcarSujo();
    }

    /// <summary>
    /// Mostra o que o usuário autorizou nesta sessão.
    /// <para>
    /// A lista vive só em memória e some quando o app fecha — mas enquanto ele está aberto ela é
    /// uma decisão de segurança tomada por clique e depois invisível. Ver é o que permite
    /// desfazer.
    /// </para>
    /// </summary>
    private void AtualizarAutorizacoes()
    {
        var lista = AlwaysAllowSession.Listar();

        if (lista.Count == 0)
        {
            AutorizacoesTexto.Text = "Nada autorizado nesta sessão.";
            LimparAutorizacoes.IsEnabled = false;
            return;
        }

        LimparAutorizacoes.IsEnabled = true;

        AutorizacoesTexto.Text = string.Join(
            Environment.NewLine,
            lista.Select(x =>
            {
                string cmd = x.Cmd.Replace("\r", " ").Replace("\n", " ").Trim();
                if (cmd.Length > 90) cmd = cmd[..90] + "…";
                // Substantivo, e nao o rotulo em gerundio da trilha de acoes: aqui a lista e de
                // coisas AUTORIZADAS, e "[Executando comando] git status" leria como se o
                // comando estivesse rodando agora.
                string tipo = x.Tool switch
                {
                    Ferramentas.Shell => "Comando",
                    Ferramentas.Habilidade => "Habilidade",
                    "materialize_skill" => "Habilidade",
                    _ => x.Tool
                };

                return $"[{tipo}] {cmd}";
            }));
    }

    /// <summary>
    /// Esquece as autorizações da sessão. Vale na hora, sem passar por "Salvar": a lista não é
    /// uma configuração de disco, e deixar um comando autorizado até o próximo Salvar seria
    /// deixá-lo autorizado exatamente enquanto o usuário acha que já revogou.
    /// </summary>
    private void LimparAutorizacoes_Click(object sender, RoutedEventArgs e)
    {
        AlwaysAllowSession.Clear();
        AtualizarAutorizacoes();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Memória — onde a conversa mora
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Onde ficam as sessões, quantas são e quanto ocupam.
    /// <para>
    /// O <c>raw.jsonl</c> de cada sessão é a fonte de verdade da conversa e nunca é apagado por
    /// nós. Dizer isso na tela é o que evita a pergunta "onde foi parar o que eu conversei" e,
    /// principalmente, a suposição errada de que compactar joga algo fora.
    /// </para>
    /// </summary>
    private void AtualizarPastaDeMemoria()
    {
        string pasta = DirectoryService.MemoryDir;

        try
        {
            string sessoes = System.IO.Path.Combine(pasta, "sessions");

            var pastas = System.IO.Directory.Exists(sessoes)
                ? System.IO.Directory.GetDirectories(sessoes)
                : Array.Empty<string>();

            int diarios = pastas.Count(d =>
            {
                try
                {
                    return System.IO.File.Exists(
                        System.IO.Path.Combine(d, RegistroDaCompactacao.NomeDoArquivo));
                }
                catch { return false; }
            });

            long bytes = pastas.Sum(d =>
            {
                try
                {
                    return System.IO.Directory.GetFiles(d, "*", System.IO.SearchOption.AllDirectories)
                        .Sum(a => { try { return new System.IO.FileInfo(a).Length; } catch { return 0L; } });
                }
                catch { return 0L; }
            });

            PastaDeMemoriaTexto.Text = pastas.Length == 0
                ? pasta + Environment.NewLine + "(nenhuma conversa gravada ainda)"
                : pasta + Environment.NewLine
                  + $"{pastas.Length} conversa(s), {bytes / 1024.0 / 1024:0.#} MB. "
                  + "A transcrição bruta de cada uma fica guardada e não é apagada: compactar "
                  + "encurta o que vai para o modelo, não o que está no disco."
                  + Environment.NewLine
                  + (diarios == 0
                      ? "O diário da compactação está desligado — a chave fica na aba Logs."
                      : $"{diarios} conversa(s) com diário da compactação "
                        + $"({RegistroDaCompactacao.NomeDoArquivo}).");
        }
        catch (Exception ex)
        {
            PastaDeMemoriaTexto.Text = pasta + Environment.NewLine
                                       + $"(não consegui ler a pasta: {ex.Message})";
        }
    }

    /// <summary>Abre a pasta no Explorer, como na aba Logs.</summary>
    /// <summary>O texto dos fatos como foi carregado: só regrava o arquivo se o usuário mexeu.</summary>
    private string _fatosAbertos = "";

    /// <summary>
    /// Copia conversas, fatos e lembretes em texto claro para a pasta escolhida. A cifra é da
    /// conta do Windows; esta cópia é o que sobrevive a uma reinstalação ou troca de máquina.
    /// </summary>
    private void ExportarMemoria_Click(object sender, RoutedEventArgs e)
    {
        using var dialogo = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Onde gravar a cópia em texto claro da memória do AIB",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dialogo.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        try
        {
            string destino = System.IO.Path.Combine(
                dialogo.SelectedPath, "AIB-memoria-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            int arquivos = AIB.Services.Memory.CifraDaMemoria.Exportar(destino);
            ExportarMemoriaResultado.Text =
                $"{arquivos} arquivo(s) copiados em texto claro para {destino}. Guarde em lugar seguro: qualquer um que abrir a pasta lê tudo.";
        }
        catch (Exception ex)
        {
            ExportarMemoriaResultado.Text = "Não consegui exportar: " + ex.Message;
        }
    }

    private void AbrirPastaDeMemoria_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DirectoryService.MemoryDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = DirectoryService.MemoryDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONFIG] não consegui abrir a pasta de memória: {ex.Message}");
        }
    }

    /// <summary>Abre a pasta no Explorer. É o gesto que a pessoa faria em seguida, de qualquer jeito.</summary>
    private void AbrirPastaDeLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DirectoryService.LogsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = DirectoryService.LogsDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONFIG] não consegui abrir a pasta de logs: {ex.Message}");
        }
    }

    /// <summary>
    /// Simula, grava e abre o arquivo. Gravar e abrir falham por motivos diferentes, e a
    /// mensagem não pode dizer que o arquivo não existe quando só o editor não abriu.
    /// </summary>
    private void ImprimirPrompt_Click(object sender, RoutedEventArgs e)
    {
        RetratoDoPromptTexto.Visibility = Visibility.Visible;

        if (SimularPrimeiroEnvio == null)
        {
            RetratoDoPromptTexto.Text = "Sem conversa ligada a esta janela. Abra as configurações pela janela do chat.";
            return;
        }

        string caminho;
        try
        {
            var agora = DateTime.Now;
            caminho = AIB.Services.Ai.RetratoDoEnvio.Gravar(
                AIB.Services.Ai.RetratoDoEnvio.Renderizar(SimularPrimeiroEnvio(), agora),
                DirectoryService.LogsDir, agora);
        }
        catch (Exception ex)
        {
            RetratoDoPromptTexto.Text = $"Não consegui simular o envio: {ex.Message}";
            return;
        }

        var linhas = new List<string> { caminho };

        // Mudança não salva não entra na simulação. Sem o aviso, quem acabou de trocar o
        // personagem aqui leria a alma do anterior e concluiria que a troca não pegou.
        if (_sujo)
            linhas.Add("Há mudanças não salvas nesta tela: a simulação usou o que está salvo.");

        if (!string.Equals(_currentSettings.AiProvider, "Ollama", StringComparison.Ordinal))
            linhas.Add("O corpo está no formato do Ollama; o seu provedor recebe as mesmas mensagens e ferramentas em outro envelope.");

        RetratoDoPromptTexto.Text = string.Join(Environment.NewLine, linhas);

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = caminho,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONFIG] simulação gravada, mas não consegui abrir o arquivo: {ex.Message}");
        }
    }

    /// <summary>
    /// Fração para o número que o usuário lê. 0,85 na configuração é "85" na tela: ninguém
    /// pensa em fração de conversa, pensa em porcentagem.
    /// </summary>
    public static string ParaPorcento(double fracao) =>
        Math.Round(fracao * 100).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Lê um número da caixa; texto ilegível mantém o valor que já estava. Zerar em silêncio
    /// seria trocar a configuração do usuário porque ele apagou o campo para redigitar.
    /// </summary>
    private static int Numero(System.Windows.Controls.TextBox caixa, int seDerErrado) =>
        int.TryParse((caixa.Text ?? "").Trim(), out int n) ? n : seDerErrado;

    private static double DePorcento(System.Windows.Controls.TextBox caixa, double seDerErrado) =>
        int.TryParse((caixa.Text ?? "").Trim(), out int n) ? n / 100.0 : seDerErrado;

    /// <summary>Ligar ou desligar o Shadow muda o que a linha da triagem pode prometer.</summary>
    private void ShadowSwitch_Mudou(object sender, RoutedEventArgs e)
    {
        MarcarSujo();
        AtualizarAjudaDoShadow();
    }

    /// <summary>
    /// A linha de ajuda da triagem de e-mail, derivada do estado real.
    /// <para>
    /// Uma frase fixa aqui mentiria em dois dos três casos: com o Shadow desligado ela promete
    /// um trabalho que ninguém vai fazer; sem caixa conectada, promete leitura de uma caixa que
    /// não existe. É o mesmo defeito da linha de estado da conta, que já anunciou uma leitura
    /// que nunca poderia acontecer — a frase tem de ser função do estado, não constante.
    /// </para>
    /// </summary>
    public void AtualizarAjudaDoShadow()
    {
        if (ShadowMailAjuda == null) return;

        bool shadowLigado = ShadowAssistantSwitch.IsChecked == true;
        bool temCaixa = MailAccountList.AlgumaCaixaPronta(
            _currentSettings.MailAccounts, _cofre);

        // A triagem é INDEPENDENTE do orbe: o orbe só mostra. A chave ficava desabilitada com
        // ele desligado e CONTINUAVA GRAVADA como ligada — a triagem rodava, lendo a caixa três
        // vezes por dia, e a tela dizia que não. Desabilitar uma chave sem desmarcá-la é pior
        // que não ter chave: ela esconde o que está acontecendo em vez de decidir.
        //
        // O que falta sem orbe não é o trabalho, é o pulso; e o resultado tem onde aparecer
        // mesmo assim — a lista de e-mails da conversa e o aviso da bandeja.
        ShadowMailAjuda.Text =
            !temCaixa ? "Nenhuma caixa conectada — conecte uma na página E-mail."
            : shadowLigado ? TextoDaTriagem
            : TextoDaTriagem + " " + TextoDaTriagemSemOrbe;
    }

    /// <summary>
    /// A metade que só vale com o orbe FORA da tela: dizer onde o resultado aparece, já que
    /// não haverá pulso. Sem esta frase, desligar o orbe parecia desligar a triagem junto.
    /// </summary>
    public const string TextoDaTriagemSemOrbe =
        "Com o Shadow fora do desktop ela continua rodando: o resultado aparece na aba E-mail da conversa e num aviso da bandeja.";

    /// <summary>
    /// O que a triagem faz HOJE (<see cref="AgendaDoVigia"/>): a sondagem de 20 em 20 minutos é só
    /// código e conta mensagens; o modelo só acorda no digest, três vezes por dia, para resumir
    /// e priorizar.
    /// </summary>
    public const string TextoDaTriagem =
        "O Shadow olha a caixa de 20 em 20 minutos sem acordar o modelo; três vezes por dia o digest resume e prioriza o que chegou.";

    private void MarcarSujo()
    {
        if (_carregando) return;

        _sujo = true;
        SaveButton.IsEnabled = true;
    }

    private void MarcarLimpo()
    {
        _sujo = false;
        SaveButton.IsEnabled = false;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Interações
    // ─────────────────────────────────────────────────────────────────────

    protected override void OnClosed(EventArgs e)
    {
        try { _cancelamento.Cancel(); } catch { }
        _cancelamento.Dispose();
        base.OnClosed(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // §3.12 — Esc DENTRO do formulário de conta cancela o formulário, e não a janela;
        // Enter conecta, quando o botão está habilitado. Sem isto, quem desiste de acrescentar
        // uma conta fecha a tela de configurações inteira por engano.
        if (FormularioDeConta.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                FecharFormularioDeConta();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && BotaoConectarConta.IsEnabled)
            {
                ConectarConta_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }

        // §4 TECLADO: Esc cancela; Enter salva, se houver alteração.
        if (e.Key == Key.Escape)
        {
            Cancel_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && _sujo)
        {
            Save_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    /// <summary>
    /// Troca de provedor: o que está na tela vai para o perfil do anterior, e o perfil do novo
    /// vem para a tela. Voltar traz tudo de volta como estava.
    /// </summary>
    private void ProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_carregando) return;
        if (ProviderComboBox.SelectedItem is not string provedor || provedor == _provedorNaTela) return;

        ColherPerfil(_provedorNaTela);
        _provedorNaTela = provedor;
        MostrarPerfil(provedor);
        MarcarSujo();
    }

    private void UrlTextBox_LostFocus(object sender, RoutedEventArgs e) => _ = RefreshModelsAsync();

    // ─────────────────────────────────────────────────────────────────────
    // Triagem de e-mail — provedor e modelo próprios
    // ─────────────────────────────────────────────────────────────────────

    private void TriagemProvedor_Mudou(object sender, SelectionChangedEventArgs e)
    {
        MarcarSujo();
        AtualizarAvisoDaTriagem();
        EncherModelosDaTriagem();
    }

    /// <summary>
    /// Com a triagem no OpenRouter, trechos dos e-mails saem da máquina. A tela diz isso onde a
    /// escolha é feita, e não num documento.
    /// </summary>
    private void AtualizarAvisoDaTriagem()
    {
        if (TriagemAviso == null) return;

        string? escolhido = TriagemProvedorComboBox.SelectedItem as string;
        bool fora = ProvedoresDeIa.EhNuvem(escolhido);
        TriagemAviso.Text = escolhido == ProvedoresDeIa.Google
            ? "No Google, remetente, assunto e o começo do corpo de cada e-mail triado são enviados ao Google — e as conversas abertas por \"Abrir com\" também rodam nele. No nível gratuito ele pode usar esse conteúdo para treinar."
            : fora
            ? "No OpenRouter, remetente, assunto e o começo do corpo de cada e-mail triado são enviados ao OpenRouter e ao modelo escolhido — e as conversas abertas por \"Abrir com\" também rodam nele."
            : "Quem lê os e-mails para classificar e quem conversa sobre o e-mail aberto por \"Abrir com\". No Ollama, nada sai desta máquina.";
        TriagemAviso.Foreground = (System.Windows.Media.Brush)FindResource(fora ? "WarnBrush" : "TextMutedBrush");
    }

    /// <summary>A lista do modelo da triagem vem da mesma fonte do provedor escolhido para ela.</summary>
    private void EncherModelosDaTriagem()
    {
        if (TriagemModeloComboBox == null) return;

        bool antes = _carregando;
        _carregando = true;
        try
        {
            string atual = TriagemModeloComboBox.Text;
            TriagemModeloComboBox.ItemsSource = (TriagemProvedorComboBox.SelectedItem as string) switch
            {
                ProvedoresDeIa.OpenRouter => _catalogo.Select(m => m.Id).ToList(),
                ProvedoresDeIa.Google => _modelosDoGoogle.ToList(),
                _ => (ModelComboBox.ItemsSource as IEnumerable<string>)?.ToList()
            };
            TriagemModeloComboBox.Text = atual;
        }
        finally
        {
            _carregando = antes;
        }

        if (TriagemProvedorComboBox.SelectedItem as string == ProvedoresDeIa.OpenRouter && _catalogo.Count == 0)
            _ = CarregarCatalogoAsync();
        if (TriagemProvedorComboBox.SelectedItem as string == ProvedoresDeIa.Google && !_googleConsultado)
            _ = CarregarModelosDoGoogleAsync();
    }

    /// <summary>
    /// Enche as DUAS listas de modelo — a principal e a do Shadow — com uma consulta só.
    /// <para>
    /// Cada uma recebe a sua PRÓPRIA cópia da lista. Duas ComboBox apontando para a mesma
    /// instância de coleção compartilham a CollectionView padrão do WPF, e com ela a
    /// "currency": mexer numa move a seleção da outra. Copiar é barato e mata a classe inteira
    /// de bug.
    /// </para>
    /// </summary>
    private async System.Threading.Tasks.Task RefreshModelsAsync()
    {
        LoadingProgress.Visibility = Visibility.Visible;
        try
        {
            // Endereço do perfil do Ollama, mesmo com o OpenRouter na tela: a triagem pode estar
            // no Ollama e precisa da lista dele.
            string url = _provedorNaTela == ProvedoresDeIa.Ollama ? UrlTextBox.Text : _perfis[ProvedoresDeIa.Ollama].Url;
            var modelos = await _settingsService.GetOllamaModelsAsync(url);
            if (modelos.Any())
            {
                // O que foi digitado à mão sobrevive à chegada da lista: um modelo que o Ollama
                // ainda não baixou continua sendo uma escolha legítima.
                string atual = ModelComboBox.Text;

                bool antes = _carregando;
                _carregando = true;
                try
                {
                    ModelComboBox.ItemsSource = modelos.ToList();
                    ModelComboBox.Text = atual;
                }
                finally
                {
                    _carregando = antes;
                }

                EncherModelosDaTriagem();
            }
        }
        catch
        {
            // Provedor fora do ar não é erro de configuração: o campo continua editável à mão.
        }
        finally
        {
            LoadingProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void AlterarChave_Click(object sender, RoutedEventArgs e)
    {
        NovaChaveLinha.Visibility = Visibility.Visible;
        NovaChaveBox.Focus();
    }

    private void DebugLink_Click(object sender, RoutedEventArgs e)
    {
        VerboseLoggingSwitch.IsChecked = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _currentSettings.ActiveCharacter = CharacterComboBox.SelectedItem?.ToString() ?? "Ayano";
        _currentSettings.Tema = TemaComboBox.SelectedValue as string ?? AIB.Ui.Tema.Escuro;
        _currentSettings.NomeDoUsuario = NomeDoUsuarioTextBox.Text ?? "";
        // O perfil na tela, os guardados, e o escolhido vira o ativo. A chave NÃO passa por aqui:
        // foi guardada no cofre pelo "Guardar" da própria linha.
        // AplicarPerfis ativa ANTES de gravar os outros: na ordem inversa, trocar de provedor
        // sobrescrevia o perfil do anterior com os valores de antes da edição.
        ColherPerfil(_provedorNaTela);
        string escolhido = ProviderComboBox.SelectedItem as string ?? ProvedoresDeIa.Ollama;
        _currentSettings.AplicarPerfis(escolhido, _perfis);

        _currentSettings.MailTriageProvider = TriagemProvedorComboBox.SelectedItem as string ?? ProvedoresDeIa.Ollama;
        _currentSettings.MailTriageModel = (TriagemModeloComboBox.Text ?? "").Trim();

        // O máximo de tokens vem do nível do usuário: é leitura, não preferência.

        _currentSettings.SendSystemPrompt = SendSystemPromptSwitch.IsChecked ?? true;
        _currentSettings.OpenRouterSemColetaDeDados = SemColetaSwitch.IsChecked ?? true;
        _currentSettings.OpenRouterProvedorFixo = (ProvedorFixoComboBox.Text ?? "").Trim();
        _currentSettings.VerboseConsoleLogging = VerboseLoggingSwitch.IsChecked ?? false;

        _currentSettings.ShadowAssistantEnabled = ShadowAssistantSwitch.IsChecked ?? false;
        _currentSettings.ShadowHandlesMail = ShadowMailSwitch.IsChecked ?? false;
        _currentSettings.IniciativaLigada = IniciativaSwitch.IsChecked ?? false;
        _currentSettings.MensagensPorDia = Numero(MensagensPorDiaTextBox, _currentSettings.MensagensPorDia);
        _currentSettings.IniciativaLogging = IniciativaLogSwitch.IsChecked ?? false;
        _currentSettings.AprenderHabitos = HabitosSwitch.IsChecked ?? false;
        // Hora ilegível volta ao que estava (o Sanear abaixo só cobre o que veio do disco).
        if (Iniciativa.Hora(SilencioInicioTextBox.Text) != null) _currentSettings.SilencioInicio = SilencioInicioTextBox.Text.Trim();
        if (Iniciativa.Hora(SilencioFimTextBox.Text) != null) _currentSettings.SilencioFim = SilencioFimTextBox.Text.Trim();

        _currentSettings.EnableIntelligentTools = IntelligentToolsSwitch.IsChecked ?? true;
        _currentSettings.ConfirmDangerousCommands = ConfirmDangerousSwitch.IsChecked ?? true;
        _currentSettings.FiltrarSaidaDeComandos = FiltrarSaidaSwitch.IsChecked ?? true;
        _currentSettings.PastasSemConfirmacao = (PastasSemConfirmacaoTextBox.Text ?? "").Trim();
        _currentSettings.ExecutionLogging = ExecutionLogSwitch.IsChecked ?? false;
        _currentSettings.CompactionLogging = CompactionLogSwitch.IsChecked ?? false;
        _currentSettings.KeepAssistantSpeech = KeepAssistantSpeechSwitch.IsChecked ?? true;

        // Os fatos não são configuração: vão para o facts.md, e só quando o texto mudou.
        string fatos = FatosTextBox.Text ?? "";
        if (fatos != _fatosAbertos && new AIB.Services.Memory.FactStore().Regravar(fatos)) _fatosAbertos = fatos;
        _currentSettings.ThinkingInHistory = ThinkingInHistorySwitch.IsChecked ?? false;
        _currentSettings.MailTriageThinking = MailTriageThinkingSwitch.IsChecked ?? false;
        _currentSettings.EmailSoLocal = EmailSoLocalSwitch.IsChecked ?? false;

        _currentSettings.ShadowMailPreviewCount =
            Numero(ShadowMailPreviewTextBox, _currentSettings.ShadowMailPreviewCount);
        _currentSettings.MailWindowDays = Numero(MailWindowTextBox, _currentSettings.MailWindowDays);
        _currentSettings.MailTimeoutSeconds = Numero(MailTimeoutTextBox, _currentSettings.MailTimeoutSeconds);
        _currentSettings.MailJournalDays = Numero(MailJournalTextBox, _currentSettings.MailJournalDays);
        _currentSettings.MaxTurnIterations = Numero(MaxIterationsTextBox, _currentSettings.MaxTurnIterations);
        _currentSettings.CompactionTrigger = DePorcento(CompactionTriggerTextBox, _currentSettings.CompactionTrigger);
        _currentSettings.MemoryFraction = DePorcento(MemoryFractionTextBox, _currentSettings.MemoryFraction);
        _currentSettings.MemoriaComModelo = TagDe(MemoriaQuemEscreveComboBox) != "codigo";
        _currentSettings.TurnosSoltos = Numero(TurnosSoltosTextBox, _currentSettings.TurnosSoltos);
        _currentSettings.TokensSoltos = Numero(TokensSoltosTextBox, _currentSettings.TokensSoltos);
        _currentSettings.TurnosPorCapitulo = int.TryParse(TurnosPorCapituloTextBox.Text, out int turnosPorCapitulo)
            ? turnosPorCapitulo : _currentSettings.TurnosPorCapitulo;
        _currentSettings.TokensPorCapitulo = int.TryParse(TokensPorCapituloTextBox.Text, out int tokensPorCapitulo)
            ? tokensPorCapitulo : _currentSettings.TokensPorCapitulo;
        _currentSettings.CapitulosPorAto = int.TryParse(TagDe(CapitulosPorAtoComboBox), out int porAto) ? porAto : 0;
        _currentSettings.EsconderResultadosDepoisDe = int.TryParse(TagDe(EsconderResultadosComboBox), out int esconder) ? esconder : 0;

        // Saneia ANTES de gravar. O usuário pode digitar 900% e o que for absurdo vira o mais
        // próximo válido — ele perde o exagero, não as configurações inteiras.
        _currentSettings.Sanear();

        _settingsService.SaveSettings(_currentSettings);
        MarcarLimpo();

        var chat = System.Windows.Application.Current.Windows.OfType<ChatWindow>().FirstOrDefault();
        chat?.ApplyCharacterUI();

        // Uma chave que grava e não faz nada até o próximo arranque se lê como quebrada. O
        // Shadow aparece ou some agora, e o visto da bandeja acompanha.
        App.AplicarEstadoDoOrbe();

        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // §3.9: descarta alterações e fecha; se houver alteração, confirma o descarte.
        if (_sujo)
        {
            bool descartar = ConfirmDialog.Perguntar(
                this,
                "Descartar as alterações?",
                "As mudanças feitas nesta tela não foram salvas e serão perdidas.",
                dica: "nada foi gravado ainda",
                acao: "Descartar");

            if (!descartar) return;
        }

        Close();
    }

    private void WipeData_Click(object sender, RoutedEventArgs e)
    {
        // Ação destrutiva: confirmação obrigatória ANTES de executar. O8.
        //
        // Reset TOTAL, por decisão do usuário: nada fica em ~/.AIB, nem .bak. O texto diz isso
        // com todas as letras, porque inclui o que antes era preservado (o cru das conversas,
        // os fatos, a auditoria) e o que o reset antigo nem tocava (skills, personagens, os
        // logins do navegador).
        bool permitido = ConfirmDialog.Perguntar(
            this,
            "Restaurar o AIB para as configurações de fábrica?",
            "SOME TUDO o que o AIB guardou: as preferências; a chave da API e as senhas de "
                + "e-mail; o histórico e a memória das conversas, inclusive o registro cru "
                + "(raw.jsonl) e os seus fatos (facts.md); os arquivos de e-mail; as skills "
                + "instaladas; os personagens criados ou editados; os logins e os sites "
                + "liberados do navegador; e os logs, inclusive a auditoria.\n\n"
                + "NÃO FICA cópia nem .bak. Nada é tocado no servidor de e-mail.\n\n"
                + "Não é possível desfazer. O AIB será encerrado e volta como na primeira vez.",
            ferramenta: "factory_reset",
            alvo: DirectoryService.DataDir,
            acao: "Apagar tudo",
            pill: "Apaga tudo",

            // Pedido do usuário (16/10/2026): a ação mais destrutiva do app pede uma palavra
            // digitada, e não só um clique.
            palavra: "RESTAURAR");

        if (!permitido) return;

        // O Edge segura o perfil e o registro de execução segura o próprio arquivo: sem
        // soltá-los antes, navegador/ e logs/ sobravam.
        (System.Windows.Application.Current as App)?.SoltarArquivos();

        CredentialService.WipeAllCredentials();
        ChatHistoryService.ClearHistory();

        var limpeza = ResetDeFabrica.Limpar();

        AvisoWindow.Informar(this, limpeza.Falhas > 0 ? AvisoWindow.Tom.Cuidado : AvisoWindow.Tom.Verde,
            "Reset concluído",
            "O AIB foi resetado e será encerrado.",
            "Inicie-o novamente para começar como na primeira vez.",
            detalhe: limpeza.Falhas > 0
                ? $"{limpeza.Falhas} arquivo(s) não puderam ser removidos (em uso?). Feche o que estiver "
                  + $"usando a pasta e apague o que restou em {DirectoryService.DataDir}."
                : "",
            botao: "Encerrar");

        // Segunda passada, colada na saída: enquanto a mensagem esteve na tela, um turno em
        // curso ou o vigia de e-mail podem ter gravado de novo. E Exit em vez de Shutdown: o
        // encerramento normal fecha a conversa, e fechar a conversa a ARQUIVA — recriava
        // chat_history.json e a pasta da sessão logo depois do reset.
        ResetDeFabrica.Limpar();
        Environment.Exit(0);
    }
}
