using System;
using System.Collections.Generic;
using System.Linq;
using AIB.Services.Mail;
using MailKit;
using FluentAssertions;
using Xunit;

namespace AIB.Tests
{
    /// <summary>
    /// A releitura de uma conversa quando a resposta foi tirada da caixa de entrada por um filtro.
    /// </summary>
    public class ConversaEmRotuloTests
    {
        private static (DateTimeOffset? Quando, MensagemDeEmail Mensagem) Msg(
            uint uid, string id, string assunto, params string[] rotulos)
            => (DateTimeOffset.UtcNow,
                new MensagemDeEmail(uid, "thr", "x@y.com", "X", assunto, DateTime.UtcNow, true, false,
                                    rotulos, false, "", IdGmail: id));

        [Fact]
        public void RespostaQueSoEstaNoRotulo_ENTRA_MesmoComAMinhaEmEnviados()
        {
            // Defeito real (16/10/2026): pedi à Ellen para ver se a Santo Digital tinha
            // respondido. O mail_read leu a conversa na INBOX (vazia) e em Enviados (a minha), o
            // fallback para "Todos os e-mails" só rodava com zero mensagens, e ela disse que não
            // houve retorno — a resposta estava num rótulo, fora da caixa de entrada.
            var lidas = new List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)>
            {
                Msg(5, "100", "Proposta", "\\Sent")
            };

            var doTodos = new[]
            {
                Msg(900, "100", "Proposta", "\\Sent"),
                Msg(901, "200", "SDSD-85201 Proposta", "Santo Digital")
            };

            MailKitMailService.AcrescentarSemRepetir(lidas, doTodos, comEnviados: true);

            lidas.Select(l => l.Mensagem.Assunto).Should().Equal("Proposta", "SDSD-85201 Proposta");
        }

        [Fact]
        public void AMesmaMensagem_NaINBOXEEmTodos_ContaUmaVez()
        {
            var lidas = new List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)>
            {
                Msg(5, "300", "Contrato")
            };

            MailKitMailService.AcrescentarSemRepetir(lidas, new[] { Msg(777, "300", "Contrato") }, comEnviados: false);

            lidas.Should().HaveCount(1);
        }

        [Fact]
        public void SemEnviados_AsMinhas_FicamDeFora()
        {
            // O "Recarregar" tria, e não há o que triar no que o próprio usuário escreveu.
            var lidas = new List<(DateTimeOffset? Quando, MensagemDeEmail Mensagem)>();

            MailKitMailService.AcrescentarSemRepetir(
                lidas, new[] { Msg(1, "1", "minha", "\\Sent"), Msg(2, "2", "resposta") }, comEnviados: false);

            lidas.Select(l => l.Mensagem.Assunto).Should().Equal("resposta");
        }

        // Revisão de 04/12/2026: a lista de pastas da conta oferecia "[Gmail]/Todos os e-mails".
        // Escolhida, ela traria de volta à triagem cada conversa arquivada da janela, além de
        // repetir tudo o que já vem da INBOX. Fica de fora como Spam e Lixeira; um rótulo comum
        // continua oferecido.
        [Theory]
        [InlineData("[Gmail]/Todos os e-mails", FolderAttributes.All, false)]
        [InlineData("[Gmail]/Spam", FolderAttributes.Junk, false)]
        [InlineData("[Gmail]/Lixeira", FolderAttributes.Trash, false)]
        [InlineData("[Gmail]/E-mails enviados", FolderAttributes.Sent, false)]
        [InlineData("[Gmail]", FolderAttributes.NoSelect, false)]
        [InlineData("INBOX", FolderAttributes.None, false)]
        [InlineData("Clientes/Chamados", FolderAttributes.None, true)]
        public void ListaDePastas_NaoOfereceTodosOsEmails(string nome, FolderAttributes atributos, bool oferece)
        {
            MailKitMailService.OferecePasta(nome, atributos).Should().Be(oferece);
        }
    }
}
