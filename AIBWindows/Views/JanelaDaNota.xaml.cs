using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AIB.Services;
using AIB.Ui;

// WinForms entra junto com o WPF em net8.0-windows e traz homônimos.
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace AIB.Views;

/// <summary>
/// Janela flutuante de uma nota em Markdown (§4.11). Uma instância por nota aberta; pertence ao
/// grupo do orbe (A18) e permite marcar/desmarcar caixas de tarefa sem editar o texto.
/// </summary>
public partial class JanelaDaNota : Window
{
    private static readonly TimeSpan DuracaoDestaque = TimeSpan.FromSeconds(1.6);

    private readonly Notas _notas;
    private readonly List<SolidColorBrush> _destaquesAtivos = new();
    private string? _textoAtual;
    private DateTime _atualizadaUtc;

    /// <summary>Identificador da nota exibida por esta janela.</summary>
    public string NotaId { get; }

    /// <summary>Se foi fechada pelo botão X (ou pelo usuário), e não escondida com a barra.</summary>
    public bool FechadaPeloUsuario { get; private set; }

    /// <summary>Disparado quando o usuário pressiona Esc nesta janela (delegado ao grupo do orbe).</summary>
    public event Func<bool>? EscapePedida;

    /// <summary>Linhas acesas no último recarregamento (para diagnóstico e testes).</summary>
    public IReadOnlyCollection<int> UltimasLinhasDestacadas { get; private set; } = Array.Empty<int>();

    /// <summary>
    /// O que o botão de pasta faz com o caminho do .md. Trocável para o teste não abrir o
    /// Explorer de verdade.
    /// </summary>
    public Action<string> MostrarNaPasta { get; set; } = LinksDeArquivo.Mostrar;

    public JanelaDaNota(Notas notas, Nota nota)
    {
        _notas = notas ?? throw new ArgumentNullException(nameof(notas));
        if (nota == null) throw new ArgumentNullException(nameof(nota));

        NotaId = nota.Id;
        InitializeComponent();

        PreviewKeyDown += AoTeclar;
        Atualizar(nota, destacarMudancas: false);
    }

    /// <summary>
    /// Recarrega título, meta e Markdown. Quando <paramref name="destacarMudancas"/> é verdadeiro,
    /// acende de lilás por 1,6 s as linhas novas ou alteradas em relação ao que estava na tela.
    /// </summary>
    public void Atualizar(Nota nota, bool destacarMudancas = true)
    {
        var alteradas = destacarMudancas
            ? NotaMarkdown.LinhasAlteradas(_textoAtual, nota.Texto)
            : new HashSet<int>();

        _textoAtual = nota.Texto;
        _atualizadaUtc = nota.AtualizadaUtc;
        UltimasLinhasDestacadas = alteradas;

        Title = nota.Titulo;
        TituloTexto.Text = nota.Titulo;
        MetaTexto.Text = NotaMarkdown.MontarMeta(nota, DateTime.Now);

        RenderizarCorpo(nota.Texto, alteradas);
    }

    /// <summary>Se o arquivo mudou em relação ao que esta janela já está mostrando.</summary>
    public bool PrecisaRecarregar(Nota nota) =>
        !string.Equals(_textoAtual, nota.Texto, StringComparison.Ordinal)
        || nota.AtualizadaUtc != _atualizadaUtc
        || !string.Equals(TituloTexto.Text, nota.Titulo, StringComparison.Ordinal);

    /// <summary>Marca ou desmarca uma tarefa na nota em disco e atualiza a tela sem destaque.</summary>
    public void AlternarTarefa(int linha, bool feita)
    {
        var (atualizada, erro) = _notas.Marcar(NotaId, linha, feita);
        if (erro != null || atualizada == null)
        {
            // A caixa já mudou na tela com o clique; sem gravar, ela volta ao que o disco diz.
            Console.WriteLine($"[NOTAS] {erro}");
            RenderizarCorpo(_textoAtual ?? "", new HashSet<int>());
            return;
        }

        // Atualiza _textoAtual já aqui: quando o FileSystemWatcher disparar 150 ms depois,
        // LinhasAlteradas verá texto igual e não acenderá lilás para o próprio clique do usuário.
        Atualizar(atualizada, destacarMudancas: false);
    }

    /// <summary>As caixas de tarefa do documento na tela, na ordem do texto (Tag = linha).</summary>
    public IReadOnlyList<CheckBox> CaixasDeTarefa { get; private set; } = Array.Empty<CheckBox>();

    private void RenderizarCorpo(string texto, HashSet<int> destacar)
    {
        PararDestaques();

        var doc = DocumentoDaNota.Montar(texto, this, destacar, AlternarTarefa);
        CorpoMd.Document = doc.Documento;
        CaixasDeTarefa = doc.Caixas;

        foreach (var elemento in doc.Destacados)
            elemento.Background = Acender();
    }

    /// <summary>Pincel lilás que apaga em 1,6 s (§4.11): a linha que a IA mudou acende e some.</summary>
    private SolidColorBrush Acender()
    {
        var corInicio = ((SolidColorBrush)FindResource("NotaDestaqueBrush")).Color;
        var corFim = Color.FromArgb(0, corInicio.R, corInicio.G, corInicio.B);
        var pincel = new SolidColorBrush(corInicio);
        _destaquesAtivos.Add(pincel);

        var animacao = new ColorAnimation(corInicio, corFim, DuracaoDestaque)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        pincel.BeginAnimation(SolidColorBrush.ColorProperty, animacao);
        return pincel;
    }

    /// <summary>
    /// O documento engole a roda do mouse (o RichTextBox tem rolagem própria, desligada); aqui
    /// ela segue para o rolo da janela, que é quem rola a nota.
    /// </summary>
    private void CorpoMd_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        RoloCorpo.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = sender
        });
    }

    private void PararDestaques()
    {
        foreach (var p in _destaquesAtivos)
            p.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _destaquesAtivos.Clear();
    }

    private void AoTeclar(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && EscapePedida?.Invoke() == true)
            e.Handled = true;
    }

    /// <summary>
    /// Mostra o .md selecionado no Explorer; sem arquivo (apagado agora), abre a pasta das notas.
    /// </summary>
    private void BotaoPasta_Click(object sender, RoutedEventArgs e) =>
        MostrarNaPasta(_notas.Caminho(NotaId) ?? _notas.Raiz);

    private void BotaoFechar_Click(object sender, RoutedEventArgs e)
    {
        FechadaPeloUsuario = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        PararDestaques();
        PreviewKeyDown -= AoTeclar;
        EscapePedida = null;
        base.OnClosed(e);
    }
}
