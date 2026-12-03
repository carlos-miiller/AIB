using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using OpenAI.Chat;

namespace AIB.Services.Tools;

/// <summary>
/// Notas da IA em Markdown (<c>~/.AIB/notas</c>): listas de tarefas (<c>- [ ]</c> / <c>- [x]</c>),
/// resumos e levantamentos que não devem se perder no histórico da conversa.
/// <para>
/// Decisão do usuário (03/12/2026): sem cartão de confirmação — mesmo com e-mail no contexto
/// (<see cref="RequiresConfirmation"/> e <see cref="SoComFalaDoUsuario"/> falsos). As notas são
/// voláteis e o conteúdo lido de volta chega ao modelo marcado como conteúdo de terceiros
/// (<c>AgentLoop.TrazemConteudo</c>), porque pode carregar texto vindo de e-mail ou página.
/// </para>
/// </summary>
public sealed class NotaTool : ITool
{
    private readonly Notas _notas;
    private readonly Func<string?>? _notaNoTopo;

    /// <param name="notas">Pasta de notas. Os ensaios passam uma com raiz temporária.</param>
    /// <param name="notaNoTopo">
    /// Devolve o id da janela de nota de cima (a última ativada entre as visíveis no orbe),
    /// usada em <c>read</c> e <c>edit</c> quando não chegam <c>id</c> nem <c>title</c>.
    /// </param>
    public NotaTool(Notas? notas = null, Func<string?>? notaNoTopo = null)
    {
        _notas = notas ?? new Notas();
        _notaNoTopo = notaNoTopo;
    }

    public string Name => Ferramentas.Nota;

    public string Description =>
        "Notas em Markdown para listas, resumos e acompanhamentos (ex.: tarefas com - [ ] / - [x]). "
        + "list lista; read lê (id/title); write cria ou substitui pelo title; edit troca trecho "
        + "exato (old/new); delete apaga.";

    public int RequiredLevel => 1;

    // Decisão do usuário (03/12/2026): notas são voláteis e não pedem cartão nem com e-mail no contexto.
    public bool RequiresConfirmation => false;
    public bool SoComFalaDoUsuario => false;

    public ChatTool ChatToolDefinition => ChatTool.CreateFunctionTool(
        functionName: Name,
        functionDescription: Description,
        functionParameters: BinaryData.FromString("""
        {
            "type": "object",
            "properties": {
                "action": { "type": "string", "enum": ["list", "read", "write", "edit", "delete"] },
                "id": { "type": "string", "description": "Id da nota (retornado por list/write). Em read, edit e delete aceita id ou title." },
                "title": { "type": "string", "description": "Título da nota. Em write, título já existente substitui a nota." },
                "text": { "type": "string", "description": "Para write: conteúdo em Markdown." },
                "source": { "type": "string", "description": "Para write (opcional): origem (ex.: e-mail, Bitrix, conversa)." },
                "old": { "type": "string", "description": "Para edit: trecho exato a substituir (precisa ser único na nota)." },
                "new": { "type": "string", "description": "Para edit: novo texto no lugar de old." }
            },
            "required": ["action"]
        }
        """)
    );

    private sealed record Args(
        string Acao, string Id, string Titulo, string Texto, bool TemTexto,
        string Fonte, string Antigo, string Novo, bool TemNovo);

    private static Args LerArgs(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object)
                return new Args("", "", "", "", false, "", "", "", false);

            string Aparado(string nome) =>
                r.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.String
                    ? (v.GetString() ?? "").Trim()
                    : "";

            (string Valor, bool Existe) Cru(string nome) =>
                r.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.String
                    ? (v.GetString() ?? "", true)
                    : ("", false);

            var (texto, temTexto) = Cru("text");
            var (antigo, _) = Cru("old");
            var (novo, temNovo) = Cru("new");

            return new Args(
                Aparado("action").ToLowerInvariant(),
                Aparado("id"),
                Aparado("title"),
                texto,
                temTexto,
                Aparado("source"),
                antigo,
                novo,
                temNovo);
        }
        catch (JsonException)
        {
            return new Args("", "", "", "", false, "", "", "", false);
        }
    }

    public string? Validar(string argumentsJson)
    {
        var a = LerArgs(argumentsJson);

        return a.Acao switch
        {
            "list" => null,
            "read" => a.Id.Length == 0 && a.Titulo.Length == 0 && IdDoTopo() == null
                ? "ERRO: nenhuma nota aberta na tela — informe 'title' ou 'id'."
                : null,
            "write" => a.Titulo.Length == 0
                ? "ERRO: write precisa de 'title'."
                : !a.TemTexto || string.IsNullOrWhiteSpace(a.Texto)
                    ? "ERRO: write precisa de 'text'."
                    : null,
            "edit" => a.Id.Length == 0 && a.Titulo.Length == 0 && IdDoTopo() == null
                ? "ERRO: nenhuma nota aberta na tela — informe 'title' ou 'id'."
                : a.Antigo.Length == 0
                    ? "ERRO: edit precisa de 'old' (trecho exato a substituir)."
                    : !a.TemNovo
                        ? "ERRO: edit precisa de 'new' (pode ser vazio para remover o trecho)."
                        : null,
            "delete" => a.Id.Length == 0 && a.Titulo.Length == 0
                ? "ERRO: delete precisa de 'id' ou 'title'."
                : null,
            _ => "ERRO: 'action' é list, read, write, edit ou delete."
        };
    }

    public Task<string> ExecuteAsync(string argumentsJson, int userLevel = 1)
    {
        if (Validar(argumentsJson) is string erro)
            return Task.FromResult(erro);

        var a = LerArgs(argumentsJson);

        try
        {
            return Task.FromResult(a.Acao switch
            {
                "list" => Listar(),
                "read" => Ler(a),
                "write" => Gravar(a),
                "edit" => Editar(a),
                "delete" => Apagar(a),
                _ => "ERRO: 'action' é list, read, write, edit ou delete."
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult($"ERRO ao operar notas: {ex.Message}");
        }
    }

    private string Listar()
    {
        var todas = _notas.Listar();
        if (todas.Count == 0) return "Nenhuma nota salva.";

        var sb = new StringBuilder($"{todas.Count} nota(s):");
        foreach (var n in todas)
        {
            sb.Append($"\n- {n.Id} | {n.Titulo}");
            if (n.Fonte.Length > 0) sb.Append($" | fonte: {n.Fonte}");
            sb.Append($" | {n.AtualizadaUtc.ToLocalTime():dd/MM/yyyy HH:mm}");
        }
        return sb.ToString();
    }

    private string Ler(Args a)
    {
        var nota = ResolverNota(a, permiteTopo: true);
        if (nota == null)
            return "ERRO: nota não encontrada. Veja as disponíveis com action='list'.";

        var sb = new StringBuilder();
        sb.Append("# ").Append(nota.Titulo).Append('\n');
        sb.Append("id: ").Append(nota.Id).Append('\n');
        if (nota.Fonte.Length > 0) sb.Append("fonte: ").Append(nota.Fonte).Append('\n');
        sb.Append("atualizada: ").Append(nota.AtualizadaUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm")).Append("\n\n");
        sb.Append(nota.Texto);
        return sb.ToString();
    }

    private string Gravar(Args a)
    {
        var nota = _notas.Gravar(a.Titulo, a.Texto, a.Fonte, out bool substituiu);
        return substituiu
            ? $"Nota atualizada (id '{nota.Id}'): {nota.Titulo}."
            : $"Nota criada (id '{nota.Id}'): {nota.Titulo}.";
    }

    private string Editar(Args a)
    {
        string? id = ResolverId(a, permiteTopo: true);
        if (id == null)
            return "ERRO: nota não encontrada. Veja as disponíveis com action='list'.";

        var (nota, erro) = _notas.Editar(id, a.Antigo, a.Novo);
        return erro ?? $"Nota editada (id '{nota!.Id}'): {nota.Titulo}.";
    }

    private string Apagar(Args a)
    {
        string? id = ResolverId(a, permiteTopo: false);
        if (id == null || !_notas.Apagar(id))
            return "ERRO: nota não encontrada. Veja as disponíveis com action='list'.";

        return $"Nota apagada (id '{id}').";
    }

    private Nota? ResolverNota(Args a, bool permiteTopo)
    {
        if (a.Id.Length > 0)
        {
            if (_notas.Ler(a.Id) is { } porId) return porId;
            if (a.Titulo.Length == 0 && _notas.AcharPorTitulo(a.Id) is { } porTituloNoId)
                return _notas.Ler(porTituloNoId.Id);
        }

        if (a.Titulo.Length > 0 && _notas.AcharPorTitulo(a.Titulo) is { } porTitulo)
            return _notas.Ler(porTitulo.Id);

        if (permiteTopo && a.Id.Length == 0 && a.Titulo.Length == 0 && IdDoTopo() is { } topo)
            return _notas.Ler(topo);

        return null;
    }

    private string? ResolverId(Args a, bool permiteTopo) => ResolverNota(a, permiteTopo)?.Id;

    private string? IdDoTopo()
    {
        try
        {
            string? id = _notaNoTopo?.Invoke();
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        }
        catch
        {
            return null;
        }
    }
}
