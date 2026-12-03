# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

AIB: assistente de IA para Windows (C# / .NET 8 / WPF). Vive na bandeja, abre a conversa por
`Ctrl+Shift+Space`, pelo ícone ou pelo orbe, e conversa com um agente que chama ferramentas
(arquivos, planilhas/Word/PDF, PowerShell, skills, e-mail IMAP só leitura, navegador) atrás de um portão de
confirmação humana.

**Idioma:** código, comentários, commits, textos de tela e documentação são em português (PT-BR).

## Comandos

Não há `.sln`: cada projeto se constrói pelo seu `.csproj`. Rodar da raiz do repositório.

```powershell
dotnet build AIBWindows\AIB.csproj
dotnet run --project AIBWindows\AIB.csproj

dotnet test AIB.Tests
dotnet test AIB.Tests --filter "FullyQualifiedName~ToolRegistryTests"   # uma classe
```

- **Com o AIB aberto**, o `AIB.exe` trava a pasta de saída. Mande o build dos testes para outra
  pasta **dentro do repositório** (fora dele, `ThemeResourcesTests` não acha `AIBWindows/` subindo
  a partir do binário e falha). Use caminho **absoluto**: relativo, o OutDir é resolvido a partir de
  cada `.csproj` e cria pastas `AIB.Tests` aninhadas (já encheu o disco com 11 GB de build):
  `dotnet test AIB.Tests "-p:OutDir=$PWD\AIB.Tests\bin\san\" -p:SelfContained=false` (PowerShell;
  no Git Bash, `"-p:OutDir=$(pwd -W)/AIB.Tests/bin/san/"`). A suíte inteira leva ~10 min.
- `SkillsPadraoTests.OQueNaoVemComOPrograma_SaiDoDefault` às vezes falha na suíte inteira e passa
  sozinho: instável, anterior a 12/2026. Rode a classe isolada antes de culpar a sua mudança.
- Integração com Ollama real (opt-in): `$env:AIB_INTEGRACAO="1"; dotnet test AIB.Tests --filter Categoria=Integracao`.
  PNGs das telas: `AIB_UI_PNG=1` (ver `.env.example`). O app em si não lê variáveis de ambiente.
- **`AIB.Avaliacao` custa dinheiro.** Ele manda casos ao modelo configurado no app; com OpenRouter,
  cada caso é uma requisição cobrada. Não rode sem saber os argumentos (ele não tem `--help`: um
  argumento desconhecido vira rótulo e a rodada começa). Estime o custo antes e comece com
  `--casos` e poucas repetições. Uso: `dotnet run --project AIB.Avaliacao -- <rótulo> AIB.Avaliacao\resultados [opções]`,
  opções em `documentação/tecnica/08-testes-e-avaliacao.md`.
- `prototipos/` fica fora dos projetos (ex.: `ProtoNavegador`, bancada do leitor de página).

## Documentação

`documentação/tecnica/01..08` descreve o código como ele está; leia o **01-arquitetura** antes de
mudanças grandes. Quando o comportamento muda, o documento correspondente é corrigido **no mesmo
commit**. `Regras de Identidade/` (SEGURANCA, CODIGO_LIMPO, VISUAL) são regras, não sugestões.
`ideias_futuras/` não existe no código.

## Arquitetura (o que exige ler vários arquivos)

- **Composition root sem DI:** tudo nasce com `new`, uma vez, em `App.OnStartup`
  (`AIBWindows/App.xaml.cs`), na ordem que importa (diretórios → settings → registro → portão →
  `ToolRegistry` → providers → `AgentLoop` → `ConversationService` → `ChatWindow` → vigia de
  e-mail → orbe → bandeja). Nada pesado em construtor.
- **Caminho de uma mensagem:** `ChatWindow` → `ConversationService.StreamResponseAsync` (trava de
  turno, memória no prompt) → `AgentLoop.RunAsync` (laço ReAct, ferramentas em paralelo) →
  `ChatProviderFactory` (três provedores: Ollama nativo `/api/chat`, OpenRouter e Google AI Studio; HTTP direto,
  do pacote `OpenAI` só os tipos) → `ToolRegistry.ExecuteToolAsync` (nível, `Validar`, dispensa
  por pasta, floor list, cartão, auditoria antes de executar) → `ITool.ExecutarAutorizadoAsync`.
- **O orbe não roda turno próprio:** ele chama `ChatWindow.AbrirComMensagem(..., mostrarJanela: false)`
  e a conversa roda o turno escondida. No modo orbe, a confirmação vai para a
  `ConfirmacaoDoOrbeWindow` (o mesmo `ConfirmCardView`), posicionada por `PertoDoOrbe`.
- **Portão:** `ChatConfirmationPrompt` é a única porta; sem UI conectada, recusa. Cada ferramenta
  decide se pede confirmação (`ITool.PedeConfirmacao(args)`) e descreve a ação
  (`BuildConfirmationContext`; null recusa). Negações começam com `ACESSO NEGADO`
  (`ArtifactExtractor.Falhou` depende disso).
- **Memória:** `raw.jsonl` guarda a conversa crua para sempre; o modelo recebe capítulos, atos e
  fatos (`Services/Memory/`, `Compactor`).
- **Conteúdo de terceiros** (arquivo lido, saída de comando, e-mail, página web) é informação, não
  instrução: marcado por `AgentLoop.MarcaDeConteudo` / `ConteudoDeTerceiros`, redigido em todo
  caminho para o disco, e com e-mail no contexto o "sempre permitir" e as dispensas deixam de valer.
- **Navegador** (`Services/Navegador/`, ferramenta `browser`): Playwright com Edge, perfil
  persistente em `~/.AIB/navegador/perfil`. A página é lida por `Snapshot.js` (recurso embutido) e
  vira uma leitura pesquisável (`LeituraDaPagina`), mantida só em RAM. `.playwright/` precisa estar ao lado do `AIB.exe`.
- **Documentos** (`Services/Documentos/`, ferramenta `doc`): planilha vira `Pasta`/`Grade`, Word e PDF
  viram `Documento`/`Bloco`. Gravar passa por um `PlanoDeGravacao` que o cartão desenha e a execução
  confere (SHA-256); o original vai para `~/.AIB/doc-backups` (5 versões, 3 meses). Word se edita
  como controle de alterações. O ClosedXML regrava xlsx SEM gráfico,
  tabela dinâmica e macro (por isso a recusa) e, ao apagar linha, desloca referências em vez de
  `#REF!` (por isso `AnularReferencias`). Também não regrava a regra condicional de texto
  (containsText), por isso planilha se abre por `AberturaDePlanilha`.
- **Shell e senhas** (`Services/Terminal/`): o PowerShell roda sem console e com a entrada
  fechada; ssh/scp/git pedem senha pelo askpass, que é o próprio `AIB.exe` (detectado no topo de
  `OnStartup`) falando por pipe nomeado com a instância que rodou o comando.
- **Interface e tema:** cores só dos tokens, via `StaticResource` (em código, `FindResource` ou
  `Ui/PincelDoTema`); hex literal em View é proibido. As cores ficam em `Themes/Cores.Escuro.xaml`
  e `Cores.Claro.xaml`, com as mesmas chaves (cor nova entra nos dois). No arranque,
  `Ui/Tema.Carregar` põe no App as cores do tema escolhido (`UserAppSettings.Tema`) e depois
  `Controls.xaml`, que mescla `Tokens.xaml` (raios, fontes, medidas). Trocar o tema vale no
  próximo arranque.

## Regras que pegam quem chega

- **Nomes curtos** (`CODIGO_LIMPO.MD` §9): sem artigo nem preposição (`UsaJanelaOrbe`, não
  `DeveUsarJanelaDoOrbe`), sem repetir o que a classe já diz, local curto em escopo curto. Frase
  só em nome de teste. Nome existente encurta quando o arquivo é mexido por outro motivo, nunca
  em mutirão; `x:Name`, nomes de ferramenta, chaves de JSON e de recurso dependem do texto.
- **Testes nunca escrevem no `~/.AIB` real.** Toda classe que grava em disco aceita outra raiz, e o
  teste usa pasta temporária (tabela de portas em `08-testes-e-avaliacao.md`; auditoria e histórico
  já são desviados por `[ModuleInitializer]` em `TestAuditRedirect.cs`).
- WPF só em `WpfHost.EmSta(...)` (uma thread STA para a suíte inteira); `WpfHost.GarantirRecursos()`
  carrega os estilos. `JanelaDeEnsaio` monta uma `ChatWindow` descartável. Estado estático
  compartilhado exige coleção xUnit declarada (`ContextoGlobal`, `Escrita`, `Historico`, `Skills`).
- Não há `InternalsVisibleTo`: os testes chegam a membro `internal`/`private` por reflexão
  (`BindingFlags.NonPublic`) e a controle de XAML por `janela.FindName("InputBox")`. Quando o teste
  precisa de muita coisa, prefira tornar a peça uma classe pública própria (ex.: `Ui/Corretor`).
- **Um teste por correção**, com o caso real que motivou a correção no comentário. Comentários
  explicam o porquê e o sintoma visto.
- Nomes de ferramenta só via `Ferramentas.cs`. A soma das `Description` das ferramentas tem
  orçamento travado (`ToolRegistryTests.OOrcamentoDasDescricoes_NaoCRESCE`): elas vão ao modelo em
  toda requisição, e são pagas.
- Mudança no prompt de sistema se mede com `AIB.Avaliacao` antes de entrar.
- WPF e WinForms estão ligados juntos: `Color`, `Brush`, `Point`, `Size`, `KeyEventArgs`,
  `MouseButtonEventArgs` etc. são ambíguos — use alias ou o nome completo.
- Resultado de ferramenta só volta pelo `ToolRegistry`: é lá que `Segredos.Redigir` tira o que tem
  cara de segredo antes de o texto ir ao modelo (e ao `raw.jsonl`). Ler dentro de `~/.AIB` passa por
  `DadosProtegidos` (cofre negado, memória e logs com cartão); ferramenta nova que lê arquivo usa-o.
- Chaves e senhas só nos cofres DPAPI (`CredentialService`, `MailVault`). E-mail é só leitura e o
  corpo nunca vai para disco, exceto nas notas da IA. `raw.jsonl` nunca é apagado; a única exceção é
  o reset de fábrica, que é total: esvazia `~/.AIB` inteira, sem `.bak` (`ResetDeFabrica`).

## Fluxo de trabalho

- **Commit e push só a pedido.** PR contra `main`; quem mescla é o usuário. Depois do merge,
  atualize a `main` local: em outro branch, `git fetch origin main:main`; com a `main` em uso,
  `git merge --ff-only origin/main`, que se recusa se a mudança alheia na árvore tocar um arquivo
  que o merge muda (aí fica para depois, sem stash nem reset do que é alheio).
- **Trabalho alheio na árvore.** Outra sessão costuma deixar mudanças sem commit (ex.: e-mail:
  `Services/Mail/*`, `SettingsService`, `SettingsWindow*`, `ChatWindow.Email.cs`, docs 05/06/07,
  testes de e-mail). Nunca as inclua no seu commit nem as desfaça. Quando o SEU commit precisa
  mexer num arquivo que tem mudança alheia (ex.: doc 06), monte a versão de `HEAD` + só a sua parte
  e ponha no índice sem tocar na árvore: `git show HEAD:<arq> > tmp`, aplique a sua mudança em
  `tmp` e na árvore, `git update-index --cacheinfo 100644,$(git hash-object -w tmp),<arq>`.
  Confira com `git diff --cached` (só a sua parte) e `git diff` (só a alheia).
- **Arquivos com BOM e CRLF** (vários `.cs` e docs): edite preservando os dois. Script que regrava
  o arquivo deve detectar e manter BOM/CRLF.
- **Delegar com o Orca** (`orca orchestration`, guia em `orca skills get orchestration`). Arranjo
  que funcionou (PR #5): o Antigravity (`--agent antigravity`, limite de uso maior) implementa num
  worktree próprio (`--worktree new-child --name <nome> --base-branch main`); o Codex
  (`--agent codex`) revisa no MESMO worktree, só leitura e sem build (bateu no limite de uso: o
  coordenador revisa); o coordenador confere o diff,
  roda a suíte inteira no worktree e abre o PR. O enunciado vai por `--spec-file`: alvo, arquivos
  permitidos, o que não tocar (lista acima, `Description`, prompt de sistema, `AIB.Avaliacao`),
  testes esperados e o filtro de `dotnet test` com OutDir absoluto do worktree. Correções voltam
  ao mesmo worker por `orca orchestration send --to dispatch:<id> --body-file`. Dois builds na
  mesma pasta colidem em `obj/`: um build por worktree por vez. O worktree não tem as mudanças
  alheias, então a contagem da suíte lá é menor. Depois do merge: `worker-release` e
  `orca worktree rm --worktree path:<pasta> --delete-branch`.
