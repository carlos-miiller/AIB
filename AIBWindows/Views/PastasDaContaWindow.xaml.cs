using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace AIB.Views;

/// <summary>
/// Onde o usuário escolhe, por conta, as pastas que a triagem lê além da caixa de entrada.
/// <para>
/// Devolve a lista nova, ou <c>null</c> quando ele cancela: cancelar e "não marcou nenhuma" são
/// respostas diferentes, e a segunda é uma lista vazia.
/// </para>
/// </summary>
public partial class PastasDaContaWindow : Window
{
    /// <summary>Uma linha da lista.</summary>
    public sealed class Linha : INotifyPropertyChanged
    {
        private bool _marcada;

        public string Nome { get; init; } = "";

        public bool Marcada
        {
            get => _marcada;
            set
            {
                if (_marcada == value) return;
                _marcada = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Marcada)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<Linha> _linhas = new();

    /// <summary>Público só para o WPF e para os ensaios. O uso é <see cref="Escolher"/>.</summary>
    public PastasDaContaWindow()
    {
        InitializeComponent();
    }

    /// <param name="dono">Janela sobre a qual centralizar.</param>
    /// <param name="conta">O endereço da caixa, só para o usuário saber de qual se trata.</param>
    /// <param name="oferecidas">O que o servidor listou. Vazio quando a listagem falhou.</param>
    /// <param name="marcadas">O que já estava escolhido.</param>
    public static IReadOnlyList<string>? Escolher(
        Window? dono, string conta, IReadOnlyList<string> oferecidas, IReadOnlyList<string> marcadas)
    {
        var janela = Montar(dono, conta, oferecidas, marcadas);
        return janela.ShowDialog() == true ? janela.Escolhidas() : null;
    }

    /// <summary>A janela preenchida, sem abrir. Público para o ensaio.</summary>
    public static PastasDaContaWindow Montar(
        Window? dono, string conta, IReadOnlyList<string> oferecidas, IReadOnlyList<string> marcadas)
    {
        var janela = new PastasDaContaWindow();
        janela.ContaText.Text = conta;

        if (dono != null && !ReferenceEquals(dono, janela))
            janela.Owner = dono;

        // Pasta já marcada que o servidor não lista mais (apagada, ou listagem que falhou)
        // continua na lista: sumir em silêncio faria o Salvar desmarcá-la sem o usuário pedir.
        var nomes = oferecidas.Concat(marcadas)
            .Distinct(System.StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, System.StringComparer.OrdinalIgnoreCase);

        foreach (string nome in nomes)
            janela._linhas.Add(new Linha
            {
                Nome = nome,
                Marcada = marcadas.Contains(nome, System.StringComparer.OrdinalIgnoreCase)
            });

        janela.Lista.ItemsSource = janela._linhas;

        if (janela._linhas.Count == 0)
        {
            janela.EstadoText.Text = oferecidas.Count == 0
                ? "Não encontrei outras pastas nesta conta, ou não consegui listá-las agora. Tente de novo em instantes."
                : "";
            janela.EstadoText.Visibility = Visibility.Visible;
            janela.Rolagem.Visibility = Visibility.Collapsed;
        }
        else if (oferecidas.Count == 0)
        {
            janela.EstadoText.Text = "Não consegui listar as pastas agora; só aparecem as que já estavam marcadas.";
            janela.EstadoText.Visibility = Visibility.Visible;
        }

        return janela;
    }

    /// <summary>As pastas marcadas, na ordem da lista.</summary>
    public IReadOnlyList<string> Escolhidas() =>
        _linhas.Where(l => l.Marcada).Select(l => l.Nome).ToList();

    /// <summary>As linhas, para o ensaio marcar e conferir.</summary>
    public IReadOnlyList<Linha> Linhas => _linhas;

    private void Salvar_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancelar_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
