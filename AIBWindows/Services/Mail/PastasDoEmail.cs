using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AIB.Services.Mail;

/// <summary>Até onde o vigia triou UMA pasta além da caixa de entrada.</summary>
public sealed class EstadoDaPasta
{
    /// <summary>Selo de validade dos UIDs desta pasta. Vale só para ela.</summary>
    public uint UidValidity { get; set; }

    /// <summary>Maior UID real (sem o índice da pasta) já triado.</summary>
    public uint LastTriagedUid { get; set; }

    public bool ServeParaTriar(uint uidValidityAtual)
        => LastTriagedUid > 0 && UidValidity == uidValidityAtual;
}

/// <summary>O que a leitura de uma pasta extra trouxe.</summary>
/// <param name="Pasta">Nome completo no servidor.</param>
/// <param name="Mensagens">Com o UID já codificado por <see cref="PastasDoEmail.Codificar"/>.</param>
/// <param name="UidValidity">Selo de agora. Zero quando a pasta não pôde ser lida.</param>
/// <param name="UltimoUid">Maior UID REAL visto, antes de qualquer descarte por duplicata.</param>
public readonly record struct LeituraDePasta(
    string Pasta, IReadOnlyList<MensagemDeEmail> Mensagens, uint UidValidity, uint UltimoUid);

/// <summary>
/// UIDs de pastas diferentes colidem: a caixa de entrada e um rótulo têm a mensagem 40 cada um,
/// e tudo depois da leitura (veredito do modelo, arquivo da conversa) identifica a mensagem só
/// pelo UID. Em vez de trocar o tipo em dezenas de lugares, as pastas extras levam o índice
/// delas nos 8 bits altos do UID. A INBOX é o índice zero e não muda — os arquivos já gravados
/// continuam valendo.
/// </summary>
public static class PastasDoEmail
{
    private const int BitsDoUid = 24;

    /// <summary>Maior UID real que cabe: 16,7 milhões de mensagens por pasta.</summary>
    public const uint MaiorUid = (1u << BitsDoUid) - 1;

    /// <summary>UID codificado, ou zero quando o UID real não cabe.</summary>
    public static uint Codificar(int indice, uint uid)
        => indice <= 0 ? uid : uid > MaiorUid ? 0 : ((uint)indice << BitsDoUid) | uid;

    /// <summary>O UID que o servidor conhece.</summary>
    public static uint Real(uint uid) => uid & MaiorUid;

    /// <summary>
    /// O índice (1..255) de cada pasta. Sai do nome, e não da posição na lista: tirar uma pasta
    /// da configuração não pode mudar o índice das outras, ou os UIDs já gravados deixariam de
    /// bater. O sondar só age quando dois nomes caem no mesmo índice, e é determinístico
    /// (ordem alfabética).
    /// </summary>
    public static IReadOnlyDictionary<string, int> Indices(IEnumerable<string> pastas)
    {
        var saida = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usados = new HashSet<int>();

        foreach (string pasta in pastas.Where(p => !string.IsNullOrWhiteSpace(p))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            int indice = 1 + (int)(Hash(pasta) % 255);
            while (!usados.Add(indice)) indice = indice % 255 + 1;
            saida[pasta] = indice;
        }

        return saida;
    }

    // FNV-1a: o string.GetHashCode muda a cada processo.
    private static uint Hash(string texto)
    {
        uint h = 2166136261;
        foreach (byte b in Encoding.UTF8.GetBytes(texto.ToLowerInvariant()))
            h = (h ^ b) * 16777619;
        return h;
    }
}
