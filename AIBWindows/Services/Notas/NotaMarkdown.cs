using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AIB.Services;

/// <summary>Tipo de linha no subconjunto de Markdown das notas (§4.11).</summary>
public enum TipoBlocoNota
{
    Secao,
    Tarefa,
    ItemLista,
    Paragrafo
}

/// <summary>Tipo de trecho inline dentro de uma linha da nota.</summary>
public enum TipoTrechoNota
{
    Texto,
    Negrito,
    Codigo
}

/// <summary>Trecho inline (texto simples, <c>**negrito**</c> ou <c>`código`</c>).</summary>
public sealed record TrechoNota(TipoTrechoNota Tipo, string Texto);

/// <summary>
/// Linha já interpretada da nota. <see cref="Linha"/> é o índice base 0 em
/// <see cref="Nota.Texto"/> — exatamente o índice que <see cref="Notas.Marcar"/> espera.
/// </summary>
public sealed record BlocoNota(
    int Linha,
    TipoBlocoNota Tipo,
    IReadOnlyList<TrechoNota> Trechos,
    bool Feita = false);

/// <summary>
/// Interpretador pequeno do subconjunto de Markdown das notas (<c>## seção</c>,
/// <c>- [ ]</c> / <c>- [x]</c>, <c>- lista</c>, <c>**negrito**</c>, <c>`código`</c>),
/// dif de linhas alteradas para o destaque de 1,6 s e formatação de data/meta.
/// <para>
/// Fica fora da View para cada regra ser testável sem WPF e para o índice de linha da
/// caixa de tarefa nunca sair de sincronia com <see cref="Notas.Marcar"/>.
/// </para>
/// </summary>
public static class NotaMarkdown
{
    // Mesma família de marcação aceita por Notas.Marcar (CaixaTarefa em Notas.cs).
    private static readonly Regex PadraoTarefa = new(
        @"^[ \t]*(?:[-*+]|\d+\.)[ \t]+\[([ xX])\](?:[ \t]+(.*)|[ \t]*)$",
        RegexOptions.Compiled);

    private static readonly Regex PadraoLista = new(
        @"^[ \t]*[-*][ \t]+(.*)$",
        RegexOptions.Compiled);

    /// <summary>
    /// Interpreta o corpo <see cref="Nota.Texto"/> em blocos com o índice de linha (base 0)
    /// preservado mesmo quando há linhas em branco, seções e listas antes de uma tarefa.
    /// </summary>
    public static IReadOnlyList<BlocoNota> Analisar(string? texto)
    {
        if (string.IsNullOrEmpty(texto)) return Array.Empty<BlocoNota>();

        string[] linhas = Normalizar(texto).Split('\n');
        var blocos = new List<BlocoNota>(linhas.Length);

        for (int i = 0; i < linhas.Length; i++)
        {
            string l = linhas[i];
            if (string.IsNullOrWhiteSpace(l)) continue;

            var mTarefa = PadraoTarefa.Match(l);
            if (mTarefa.Success)
            {
                bool feita = mTarefa.Groups[1].Value is "x" or "X";
                string conteudo = mTarefa.Groups[2].Success ? mTarefa.Groups[2].Value : "";
                blocos.Add(new BlocoNota(i, TipoBlocoNota.Tarefa, AnalisarInline(conteudo), feita));
                continue;
            }

            var mLista = PadraoLista.Match(l);
            if (mLista.Success)
            {
                blocos.Add(new BlocoNota(i, TipoBlocoNota.ItemLista, AnalisarInline(mLista.Groups[1].Value)));
                continue;
            }

            if (l.StartsWith("## ", StringComparison.Ordinal))
            {
                blocos.Add(new BlocoNota(i, TipoBlocoNota.Secao, AnalisarInline(l[3..].Trim())));
                continue;
            }

            blocos.Add(new BlocoNota(i, TipoBlocoNota.Paragrafo, AnalisarInline(l)));
        }

        return blocos;
    }

    /// <summary>
    /// Separa <c>**negrito**</c> e <c>`código`</c> numa única varredura da esquerda para a direita.
    /// Código inline tem precedência sobre negrito interno (<c>`**literal**`</c> fica literal).
    /// </summary>
    public static IReadOnlyList<TrechoNota> AnalisarInline(string? texto)
    {
        if (string.IsNullOrEmpty(texto)) return Array.Empty<TrechoNota>();

        var resultado = new List<TrechoNota>();
        int pos = 0;
        int inicioTexto = 0;

        void Descarregar(int ate)
        {
            if (ate > inicioTexto)
                resultado.Add(new TrechoNota(TipoTrechoNota.Texto, texto[inicioTexto..ate]));
        }

        while (pos < texto.Length)
        {
            if (texto[pos] == '`')
            {
                int fim = texto.IndexOf('`', pos + 1);
                if (fim > pos + 1)
                {
                    Descarregar(pos);
                    resultado.Add(new TrechoNota(TipoTrechoNota.Codigo, texto[(pos + 1)..fim]));
                    pos = fim + 1;
                    inicioTexto = pos;
                    continue;
                }
            }
            else if (pos + 1 < texto.Length && texto[pos] == '*' && texto[pos + 1] == '*')
            {
                int fim = texto.IndexOf("**", pos + 2, StringComparison.Ordinal);
                if (fim > pos + 2)
                {
                    Descarregar(pos);
                    resultado.Add(new TrechoNota(TipoTrechoNota.Negrito, texto[(pos + 2)..fim]));
                    pos = fim + 2;
                    inicioTexto = pos;
                    continue;
                }
            }

            pos++;
        }

        Descarregar(texto.Length);
        return resultado;
    }

    /// <summary>
    /// Devolve os índices (base 0 em <paramref name="atual"/>) das linhas não vazias que foram
    /// adicionadas ou alteradas em relação a <paramref name="anterior"/>.
    /// <para>
    /// Usa LCS para que inserir uma linha no topo destaque só a linha nova, sem acender o
    /// documento inteiro como uma comparação índice-a-índice faria.
    /// </para>
    /// </summary>
    public static HashSet<int> LinhasAlteradas(string? anterior, string? atual)
    {
        var alteradas = new HashSet<int>();
        if (anterior == null || string.IsNullOrEmpty(atual)) return alteradas;

        string antNorm = Normalizar(anterior);
        string atuNorm = Normalizar(atual);
        if (antNorm == atuNorm) return alteradas;

        string[] a = antNorm.Split('\n');
        string[] b = atuNorm.Split('\n');

        // Guarda para notas muito grandes: evita tabela O(n*m) pesada.
        if (a.Length * b.Length > 250_000)
        {
            for (int j = 0; j < b.Length; j++)
            {
                if (string.IsNullOrWhiteSpace(b[j])) continue;
                if (j >= a.Length || !string.Equals(a[j], b[j], StringComparison.Ordinal))
                    alteradas.Add(j);
            }
            return alteradas;
        }

        int n = a.Length;
        int m = b.Length;
        var dp = new int[n + 1, m + 1];

        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var mantidas = new HashSet<int>();
        int ia = 0, ib = 0;
        while (ia < n && ib < m)
        {
            if (string.Equals(a[ia], b[ib], StringComparison.Ordinal))
            {
                mantidas.Add(ib);
                ia++;
                ib++;
            }
            else if (dp[ia + 1, ib] >= dp[ia, ib + 1])
            {
                ia++;
            }
            else
            {
                ib++;
            }
        }

        for (int j = 0; j < m; j++)
        {
            if (!mantidas.Contains(j) && !string.IsNullOrWhiteSpace(b[j]))
                alteradas.Add(j);
        }

        return alteradas;
    }

    /// <summary>Formata o carimbo da nota para menu e cabeçalho: "HH:mm", "ontem HH:mm" ou "dd/MM HH:mm".</summary>
    public static string FormatarHora(DateTime atualizadaUtc, DateTime agoraLocal)
    {
        var local = atualizadaUtc.Kind == DateTimeKind.Local
            ? atualizadaUtc
            : atualizadaUtc.ToLocalTime();

        var hoje = agoraLocal.Date;
        if (local.Date == hoje)
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);

        if (local.Date == hoje.AddDays(-1))
            return "ontem " + local.ToString("HH:mm", CultureInfo.InvariantCulture);

        return local.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Linha de meta no topo do corpo da <c>JanelaDaNota</c> (§4.11).</summary>
    public static string MontarMeta(Nota nota, DateTime agoraLocal)
    {
        string hora = FormatarHora(nota.AtualizadaUtc, agoraLocal);
        return string.IsNullOrWhiteSpace(nota.Fonte)
            ? $"Atualizada pela IA · {hora} · marcar aqui não altera a fonte"
            : $"Atualizada pela IA · {hora} · fonte: {nota.Fonte} · marcar aqui não altera a fonte";
    }

    private static string Normalizar(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');
}
