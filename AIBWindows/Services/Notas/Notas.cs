using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Timer = System.Threading.Timer;   // WinForms entra junto com o WPF e traz homônimo.

namespace AIB.Services;

/// <summary>Cabeçalho de uma nota na listagem (sem carregar o corpo inteiro na UI).</summary>
public sealed record NotaResumo(string Id, string Titulo, string Fonte, DateTime AtualizadaUtc);

/// <summary>Nota completa lida do disco.</summary>
public sealed record Nota(string Id, string Titulo, string Fonte, string Texto, DateTime AtualizadaUtc);

/// <summary>
/// Notas em Markdown mantidas pela IA em <c>~/.AIB/notas</c> (um arquivo <c>.md</c> por nota).
/// <para>
/// Formato do arquivo (UTF-8 sem BOM, fim de linha <c>\n</c>):
/// <code>
/// ---
/// titulo: Tarefas de hoje
/// fonte: e-mail de João
/// ---
///
/// - [ ] Ligar para o fornecedor
/// </code>
/// A linha <c>fonte:</c> só entra quando preenchida. Arquivos <c>.md</c> criados fora do AIB, sem
/// cabeçalho, também são lidos: o primeiro título <c># …</c> (ou o nome do arquivo) vira o título.
/// </para>
/// <para>
/// <b>Segredos:</b> conteúdo vindo de e-mail pode ir para a nota (exceção declarada em
/// <c>SEGURANCA.MD</c>, 03/12/2026), mas título, fonte e corpo passam por
/// <see cref="Segredos.Redigir(string?)"/> antes de tocar o disco.
/// </para>
/// <para>
/// <b>Concorrência:</b> um gravador por nota (trava estática por caminho normalizado, dividida
/// entre todas as instâncias sobre a mesma pasta). <see cref="Editar"/> e <see cref="Marcar"/>
/// releem o arquivo DENTRO da trava e gravam atomicamente (<c>.tmp</c> + replace), para um check
/// do usuário nunca se perder no meio de uma edição da IA.
/// </para>
/// <para>
/// <b>Vigia da pasta:</b> <see cref="FileSystemWatcher"/> nasce só quando há ouvinte em
/// <see cref="Mudou"/> — assim instanciar a ferramenta no <see cref="ToolRegistry"/> não toca
/// <c>~/.AIB</c> nem vaza alças nos testes. Rajadas são agrupadas em ~150 ms.
/// </para>
/// </summary>
public sealed class Notas : IDisposable
{
    /// <summary>Janela de agrupamento de eventos da pasta antes de disparar <see cref="Mudou"/>.</summary>
    public const int AtrasoRajadaMs = 150;

    /// <summary>Tamanho máximo do slug usado como nome do arquivo (sem extensão).</summary>
    public const int TetoSlug = 80;

    private static readonly UTF8Encoding SemBom = new(encoderShouldEmitUTF8Identifier: false);

    // Estáticas por caminho normalizado: a ferramenta (ToolRegistry) e a tela (fase 2) podem ter
    // instâncias próprias sobre a mesma pasta e precisam serializar escritas no mesmo arquivo.
    // Ordem fixa de travas: TravaPasta -> TravaNota (nunca o inverso), evitando deadlock.
    private static readonly ConcurrentDictionary<string, object> TravasPasta = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> TravasNota = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReservadosWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };

    // Casa "- [ ] ...", "* [x] ...", "1. [X] ..." preservando indentação e texto da linha.
    private static readonly Regex CaixaTarefa = new(
        @"^([ \t]*(?:[-*+]|\d+\.)[ \t]+\[)([ xX])(\](?:[ \t]|$).*)$",
        RegexOptions.Compiled);

    /// <summary>
    /// Se <paramref name="linha"/> tem a caixa que <see cref="Marcar"/> sabe trocar. A janela da
    /// nota só deixa clicável a caixa dessa linha.
    /// </summary>
    public static bool TemCaixa(string? linha) => linha != null && CaixaTarefa.IsMatch(linha);

    private readonly string _raiz;
    private readonly object _vigiaLock = new();
    private event Action? _mudou;
    private FileSystemWatcher? _vigia;
    private Timer? _rajada;
    private bool _descartado;

    /// <param name="raiz">Pasta alternativa. Nulo usa <see cref="DirectoryService.NotasDir"/>; testes passam temporária.</param>
    public Notas(string? raiz = null) =>
        _raiz = Path.GetFullPath(string.IsNullOrWhiteSpace(raiz) ? DirectoryService.NotasDir : raiz!)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public string Raiz => _raiz;

    /// <summary>
    /// Disparado quando arquivos <c>.md</c> na pasta são criados, alterados, renomeados ou apagados
    /// (inclusive fora do AIB). Rajadas são agrupadas em ~<see cref="AtrasoRajadaMs"/> ms.
    /// </summary>
    public event Action? Mudou
    {
        add
        {
            lock (_vigiaLock)
            {
                _mudou += value;
                if (!_descartado) GarantirVigia();
            }
        }
        remove
        {
            lock (_vigiaLock)
            {
                _mudou -= value;
                if (_mudou == null) PararVigia();
            }
        }
    }

    /// <summary>Lista as notas existentes na pasta, da mais recente para a mais antiga.</summary>
    public IReadOnlyList<NotaResumo> Listar()
    {
        if (!Directory.Exists(_raiz)) return Array.Empty<NotaResumo>();

        var lista = new List<NotaResumo>();
        string[] arquivos;
        try { arquivos = Directory.GetFiles(_raiz, "*.md", SearchOption.TopDirectoryOnly); }
        catch (IOException) { return Array.Empty<NotaResumo>(); }

        foreach (string arquivo in arquivos)
        {
            if (LerResumoArquivo(arquivo) is { } resumo)
                lista.Add(resumo);
        }

        return lista
            .OrderByDescending(n => n.AtualizadaUtc)
            .ThenBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Lê uma nota pelo <paramref name="id"/>, ou <c>null</c> se não existir ou o id for inválido.</summary>
    public Nota? Ler(string id)
    {
        string? caminho = CaminhoDe(id);
        if (caminho == null) return null;

        lock (TravaDe(caminho))
        {
            if (!File.Exists(caminho)) return null;
            try
            {
                string bruto = File.ReadAllText(caminho, SemBom);
                string idReal = Path.GetFileNameWithoutExtension(caminho);
                var (titulo, fonte, texto) = Interpretar(bruto, idReal);
                return new Nota(idReal, titulo, fonte, texto, File.GetLastWriteTimeUtc(caminho));
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Procura uma nota pelo título (sem diferenciar caixa, acentos ou espaços extras).</summary>
    public NotaResumo? AcharPorTitulo(string? titulo)
    {
        string chave = ChaveTitulo(titulo ?? "");
        if (chave.Length == 0 || !Directory.Exists(_raiz)) return null;

        foreach (var resumo in Listar())
        {
            if (ChaveTitulo(resumo.Titulo) == chave)
                return resumo;
        }
        return null;
    }

    /// <summary>
    /// Cria uma nota ou substitui a que já tem o mesmo título (sem caixa, acentos ou espaços extras).
    /// Título, fonte e corpo passam por <see cref="Segredos.Redigir(string?)"/> antes de gravar.
    /// </summary>
    public Nota Gravar(string titulo, string texto, string? fonte = null) =>
        Gravar(titulo, texto, fonte, out _);

    /// <summary>
    /// Igual a <see cref="Gravar(string, string, string?)"/>, informando em
    /// <paramref name="substituiu"/> se sobrescreveu uma nota existente de mesmo título.
    /// </summary>
    public Nota Gravar(string titulo, string texto, string? fonte, out bool substituiu)
    {
        string tituloLimpo = LimparLinha(Segredos.Redigir(titulo));
        if (tituloLimpo.Length == 0)
            throw new ArgumentException("O título da nota não pode ser vazio.", nameof(titulo));

        string fonteLimpa = LimparLinha(Segredos.Redigir(fonte));
        string textoLimpo = Segredos.Redigir(NormalizarQuebras(texto ?? ""));
        string chave = ChaveTitulo(tituloLimpo);

        lock (TravaPasta(_raiz))
        {
            Directory.CreateDirectory(_raiz);

            string? caminhoExistente = AcharCaminhoPorChave(chave);
            substituiu = caminhoExistente != null;

            string caminho = caminhoExistente ?? ProximoCaminhoDisponivel(Slug(tituloLimpo));
            string id = Path.GetFileNameWithoutExtension(caminho);

            lock (TravaDe(caminho))
            {
                GravarAtomico(caminho, Formatar(tituloLimpo, fonteLimpa, textoLimpo));
                return new Nota(id, tituloLimpo, fonteLimpa, textoLimpo, File.GetLastWriteTimeUtc(caminho));
            }
        }
    }

    /// <summary>
    /// Troca EXATA de um trecho único no corpo da nota. Relê o arquivo dentro do lock antes de
    /// aplicar a troca; falha sem gravar se o trecho não existir ou aparecer mais de uma vez.
    /// </summary>
    public (Nota? Nota, string? Erro) Editar(string id, string antigo, string novo)
    {
        string? caminho = CaminhoDe(id);
        if (caminho == null)
            return (null, $"ERRO: id de nota inválido: '{id}'.");

        if (string.IsNullOrEmpty(antigo))
            return (null, "ERRO: o trecho a substituir ('old') não pode ser vazio.");

        string antigoNorm = NormalizarQuebras(antigo);
        string novoNorm = Segredos.Redigir(NormalizarQuebras(novo ?? ""));

        lock (TravaDe(caminho))
        {
            if (!File.Exists(caminho))
                return (null, $"ERRO: nota '{id}' não encontrada.");

            string idReal = Path.GetFileNameWithoutExtension(caminho);
            string bruto = File.ReadAllText(caminho, SemBom);
            var (titulo, fonte, texto) = Interpretar(bruto, idReal);

            int primeiro = texto.IndexOf(antigoNorm, StringComparison.Ordinal);
            if (primeiro < 0)
                return (null, $"ERRO: trecho não encontrado na nota '{titulo}'. Leia a nota antes de editar.");

            int segundo = texto.IndexOf(antigoNorm, primeiro + 1, StringComparison.Ordinal);
            if (segundo >= 0)
                return (null, $"ERRO: o trecho aparece mais de uma vez na nota '{titulo}'. Inclua mais contexto para identificar uma única ocorrência.");

            string atualizado = Segredos.Redigir(
                texto[..primeiro] + novoNorm + texto[(primeiro + antigoNorm.Length)..]);

            GravarAtomico(caminho, Formatar(titulo, fonte, atualizado));
            return (new Nota(idReal, titulo, fonte, atualizado, File.GetLastWriteTimeUtc(caminho)), null);
        }
    }

    /// <summary>
    /// Marca ou desmarca uma caixa de tarefa (<c>- [ ]</c> / <c>- [x]</c>) na linha
    /// <paramref name="linha"/> (índice base 0 em <see cref="Nota.Texto"/>).
    /// Relê o arquivo dentro do lock antes de trocar, para não perder edições concorrentes.
    /// </summary>
    public (Nota? Nota, string? Erro) Marcar(string id, int linha, bool feita)
    {
        string? caminho = CaminhoDe(id);
        if (caminho == null)
            return (null, $"ERRO: id de nota inválido: '{id}'.");

        lock (TravaDe(caminho))
        {
            if (!File.Exists(caminho))
                return (null, $"ERRO: nota '{id}' não encontrada.");

            string idReal = Path.GetFileNameWithoutExtension(caminho);
            string bruto = File.ReadAllText(caminho, SemBom);
            var (titulo, fonte, texto) = Interpretar(bruto, idReal);

            string[] linhas = texto.Split('\n');
            if (linha < 0 || linha >= linhas.Length)
                return (null, $"ERRO: linha {linha} fora do corpo da nota '{titulo}' ({linhas.Length} linha(s)).");

            var m = CaixaTarefa.Match(linhas[linha]);
            if (!m.Success)
                return (null, $"ERRO: a linha {linha} da nota '{titulo}' não tem caixa de tarefa (- [ ] / - [x]).");

            linhas[linha] = m.Groups[1].Value + (feita ? "x" : " ") + m.Groups[3].Value;
            string atualizado = string.Join('\n', linhas);

            GravarAtomico(caminho, Formatar(titulo, fonte, atualizado));
            return (new Nota(idReal, titulo, fonte, atualizado, File.GetLastWriteTimeUtc(caminho)), null);
        }
    }

    /// <summary>Apaga a nota pelo <paramref name="id"/>. Devolve <c>false</c> se não existir ou o id for inválido.</summary>
    public bool Apagar(string id)
    {
        string? caminho = CaminhoDe(id);
        if (caminho == null) return false;

        lock (TravaDe(caminho))
        {
            if (!File.Exists(caminho)) return false;
            File.Delete(caminho);
            return true;
        }
    }

    /// <summary>
    /// Normaliza um título para comparação: sem caixa, sem acentos e sem espaços extras.
    /// "Tarefas de hoje" e "  TAREFAS   de  HOJE " dão a mesma chave.
    /// </summary>
    public static string ChaveTitulo(string titulo)
    {
        if (string.IsNullOrWhiteSpace(titulo)) return "";

        string decomposto = titulo.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposto.Length);
        foreach (char c in decomposto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }

        string semAcento = sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        return Regex.Replace(semAcento, @"\s+", " ").Trim();
    }

    /// <summary>
    /// Gera um id estável e seguro como nome de arquivo: somente letras ASCII minúsculas, dígitos
    /// e hífens; nunca contém <c>..</c>, separador de caminho nem nome reservado do Windows.
    /// </summary>
    public static string Slug(string titulo)
    {
        string chave = ChaveTitulo(titulo);
        var sb = new StringBuilder(chave.Length);
        bool hifenAnterior = false;

        foreach (char c in chave)
        {
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
                hifenAnterior = false;
            }
            else if (!hifenAnterior && sb.Length > 0)
            {
                sb.Append('-');
                hifenAnterior = true;
            }
        }

        string slug = sb.ToString().Trim('-');
        if (slug.Length > TetoSlug) slug = slug[..TetoSlug].TrimEnd('-');
        if (slug.Length == 0) return "nota";
        if (ReservadosWindows.Contains(slug)) return "nota-" + slug;
        return slug;
    }

    public void Dispose()
    {
        lock (_vigiaLock)
        {
            if (_descartado) return;
            _descartado = true;
            _mudou = null;
            PararVigia();
        }
    }

    // ── Interno ──────────────────────────────────────────────────────────

    private static object TravaPasta(string raiz) => TravasPasta.GetOrAdd(raiz, _ => new object());
    private static object TravaDe(string caminho) => TravasNota.GetOrAdd(caminho, _ => new object());

    /// <summary>Arquivo .md da nota (exista ou não); nulo se o id não cabe na pasta.</summary>
    public string? Caminho(string? id) => CaminhoDe(id);

    private string? CaminhoDe(string? id)
    {
        string limpo = (id ?? "").Trim();
        if (limpo.Length == 0) return null;

        if (limpo.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            limpo = limpo[..^3];

        if (limpo.Length == 0
            || limpo.Contains("..", StringComparison.Ordinal)
            || limpo.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || limpo.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        try
        {
            string caminho = Path.GetFullPath(Path.Combine(_raiz, limpo + ".md"));
            if (!caminho.StartsWith(_raiz + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            return caminho;
        }
        catch
        {
            return null;
        }
    }

    private string? AcharCaminhoPorChave(string chave)
    {
        if (!Directory.Exists(_raiz)) return null;

        foreach (string arquivo in Directory.GetFiles(_raiz, "*.md", SearchOption.TopDirectoryOnly))
        {
            if (LerResumoArquivo(arquivo) is { } resumo && ChaveTitulo(resumo.Titulo) == chave)
                return arquivo;
        }
        return null;
    }

    private string ProximoCaminhoDisponivel(string baseId)
    {
        string candidato = Path.Combine(_raiz, baseId + ".md");
        if (!File.Exists(candidato)) return candidato;

        for (int n = 2; ; n++)
        {
            candidato = Path.Combine(_raiz, $"{baseId}-{n}.md");
            if (!File.Exists(candidato)) return candidato;
        }
    }

    private NotaResumo? LerResumoArquivo(string arquivo)
    {
        lock (TravaDe(arquivo))
        {
            if (!File.Exists(arquivo)) return null;
            try
            {
                string bruto = File.ReadAllText(arquivo, SemBom);
                string id = Path.GetFileNameWithoutExtension(arquivo);
                var (titulo, fonte, _) = Interpretar(bruto, id);
                return new NotaResumo(id, titulo, fonte, File.GetLastWriteTimeUtc(arquivo));
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    private static string Formatar(string titulo, string fonte, string texto)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("titulo: ").Append(titulo).Append('\n');
        if (fonte.Length > 0) sb.Append("fonte: ").Append(fonte).Append('\n');
        sb.Append("---\n");
        if (texto.Length > 0) sb.Append('\n').Append(texto);
        return sb.ToString();
    }

    private static (string Titulo, string Fonte, string Texto) Interpretar(string bruto, string idPadrao)
    {
        string norm = NormalizarQuebras(bruto ?? "");

        if (norm.StartsWith("---\n", StringComparison.Ordinal))
        {
            int fim = AcharFimCabecalho(norm);
            if (fim > 0)
            {
                string cabecalho = norm[4..fim];
                string titulo = "";
                string fonte = "";

                foreach (string linha in cabecalho.Split('\n'))
                {
                    if (linha.StartsWith("titulo:", StringComparison.OrdinalIgnoreCase))
                        titulo = linha[7..].Trim();
                    else if (linha.StartsWith("fonte:", StringComparison.OrdinalIgnoreCase))
                        fonte = linha[6..].Trim();
                }

                // Pula "\n---" (4) e a quebra de linha imediatamente depois, mais a linha em branco
                // separadora gravada por Formatar.
                int pos = fim + 4;
                if (pos < norm.Length && norm[pos] == '\n') pos++;
                if (pos < norm.Length && norm[pos] == '\n') pos++;

                string corpo = pos < norm.Length ? norm[pos..] : "";
                return (titulo.Length > 0 ? titulo : idPadrao, fonte, corpo);
            }
        }

        // Arquivo criado fora do AIB, sem cabeçalho: pega o primeiro "# Título" se houver.
        string tituloExterno = idPadrao;
        foreach (string linha in norm.Split('\n'))
        {
            string aparada = linha.Trim();
            if (aparada.Length == 0) continue;
            if (aparada.StartsWith("# ", StringComparison.Ordinal))
            {
                string h = aparada[2..].Trim();
                if (h.Length > 0) tituloExterno = h;
            }
            break;
        }

        return (tituloExterno, "", norm);
    }

    private static int AcharFimCabecalho(string norm)
    {
        int busca = 3; // aponta para o '\n' de "---\n"
        while (true)
        {
            int idx = norm.IndexOf("\n---", busca, StringComparison.Ordinal);
            if (idx < 0) return -1;

            int depois = idx + 4;
            if (depois == norm.Length || norm[depois] == '\n')
                return idx;

            busca = depois;
        }
    }

    private static string NormalizarQuebras(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string LimparLinha(string? s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();

    private static void GravarAtomico(string caminho, string conteudo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(caminho)!);
        string tmp = caminho + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, conteudo, SemBom);
            File.Move(tmp, caminho, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ── FileSystemWatcher ────────────────────────────────────────────────

    private void GarantirVigia()
    {
        if (_vigia != null) return;

        Directory.CreateDirectory(_raiz);
        _rajada = new Timer(DispararMudou, null, Timeout.Infinite, Timeout.Infinite);

        var vigia = new FileSystemWatcher(_raiz)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };

        vigia.Created += AoAlterarArquivo;
        vigia.Changed += AoAlterarArquivo;
        vigia.Deleted += AoAlterarArquivo;
        vigia.Renamed += AoRenomearArquivo;
        vigia.Error += (_, _) => AgendarMudou();
        vigia.EnableRaisingEvents = true;

        _vigia = vigia;
    }

    private void PararVigia()
    {
        if (_vigia != null)
        {
            _vigia.EnableRaisingEvents = false;
            _vigia.Created -= AoAlterarArquivo;
            _vigia.Changed -= AoAlterarArquivo;
            _vigia.Deleted -= AoAlterarArquivo;
            _vigia.Renamed -= AoRenomearArquivo;
            _vigia.Dispose();
            _vigia = null;
        }

        if (_rajada != null)
        {
            _rajada.Dispose();
            _rajada = null;
        }
    }

    private static bool EhNota(string? caminho) =>
        !string.IsNullOrEmpty(caminho)
        && caminho.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    private void AoAlterarArquivo(object sender, FileSystemEventArgs e)
    {
        if (EhNota(e.FullPath)) AgendarMudou();
    }

    private void AoRenomearArquivo(object sender, RenamedEventArgs e)
    {
        if (EhNota(e.FullPath) || EhNota(e.OldFullPath)) AgendarMudou();
    }

    private void AgendarMudou()
    {
        lock (_vigiaLock)
        {
            if (_descartado || _rajada == null) return;
            _rajada.Change(AtrasoRajadaMs, Timeout.Infinite);
        }
    }

    private void DispararMudou(object? _)
    {
        Action? ouvintes;
        lock (_vigiaLock)
        {
            if (_descartado) return;
            ouvintes = _mudou;
        }

        try { ouvintes?.Invoke(); }
        catch (Exception ex) { Console.WriteLine($"[NOTAS] Falha ao notificar mudança na pasta: {ex.Message}"); }
    }
}
