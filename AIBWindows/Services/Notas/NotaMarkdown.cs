using System;
using System.Collections.Generic;
using System.Globalization;

namespace AIB.Services;

/// <summary>
/// Regras de texto da janela da nota: dif de linhas alteradas para o destaque de 1,6 s e
/// formatação de data/meta. O Markdown em si é do <c>AIB.Ui.DocumentoDaNota</c> (Markdig).
/// <para>
/// Fica fora da View para cada regra ser testável sem WPF.
/// </para>
/// </summary>
public static class NotaMarkdown
{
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
