using System.Text;
using AIB.Avaliacao;

// ─────────────────────────────────────────────────────────────────────────────
// Avaliação do prompt.
//
//   dotnet run --project AIB.Avaliacao -- <rótulo> [pasta de saída]
//
// Para cada caso: monta o primeiro envio de uma conversa NOVA pelo mesmo caminho do app
// (ConversationService.MontarPrimeiroEnvio), manda ao provider configurado e confere o que
// voltou. NENHUMA ferramenta é executada — a chamada que o modelo pede é só anotada. Por isso
// "crie um arquivo" aqui não cria nada.
//
// Lê as configurações, a alma, as skills e o diário de triagem reais do usuário, e não grava
// nada em ~/.AIB: a memória da conversa e as notas (quando --notas é usado) vão para uma pasta
// temporária apagada no fim. Sem --notas, a pasta real de notas nunca é lida.
//
//   Opções:  --casos escrever,email     só esses casos
//            --repeticoes 3             cada caso N vezes. Uma amostra só é ruído: em 14/09 o
//                                       mesmo prompt passou e falhou no mesmo caso.
//            --provedor Google|OpenRouter|Ollama
//                                       troca o provedor SÓ nesta execução (credencial vem do cofre)
//            --modelo qwen3:4b          outro modelo, SÓ nesta execução
//            --pensar sim|nao|modelo    raciocínio ligado, desligado ou a critério do modelo
//            --num-ctx 16384            outra janela, SÓ nesta execução
//            --sem-recado-de-falha      casos "falha-*" sem o recado que o laço acrescenta ao
//                                       erro (AgentLoop.RecadoDeFalha): a linha de base
//            --sem-pendencias           caso "continuar" com a memória SEM a seção Pendente
//            --afeto 2                  o desvio do afeto (agora menos o de fábrica), para medir a
//                                       linha "Convivência" do prompt: 0.75, 1.5, -0.75, -1.5.
//                                       Sem a opção, o desvio é zero e a linha não entra.
//            --habitos "faz X;-manda Y" os hábitos firmes, para medir a linha "Jeitos da convivência";
//                                       "-" na frente é o que ele não gosta. Sem a opção, nenhum
//                                       (e não os que o personagem tem hoje).
//            --notas "Título A;Título B"
//                                       títulos das notas exibidos na linha "Notas salvas" do prompt
//                                       (em pasta temporária, apagada no fim). Sem a opção, nenhuma
//                                       nota entra no prompt (não lê ~/.AIB/notas).
//            --ensaio                   imprime o cabeçalho (provedor, modelo, casos × repetições,
//                                       requisições contando aquecimento, caracteres do primeiro
//                                       envio) e sai sem chamar o modelo.
//            --conversa <pasta>         casos "mem-*" sobre a memória GRAVADA dessa sessão
//                                       (ex.: %USERPROFILE%\.AIB\memory\sessions\20260915-103155-507),
//                                       lida de uma cópia temporária
//            --mostrar-memoria          com --conversa: imprime o bloco e sai, sem chamar o modelo
// Nenhuma opção grava nas configurações do usuário: tudo é trocado na cópia em memória.
// ─────────────────────────────────────────────────────────────────────────────

Console.OutputEncoding = Encoding.UTF8;
return await Avaliador.ExecutarAsync(args);
