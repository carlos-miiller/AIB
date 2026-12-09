# Política de segurança

## Como reportar

Achou uma falha de segurança no AIB (o portão de confirmação deixa passar uma ação, um segredo
vaza para o modelo ou para o disco, conteúdo de terceiros dá ordem à IA)? **Não abra issue
pública.** Fale direto com o dono do repositório, por canal privado, com:

- o que acontece e o que deveria acontecer;
- os passos para reproduzir (versão ou commit, provedor de modelo, ferramenta envolvida);
- se envolve segredo, **não** mande o segredo: diga só o tipo e onde apareceu.

Só a versão da `main` recebe correção.

## Segredo commitado por engano

1. **Revogue o segredo na origem primeiro** (token do Bitrix, chave do OpenRouter, senha de app).
   Apagar do git não desfaz o vazamento: o valor já pode ter sido copiado.
2. Depois limpe o histórico com `git filter-repo`. `git revert` deixa o valor no histórico.
3. Teste usa valor falso. Token que parece real em teste ou documentação é tratado como vazado.

## O que o AIB guarda e onde

As regras completas estão em [Regras de Identidade/SEGURANCA.MD](Regras%20de%20Identidade/SEGURANCA.MD).
Em resumo:

- Chaves de API e senhas de e-mail ficam só no cofre DPAPI do Windows (`~/.AIB/credentials/`),
  nunca em configuração, `.env`, log ou console.
- Conversa, memória e lembretes vão para o disco cifrados (DPAPI da conta).
- E-mail é só leitura; o corpo não vai para o disco, exceto nas notas da IA.
- Toda ação que muda o computador passa por um cartão de confirmação; sem interface conectada, a
  ação é recusada.
- Resultado de ferramenta passa por `Segredos.Redigir` antes de ir ao modelo.

## No repositório

- A `main` não pode ser apagada nem receber push forçado (ruleset). Mudança entra por PR.
- Secret scanning e push protection do GitHub ficam ligados enquanto o repositório for público.
