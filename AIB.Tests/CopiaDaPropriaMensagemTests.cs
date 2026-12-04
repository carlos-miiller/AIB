using System;
using AIB.Services.Mail;
using FluentAssertions;
using Xunit;

namespace AIB.Tests
{
    /// <summary>
    /// A cópia do que o usuário enviou, quando ela volta para a caixa de entrada, não é resposta.
    /// </summary>
    public class CopiaDaPropriaMensagemTests
    {
        private const string Conta = "carlos.henrique@cpaps.com.br";

        private static EntradaDaConversa Envio(string em) =>
            new(em, 0, Conta, "Proposta de parceria", Minha: true, Origem: "enviados", Para: "suporte@santodigital.com.br");

        private static EntradaDaConversa Copia(string em) =>
            new(em, 11880, Conta, "Proposta de parceria", "Baixa", "Cópia de mensagem enviada por você",
                Minha: false, Origem: "vigia");

        [Fact]
        public void CopiaDaMinhaMensagem_NaoTira_AConversa_DeAguardandoRetorno()
        {
            // Defeito real (16/10/2026): as duas "Proposta de parceria — Google Workspace"
            // voltaram para a INBOX como cópia, foram triadas como "Baixa" da outra parte, e a
            // conversa deixou de aguardar retorno sem que o suporte tivesse respondido. O
            // arquivo já gravado com Minha=false é lido certo por causa do endereço.
            var estado = ArquivoDeConversas.Resumir(
                new[] { Envio("2026-10-16T19:24:57.0000000Z"), Copia("2026-10-16T19:24:58.0000000Z") },
                Conta);

            estado.EsperandoVoce.Should().BeFalse("quem falou por último fui eu");
            estado.Para.Should().Be("suporte@santodigital.com.br");
        }

        [Fact]
        public void RespostaDeOutraPessoa_Continua_SendoResposta()
        {
            var resposta = new EntradaDaConversa(
                "2026-10-16T20:00:00.0000000Z", 11890, "suporte@santodigital.com.br", "Re: Proposta",
                "Media", "Retorno do suporte", Minha: false);

            var estado = ArquivoDeConversas.Resumir(
                new[] { Envio("2026-10-16T19:24:57.0000000Z"), Copia("2026-10-16T19:24:58.0000000Z"), resposta },
                Conta);

            estado.EsperandoVoce.Should().BeTrue();
            estado.Urgencia.Should().Be("Media", "o veredito vem da resposta, não da cópia");
        }

        [Fact]
        public void SemAConta_OResumo_ComportaSeComAntes()
        {
            var estado = ArquivoDeConversas.Resumir(
                new[] { Envio("2026-10-16T19:24:57.0000000Z"), Copia("2026-10-16T19:24:58.0000000Z") });

            estado.EsperandoVoce.Should().BeTrue("sem a conta não há como saber que é cópia");
        }
    }
}
