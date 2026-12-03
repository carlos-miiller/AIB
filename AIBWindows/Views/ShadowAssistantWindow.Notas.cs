using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using AIB.Services;

// WinForms entra junto com o WPF em net8.0-windows e traz homônimos.
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace AIB.Views;

/// <summary>
/// Notas da IA no orbe (§4.11 e A18): botão, menu para cima (<see cref="MenuDeNotas"/>),
/// janelas flutuantes (<see cref="JanelaDaNota"/>), grupo de foco e sincronização com a pasta.
/// </summary>
public partial class ShadowAssistantWindow
{
    private const string DesenhoLixeira =
        "M2.5,3.8 H11.5 M5.5,3.8 V2.5 H8.5 V3.8 M3.8,3.8 L4.4,11.5 H9.6 L10.2,3.8 M5.9,6 V9.6 M8.1,6 V9.6";

    private Notas? _notas;
    private readonly Dictionary<string, DateTime> _vistoUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _naoVistas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Rect> _geometriaNotas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JanelaDaNota> _janelasNotas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _ordemAbertas = new();
    private readonly List<string> _lembrarNotas = new();
    private readonly List<string> _escondidasComOrbe = new();

    private string? _confirmandoApagar;
    private long _menuFechouNoBotaoEm;
    private volatile string? _notaNoTopo;

    /// <summary>
    /// Serviço único de notas compartilhado com a <c>NotaTool</c>. Sem ele (null), o orbe não
    /// mostra o botão "Notas" — mantém intactos os ensaios que criam <c>new ShadowAssistantWindow()</c>.
    /// </summary>
    public Notas? Notas
    {
        get => _notas;
        set
        {
            if (ReferenceEquals(_notas, value)) return;

            if (_notas != null) _notas.Mudou -= AoMudarPastaNotas;
            FecharTodasJanelasNotas();
            _vistoUtc.Clear();
            _naoVistas.Clear();
            _geometriaNotas.Clear();
            _lembrarNotas.Clear();
            _escondidasComOrbe.Clear();
            _confirmandoApagar = null;

            _notas = value;
            if (_notas != null)
            {
                // No arranque, tudo que já existe na pasta conta como visto.
                foreach (var n in _notas.Listar())
                    _vistoUtc[n.Id] = n.AtualizadaUtc;

                _notas.Mudou += AoMudarPastaNotas;
            }

            AtualizarFlutuantes();
        }
    }

    /// <summary>Se o menu de notas está aberto. Diagnóstico e ensaio.</summary>
    public bool MenuNotasAberto => MenuDeNotas.IsOpen;

    /// <summary>Se há alguma nota nova ou alterada ainda não vista pelo usuário.</summary>
    public bool TemNotaNaoVista => _naoVistas.Count > 0;

    /// <summary>Ordem atual de empilhamento das notas abertas (a última é a de cima).</summary>
    public IReadOnlyList<string> NotasAbertas => _ordemAbertas;

    /// <summary>
    /// Id da janela de nota de cima: a última ativada entre as visíveis no orbe, ou nulo se
    /// nenhuma estiver na tela. Seguro para leitura fora da thread de UI (usado pela <c>NotaTool</c>).
    /// </summary>
    public string? NotaNoTopo => _notaNoTopo;

    /// <summary>Janelas de nota vivas, indexadas pelo id.</summary>
    public IReadOnlyDictionary<string, JanelaDaNota> JanelasDeNota => _janelasNotas;

    // ─────────────────────────────────────────────────────────────────────────
    // Grupo do orbe (A18) e Esc
    // ─────────────────────────────────────────────────────────────────────────

    private IEnumerable<bool> JanelasDoGrupoAtivas()
    {
        var vistas = new HashSet<Window>();
        foreach (Window w in OwnedWindows)
        {
            if (vistas.Add(w)) yield return w.IsActive;
        }
        foreach (var j in _janelasNotas.Values)
        {
            if (vistas.Add(j)) yield return j.IsActive;
        }
    }

    /// <summary>
    /// Regra de Esc do grupo (§4.11): primeiro cancela a confirmação de apagar no menu;
    /// depois fecha só o menu; por último fecha a barra (escondendo as janelas abertas).
    /// </summary>
    public bool TratarEscape()
    {
        if (_confirmandoApagar != null)
        {
            _confirmandoApagar = null;
            RenderizarMenuNotas();
            return true;
        }

        if (MenuDeNotas.IsOpen)
        {
            FecharMenuNotas();
            return true;
        }

        if (_emModoBarra)
        {
            FecharBarra();
            return true;
        }

        return false;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Botão e Menu (Popup não ativa)
    // ─────────────────────────────────────────────────────────────────────────

    private void BotaoNotas_Click(object sender, RoutedEventArgs e)
    {
        // Com StaysOpen=False, clicar no próprio botão com o popup aberto fecha-o no MouseDown
        // e dispara Click no MouseUp: este guarda evita reabrir imediatamente no mesmo clique.
        if (Environment.TickCount64 - _menuFechouNoBotaoEm < 250) return;

        if (MenuDeNotas.IsOpen) FecharMenuNotas();
        else AbrirMenuNotas();
    }

    public void AbrirMenuNotas()
    {
        if (_notas == null) return;

        _confirmandoApagar = null;
        RenderizarMenuNotas();
        MenuDeNotas.IsOpen = true;
        AtualizarBotaoNotas();
    }

    public void FecharMenuNotas()
    {
        _confirmandoApagar = null;
        if (MenuDeNotas.IsOpen) MenuDeNotas.IsOpen = false;
        AtualizarBotaoNotas();
    }

    private void MenuDeNotas_Opened(object? sender, EventArgs e)
    {
        AtualizarBotaoNotas();

        var dur = TimeSpan.FromSeconds(0.14);
        MenuNotasCaixa.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur));
        DeslocamentoMenuNotas.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, dur)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void MenuDeNotas_Closed(object? sender, EventArgs e)
    {
        if (BotaoNotas.IsMouseOver) _menuFechouNoBotaoEm = Environment.TickCount64;
        _confirmandoApagar = null;
        AtualizarBotaoNotas();
    }

    private void MenuDeNotas_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && TratarEscape())
            e.Handled = true;
    }

    private void AtualizarBotaoNotas()
    {
        BotaoNotas.Tag = MenuDeNotas.IsOpen ? "Ativo" : null;
        PontoNotas.Visibility = _naoVistas.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderizarMenuNotas()
    {
        ListaMenuNotas.Children.Clear();
        if (_notas == null) return;

        var lista = _notas.Listar();
        if (lista.Count == 0)
        {
            ListaMenuNotas.Children.Add(new TextBlock
            {
                Text = "Nenhuma nota ainda.",
                FontSize = 12.5,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Padding = new Thickness(10, 6, 10, 8)
            });
            return;
        }

        var agoraLocal = DateTime.Now;
        var corReadFill = (Brush)FindResource("ReadFill05Brush");
        var corStrong = (Brush)FindResource("TextStrongBrush");
        var corBody = (Brush)FindResource("TextBodyBrush");
        var corMuted = (Brush)FindResource("TextMutedBrush");
        var corLilac = (Brush)FindResource("AccentLilacBrush");
        var corSeloFundo = (Brush)FindResource("AccentFill14Brush");
        var estiloItem = (Style)FindResource("ItemMenuNotaEstilo");
        var estiloLixeira = (Style)FindResource("BotaoLixeiraNotaEstilo");
        var estiloApagar = (Style)FindResource("BotaoConfirmarApagarNota");
        var estiloCancelar = (Style)FindResource("BotaoCancelarApagarNota");

        foreach (var resumo in lista)
        {
            if (string.Equals(_confirmandoApagar, resumo.Id, StringComparison.OrdinalIgnoreCase))
            {
                ListaMenuNotas.Children.Add(CriarLinhaConfirmacao(
                    resumo, corReadFill, corBody, estiloApagar, estiloCancelar));
                continue;
            }

            bool aberta = TemJanelaVisivel(resumo.Id);
            bool naoVista = _naoVistas.Contains(resumo.Id);
            string hora = NotaMarkdown.FormatarHora(resumo.AtualizadaUtc, agoraLocal);

            var gradeInterna = new Grid();
            gradeInterna.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gradeInterna.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            gradeInterna.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gradeInterna.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var titulo = new TextBlock
            {
                Text = resumo.Titulo,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = corStrong,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetRow(titulo, 0);
            Grid.SetColumn(titulo, 0);
            gradeInterna.Children.Add(titulo);

            var marcas = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            if (naoVista)
            {
                marcas.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = corLilac,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, aberta ? 6 : 0, 0)
                });
            }
            if (aberta)
            {
                marcas.Children.Add(new Border
                {
                    Background = corSeloFundo,
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(7, 1, 7, 1),
                    Child = new TextBlock
                    {
                        Text = "aberta",
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = corLilac
                    }
                });
            }
            Grid.SetRow(marcas, 0);
            Grid.SetColumn(marcas, 1);
            gradeInterna.Children.Add(marcas);

            var meta = new TextBlock
            {
                Text = $"IA · {hora}",
                FontSize = 11,
                Foreground = corMuted,
                Margin = new Thickness(0, 2, 0, 0)
            };
            Grid.SetRow(meta, 1);
            Grid.SetColumn(meta, 0);
            Grid.SetColumnSpan(meta, 2);
            gradeInterna.Children.Add(meta);

            string id = resumo.Id;
            var botaoItem = new Button
            {
                Style = estiloItem,
                Background = aberta ? corReadFill : Brushes.Transparent,
                ToolTip = aberta ? "Já aberta: traz para a frente" : null,
                Content = gradeInterna,
                Tag = id
            };
            botaoItem.Click += (_, _) => AbrirNota(id);

            var botaoLixeira = new Button
            {
                Style = estiloLixeira,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "Apagar a nota",
                Tag = id,
                Content = new Path
                {
                    Data = Geometry.Parse(DesenhoLixeira),
                    StrokeThickness = 1.3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform
                }
            };
            ((Path)botaoLixeira.Content).SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground))
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            botaoLixeira.Click += (_, _) =>
            {
                _confirmandoApagar = id;
                RenderizarMenuNotas();
            };

            var linha = new Grid { Margin = new Thickness(0, 1, 0, 1), Tag = id };
            linha.Children.Add(botaoItem);
            linha.Children.Add(botaoLixeira);
            ListaMenuNotas.Children.Add(linha);
        }
    }

    private UIElement CriarLinhaConfirmacao(
        NotaResumo resumo, Brush corReadFill, Brush corBody, Style estiloApagar, Style estiloCancelar)
    {
        var pergunta = new TextBlock
        {
            FontSize = 12.5,
            Foreground = corBody,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        pergunta.Inlines.Add(new Run("Apagar "));
        pergunta.Inlines.Add(new Run(resumo.Titulo) { FontWeight = FontWeights.SemiBold });
        pergunta.Inlines.Add(new Run("?"));

        string id = resumo.Id;
        var btnApagar = new Button
        {
            Style = estiloApagar,
            Content = "Apagar",
            Margin = new Thickness(0, 0, 6, 0),
            Tag = id
        };
        btnApagar.Click += (_, _) => ApagarNotaPeloMenu(id);

        var btnCancelar = new Button
        {
            Style = estiloCancelar,
            Content = "Cancelar",
            Tag = id
        };
        btnCancelar.Click += (_, _) =>
        {
            _confirmandoApagar = null;
            RenderizarMenuNotas();
        };

        var grade = new Grid();
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grade.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pergunta, 0);
        Grid.SetColumn(btnApagar, 1);
        Grid.SetColumn(btnCancelar, 2);
        grade.Children.Add(pergunta);
        grade.Children.Add(btnApagar);
        grade.Children.Add(btnCancelar);

        var caixa = new Border
        {
            Background = corReadFill,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 8, 8),
            Margin = new Thickness(0, 1, 0, 1),
            Child = grade
        };

        // Foco seguro em "Cancelar" (VISUAL.MD): Enter sem ler não apaga a nota.
        btnCancelar.Loaded += (_, _) => btnCancelar.Focus();
        return caixa;
    }

    private void ApagarNotaPeloMenu(string id)
    {
        if (_notas == null) return;

        _confirmandoApagar = null;
        _notas.Apagar(id);
        RemoverEstadoNotaApagada(id);
        AtualizarBotaoNotas();
        if (MenuDeNotas.IsOpen) RenderizarMenuNotas();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Janelas de nota: abrir, empilhar, esconder, restaurar
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Abre a janela da nota <paramref name="id"/> ou traz a existente para a frente sem duplicar.
    /// Marca a nota como vista e fecha o menu.
    /// </summary>
    public JanelaDaNota? AbrirNota(string id)
    {
        if (_notas == null || _fechando) return null;

        var nota = _notas.Ler(id);
        if (nota == null) return null;

        MarcarVista(nota.Id, nota.AtualizadaUtc);
        FecharMenuNotas();

        if (_janelasNotas.TryGetValue(nota.Id, out var existente))
        {
            if (existente.PrecisaRecarregar(nota))
                existente.Atualizar(nota, destacarMudancas: false);

            var area = SystemParameters.WorkArea;
            if (_geometriaNotas.TryGetValue(nota.Id, out var salva))
                AplicarGeometria(existente, NotaGeometria.Limitar(salva, area));

            if (!existente.IsVisible)
            {
                AjustarDono(existente);
                existente.Show();
            }

            PromoverNota(nota.Id);
            existente.Activate();
            AtualizarBotaoNotas();
            return existente;
        }

        var janela = CriarJanelaNota(nota, ativar: true);
        AtualizarBotaoNotas();
        return janela;
    }

    private JanelaDaNota CriarJanelaNota(Nota nota, bool ativar)
    {
        var area = SystemParameters.WorkArea;
        var ret = _geometriaNotas.TryGetValue(nota.Id, out var salva)
            ? NotaGeometria.Limitar(salva, area)
            : NotaGeometria.PosicaoInicial(RetanguloDaBarraParaNotas(), area, _ordemAbertas.Count);

        _geometriaNotas[nota.Id] = ret;

        var janela = new JanelaDaNota(_notas!, nota)
        {
            ShowActivated = ativar
        };
        AplicarGeometria(janela, ret);
        AjustarDono(janela);

        janela.Deactivated += (_, _) => ConferirFoco();
        janela.Activated += (_, _) => PromoverNota(nota.Id);
        janela.IsVisibleChanged += (_, _) => AtualizarNotaNoTopo();
        janela.EscapePedida += TratarEscape;
        janela.LocationChanged += (_, _) => GuardarGeometria(janela);
        janela.SizeChanged += (_, _) => GuardarGeometria(janela);
        janela.Closed += (_, _) => AoFecharJanelaNota(janela);

        _janelasNotas[nota.Id] = janela;
        PromoverNota(nota.Id);

        janela.Show();
        AtualizarNotaNoTopo();
        if (ativar) janela.Activate();
        return janela;
    }

    private void AjustarDono(JanelaDaNota janela)
    {
        // WPF lança InvalidOperationException ao definir Owner para uma Window que nunca foi Show().
        if (IsVisible && janela.Owner == null)
            janela.Owner = this;
    }

    private Rect RetanguloDaBarraParaNotas()
    {
        if (RetanguloDoOrbe() is { } ret) return ret;

        var wa = SystemParameters.WorkArea;
        double w = Palco.Width > 0 ? Palco.Width : 720;
        double h = AlturaDaBarraDeUmaLinha;
        double x = wa.Left + (wa.Width - w) / 2;
        double y = wa.Bottom - ScreenAnchorService.FolgaAcimaDaBarra - h;
        return new Rect(x, y, w, h);
    }

    private static void AplicarGeometria(JanelaDaNota janela, Rect ret)
    {
        janela.Left = ret.Left;
        janela.Top = ret.Top;
        janela.Width = ret.Width;
        janela.Height = ret.Height;
    }

    private void GuardarGeometria(JanelaDaNota janela)
    {
        if (!janela.IsLoaded || !janela.IsVisible) return;
        if (double.IsNaN(janela.Left) || double.IsNaN(janela.Top)) return;
        if (janela.Width <= 0 || janela.Height <= 0) return;

        _geometriaNotas[janela.NotaId] = new Rect(janela.Left, janela.Top, janela.Width, janela.Height);
    }

    private void PromoverNota(string id)
    {
        _ordemAbertas.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        _ordemAbertas.Add(id);
        AtualizarNotaNoTopo();
    }

    private bool TemJanelaVisivel(string id) =>
        _janelasNotas.TryGetValue(id, out var j) && j.IsVisible;

    private void AtualizarNotaNoTopo()
    {
        string? topo = null;
        for (int i = _ordemAbertas.Count - 1; i >= 0; i--)
        {
            string id = _ordemAbertas[i];
            if (TemJanelaVisivel(id))
            {
                topo = id;
                break;
            }
        }
        _notaNoTopo = topo;
    }

    private void AoFecharJanelaNota(JanelaDaNota janela)
    {
        string id = janela.NotaId;
        _janelasNotas.Remove(id);
        _ordemAbertas.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        AtualizarNotaNoTopo();

        // Fechada pelo X (ou Alt+F4): não volta quando a barra reabrir.
        if (janela.FechadaPeloUsuario)
        {
            _lembrarNotas.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            _escondidasComOrbe.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        }

        if (MenuDeNotas.IsOpen) RenderizarMenuNotas();
    }

    private void AoFecharBarraNotas()
    {
        FecharMenuNotas();

        // Guarda a ordem das janelas que estavam abertas para devolvê-las ao reabrir a barra.
        if (_ordemAbertas.Count > 0)
        {
            _lembrarNotas.Clear();
            foreach (string id in _ordemAbertas)
            {
                if (_janelasNotas.TryGetValue(id, out var j))
                {
                    GuardarGeometria(j);
                    if (j.IsVisible) j.Hide();
                    _lembrarNotas.Add(id);
                }
            }
            _ordemAbertas.Clear();
            AtualizarNotaNoTopo();
        }
    }

    private void AoAbrirBarraNotas()
    {
        if (_notas == null || _lembrarNotas.Count == 0) return;

        var restaurar = _lembrarNotas.ToList();
        _lembrarNotas.Clear();

        RestaurarListaDeJanelas(restaurar);
        AtualizarBotaoNotas();
    }

    private void AoMudarVisibilidadeOrbe(bool visivel)
    {
        if (_fechando) return;

        if (!visivel)
        {
            FecharMenuNotas();
            _escondidasComOrbe.Clear();
            foreach (string id in _ordemAbertas.ToList())
            {
                if (_janelasNotas.TryGetValue(id, out var j) && j.IsVisible)
                {
                    GuardarGeometria(j);
                    j.Hide();
                    _escondidasComOrbe.Add(id);
                }
            }
            AtualizarNotaNoTopo();
            return;
        }

        if (_escondidasComOrbe.Count > 0)
        {
            var voltar = _escondidasComOrbe.ToList();
            _escondidasComOrbe.Clear();
            if (_emModoBarra) RestaurarListaDeJanelas(voltar);
            else
            {
                // Se a barra fechou enquanto o orbe estava escondido, elas voltam com a barra.
                foreach (string id in voltar)
                {
                    if (!_lembrarNotas.Contains(id, StringComparer.OrdinalIgnoreCase))
                        _lembrarNotas.Add(id);
                }
            }
        }
    }

    private void RestaurarListaDeJanelas(IEnumerable<string> ids)
    {
        if (_notas == null) return;
        var area = SystemParameters.WorkArea;

        foreach (string id in ids)
        {
            var nota = _notas.Ler(id);
            if (nota == null)
            {
                RemoverEstadoNotaApagada(id);
                continue;
            }

            MarcarVista(nota.Id, nota.AtualizadaUtc);

            if (_janelasNotas.TryGetValue(nota.Id, out var j))
            {
                if (j.PrecisaRecarregar(nota))
                    j.Atualizar(nota, destacarMudancas: false);

                if (_geometriaNotas.TryGetValue(nota.Id, out var salva))
                    AplicarGeometria(j, NotaGeometria.Limitar(salva, area));

                j.ShowActivated = false;
                AjustarDono(j);
                j.Show();
                PromoverNota(nota.Id);
            }
            else
            {
                CriarJanelaNota(nota, ativar: false);
            }
        }
    }

    private void ReposicionarNotasNaTela()
    {
        var area = SystemParameters.WorkArea;
        foreach (var j in _janelasNotas.Values)
        {
            var atual = new Rect(j.Left, j.Top, j.Width, j.Height);
            var limitada = NotaGeometria.Limitar(atual, area);
            AplicarGeometria(j, limitada);
            _geometriaNotas[j.NotaId] = limitada;
        }
    }

    private void AoFecharOrbeNotas()
    {
        if (_notas != null) _notas.Mudou -= AoMudarPastaNotas;
        MenuNotasCaixa.BeginAnimation(OpacityProperty, null);
        DeslocamentoMenuNotas.BeginAnimation(TranslateTransform.YProperty, null);
        FecharMenuNotas();
        FecharTodasJanelasNotas();
    }

    private void FecharTodasJanelasNotas()
    {
        foreach (var j in _janelasNotas.Values.ToList())
            j.Close();
        _janelasNotas.Clear();
        _ordemAbertas.Clear();
        _notaNoTopo = null;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // A pasta manda (FileSystemWatcher -> Dispatcher -> UI)
    // ─────────────────────────────────────────────────────────────────────────

    private void AoMudarPastaNotas()
    {
        if (_fechando) return;
        Dispatcher.BeginInvoke(new Action(SincronizarNotas));
    }

    /// <summary>
    /// Reconcilia menu, ponto de não vista e janelas abertas com o estado atual da pasta de notas.
    /// Chamado pelo evento <see cref="Notas.Mudou"/> (via Dispatcher) e nos testes.
    /// </summary>
    public void SincronizarNotas()
    {
        if (_fechando || _notas == null) return;

        var atuais = _notas.Listar();
        var porId = atuais.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // 1. Notas que sumiram da pasta: fecha janela e esquece para não voltar com a barra.
        var desaparecidas = _janelasNotas.Keys
            .Concat(_lembrarNotas)
            .Concat(_escondidasComOrbe)
            .Concat(_vistoUtc.Keys)
            .Concat(_naoVistas)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !porId.ContainsKey(id))
            .ToList();

        foreach (string id in desaparecidas)
            RemoverEstadoNotaApagada(id);

        // 2. Notas existentes: recarrega janelas abertas (com destaque de 1,6s) e atualiza "visto".
        foreach (var resumo in atuais)
        {
            bool janelaVisivel = _janelasNotas.TryGetValue(resumo.Id, out var janela) && janela.IsVisible;

            if (janelaVisivel)
            {
                var completa = _notas.Ler(resumo.Id);
                if (completa != null)
                {
                    if (janela!.PrecisaRecarregar(completa))
                        janela.Atualizar(completa, destacarMudancas: true);

                    MarcarVista(completa.Id, completa.AtualizadaUtc);
                }
                continue;
            }

            if (!_vistoUtc.TryGetValue(resumo.Id, out var vistoUtc) || resumo.AtualizadaUtc != vistoUtc)
                _naoVistas.Add(resumo.Id);
        }

        AtualizarBotaoNotas();
        if (MenuDeNotas.IsOpen) RenderizarMenuNotas();
    }

    private void MarcarVista(string id, DateTime atualizadaUtc)
    {
        _vistoUtc[id] = atualizadaUtc;
        _naoVistas.Remove(id);
    }

    private void RemoverEstadoNotaApagada(string id)
    {
        _vistoUtc.Remove(id);
        _naoVistas.Remove(id);
        _geometriaNotas.Remove(id);
        _lembrarNotas.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        _escondidasComOrbe.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        _ordemAbertas.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

        if (string.Equals(_confirmandoApagar, id, StringComparison.OrdinalIgnoreCase))
            _confirmandoApagar = null;

        if (_janelasNotas.Remove(id, out var janela))
            janela.Close();

        AtualizarNotaNoTopo();
    }
}
