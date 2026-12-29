using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdvPadaria;
using PdvPadaria.Models;
using PdvPadaria.Services;

// Executa o XAML compilado em memória. Não chamar Run ou Show, pois o evento
// Window_Loaded de um caixa real inicia o sincronizador e a atualização do PDV.
// dotnet run --project tests/checagem-rede [-- scratch/qa26/imagens]
static class Program
{
    sealed class Fila : SynchronizationContext
    {
        readonly BlockingCollection<Action> acoes = new();
        public override void Post(SendOrPostCallback callback, object estado) => acoes.Add(() => callback(estado));
        public void Executar()
        {
            if (!acoes.TryTake(out var acao, 3000)) throw new Exception("A resposta simulada não apareceu.");
            acao();
        }
    }
    static readonly Fila FilaDeTeste = new();

    const BindingFlags Privado = BindingFlags.NonPublic | BindingFlags.Static;
    static readonly NuvemSimulada Nuvem = new();
    static MainWindow janela;
    static int verificacoes;
    static string pasta;

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            pasta = args.FirstOrDefault();
            if (pasta != null) Directory.CreateDirectory(pasta);
            var app = new App();
            app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(FilaDeTeste);
            var config = (Dictionary<string, string>)typeof(EnvService).GetField("_envVars", Privado).GetValue(null);
            config["SUPABASE_URL"] = "https://teste.invalid";
            config["SUPABASE_ANON_KEY"] = "teste";
            typeof(EnvService).GetField("_loaded", Privado).SetValue(null, true);
            typeof(MainWindow).GetField("_redeHttp", Privado).SetValue(null, new HttpClient(Nuvem));
            Perfis();
            Painel();
            Exigir(App.Database == null && EnvService.Carregamentos == 0, "teste não abre banco ou configuração reais");
            Exigir(Nuvem.Inesperada == null, "consulta inesperada " + Nuvem.Inesperada);
            Console.WriteLine($"{verificacoes} verificações do painel WPF passaram com dados simulados.");
            return 0;
        }
        catch (Exception erro)
        {
            Console.Error.WriteLine(erro);
            return 1;
        }
    }

    static void Exigir(bool condicao, string teste)
    {
        if (!condicao) throw new Exception("FALHOU: " + teste);
        verificacoes++;
    }

    static T Campo<T>(string nome) where T : FrameworkElement =>
        janela.FindName(nome) as T ?? throw new Exception("Controle ausente: " + nome);
    static TabControl Abas(string nome) => Campo<TabControl>(nome);
    static string Texto(string nome) => Campo<TextBlock>(nome).Text;
    static bool Selecionado(string nome) => Campo<TabItem>(nome).IsSelected;
    static void Clicar(Button botao) => botao.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Clicar(string nome) => Clicar(Campo<Button>(nome));
    static IEnumerable<Button> Botoes(DependencyObject raiz)
    {
        if (raiz is Button botao) yield return botao;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(raiz); i++)
            foreach (var filho in Botoes(VisualTreeHelper.GetChild(raiz, i))) yield return filho;
    }
    static void Atalho(string texto, string loja = null)
    {
        var botao = Botoes(Abas("RedeSubTabs")).Single(b => b.Content as string == texto &&
            (loja == null || b.Tag as string == loja));
        Exigir(botao.IsEnabled, "atalho habilitado " + texto);
        Clicar(botao);
    }
    static void Carregar(string nome)
    {
        Medir(1100);
        Exigir(Selecionado(nome), "aba ativa " + nome);
        var conteudo = (FrameworkElement)Campo<TabItem>(nome).Content;
        conteudo.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
    }
    static void Aguardar(Func<bool> pronto)
    {
        while (!pronto()) FilaDeTeste.Executar();
    }

    static void Abrir(string perfil)
    {
        Nuvem.Perfil = perfil;
        var usuario = new User { Id = "u", Name = "Teste", StoreId = "a", TenantId = "r", Role = perfil };
        var sessao = new Sessao(usuario.Id, perfil, usuario.StoreId, usuario.TenantId);
        janela = new MainWindow(usuario, new EscopoDeSessao(sessao), "teste@exemplo.invalid", "simulado");
        ((Panel)janela.Content).Background = janela.Background;
    }

    static void Perfis()
    {
        foreach (var perfil in new[] { "ATENDENTE", "GERENTE", "DESCONHECIDO" })
        {
            Abrir(perfil);
            Exigir(Campo<Button>("BtnRede").Visibility == Visibility.Collapsed, perfil + " sem botão de rede");
            Exigir(Abas("RedeSubTabs").Items.Cast<TabItem>().All(t => t.Visibility == Visibility.Collapsed),
                perfil + " sem abas de proprietário");
            Clicar("BtnRede");
            Exigir(Abas("MainTabControl").SelectedContent != Abas("RedeSubTabs"), perfil + " não navega por evento");
        }
        Abrir("MESTRE");
        Exigir(Abas("MainTabControl").Items.Count == 1 &&
            Abas("MainTabControl").SelectedItem == Campo<TabItem>("ProducaoTab"), "mestre só acessa fornadas e envios");
        Exigir(Nuvem.Chamadas == 0, "apenas o dono consulta o resumo da rede");
        Carregar("ProducaoTab");
        Aguardar(() => Campo<ComboBox>("ProducaoProduto").Items.Count > 0);
        Renderizar("mestre");
        Exigir(Nuvem.Chamadas == 1 && Texto("ProducaoSaldo").Contains("90 UN"), "mestre vê apenas saldo da produção");
    }

    static void Painel()
    {
        Abrir("DONO");
        Clicar("BtnRede");
        Exigir(Abas("MainTabControl").SelectedContent == Abas("RedeSubTabs"), "acesso pelo menu lateral");
        Carregar("VisaoGeralTab");
        Aguardar(() => Texto("RedeFat").Contains("225,00") && Texto("RedeLucro").Contains("123,00") &&
            Texto("RedeMovimento").Contains("450"));
        Exigir(Abas("RedeSubTabs").Items.Cast<TabItem>().Select(t => t.Header.ToString()).SequenceEqual(
            new[] { "Visão geral", "Lojas", "Produção", "Financeiro", "Estoque", "Gestão" }), "seis áreas fixas na ordem do painel");
        Exigir(Texto("RedeDespesas").Contains("10,00"), "despesas em centavos");
        Exigir(Texto("RedeSinal").Contains("Norte sem sinal") && Texto("RedeContagem").Contains("Centro") &&
            Texto("RedeContagem").Contains("5 UN a menos"), "apontar o caixa sem sinal e a loja com contagem divergente");
        Exigir(Texto("RedeMovimento").Contains("590 UN") && Texto("RedeMovimento").Contains("500 UN"),
            "o mesmo envio aparece uma vez, sem somar saída e entrada");
        Renderizar("visao");
        Atalho("Vendas", "a");
        Carregar("LojaDetalheTab");
        Aguardar(() => Texto("RedeLojaValor").Contains("225,00") && Campo<ItemsControl>("RedeHistorico").Items.Count == 1);
        Renderizar("vendas");
        Atalho("Ver estoque");
        Carregar("EstoqueRedeTab");
        var lista = Campo<ItemsControl>("RedeEstoqueLista");
        Aguardar(() => lista.Items.Count == 3);
        Renderizar("estoque");
        Exigir(Nuvem.UltimoEstoque == "a", "atalho preserva a loja de origem");
        Campo<ComboBox>("RedeEstoqueSituacao").SelectedIndex = 1;
        Exigir(lista.Items.Count == 1, "reposição exclui produto sem contagem");
        Campo<ComboBox>("RedeEstoqueSituacao").SelectedIndex = 2;
        Exigir(lista.Items.Count == 1, "produto sem contagem não foi marcado como esgotado");
        Campo<ComboBox>("RedeEstoqueFiltro").SelectedIndex = 1;
        Aguardar(() => Nuvem.UltimoEstoque == "b" && lista.Items.Count == 2);
        Exigir(janela.CurrentUser.StoreId == "a", "ver outra loja não troca a identidade do caixa");

        // Inicia a mesma consulta do botão Atualizar. Aguarda a Task real depois
        // de abrir a outra loja, para garantir que a resposta atrasada foi tratada.
        Nuvem.LiberarEstoqueB = new TaskCompletionSource<bool>();
        var atualizar = typeof(MainWindow).GetMethod("ConsultarLojaRede", BindingFlags.Instance | BindingFlags.NonPublic);
        var atrasada = (Task)atualizar.Invoke(janela, null);
        Exigir(!atrasada.IsCompleted && lista.Items.Count == 0, "limpa os dados durante a consulta da loja B");
        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Medir(1100);
        Atalho("Repor", "a");
        Exigir(lista.Items.Count == 0, "não reaproveita o saldo de B ao trocar o filtro para A");
        Carregar("EstoqueRedeTab");
        Aguardar(() => lista.Items.Count == 1);
        Exigir(Nuvem.UltimoEstoque == "a" && Campo<ComboBox>("RedeEstoqueSituacao").SelectedIndex == 1,
            "repor abre somente faltas e mínimos da loja selecionada");
        Nuvem.LiberarEstoqueB.SetResult(true);
        Aguardar(() => atrasada.IsCompleted);
        atrasada.GetAwaiter().GetResult();
        Exigir(lista.Items.Count == 1 && lista.Items[0].ToString().Contains("Bolo") &&
            Campo<ComboBox>("RedeEstoqueFiltro").SelectedValue as string == "a", "resposta de B não apaga a reposição de A");
        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Medir(1100);
        Atalho("Conferir sobras");
        Carregar("ConferenciaTab");
        Aguardar(() => Campo<ItemsControl>("ConferenciaItens").Items.Count == 2);
        Renderizar("conferencia");

        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Nuvem.SemCusto = true;
        Clicar("Rede7Btn");
        Aguardar(() => Texto("RedeLucro").Contains("Pendente"));
        Exigir(((DateTime)Nuvem.Periodo["p_fim"] - (DateTime)Nuvem.Periodo["p_inicio"]).Days == 6, "sete dias incluem hoje");
        Renderizar("sem-custo");
        Clicar("RedeVerResultado");
        Carregar("FinanceiroTab");
        Aguardar(() => Texto("FinanceiroLucro") == "Pendente");
        Renderizar("financeiro");
        Clicar("RedeResolverFicha");
        Carregar("CustosTab");
        Aguardar(() => Abas("CustosSecoes").Visibility == Visibility.Visible);
        Renderizar("custos");
        Campo<TabItem>("ProducaoTab").IsSelected = true;
        Carregar("ProducaoTab");
        Aguardar(() => Campo<ComboBox>("ProducaoProduto").Items.Count > 0);
        Renderizar("producao");
        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Medir(1100);
        Atalho("Ver caixas");
        Exigir(Selecionado("GestaoTab"), "acesso à gestão dos caixas");
        Monitoramento();

        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Nuvem.SemCusto = false;
        Clicar("RedeLancarDespesa");
        Carregar("FinanceiroTab");
        Aguardar(() => Texto("FinanceiroLucro").Contains("123,00"));
        Exigir(Abas("FinanceiroSecoes").SelectedIndex == 1 && Campo<ComboBox>("FinanceiroFiltroLoja").SelectedIndex == 0,
            "atalho de despesa abre a área correta com escopo da rede");
        Renderizar("despesas");

        Campo<TabItem>("VisaoGeralTab").IsSelected = true;
        Nuvem.TotaisDiferentes = true;
        Clicar("Rede30Btn");
        Aguardar(() => Texto("RedeDicaFinanceira").Contains("diferentes"));
        Exigir(((DateTime)Nuvem.Periodo["p_fim"] - (DateTime)Nuvem.Periodo["p_inicio"]).Days == 29, "trinta dias incluem hoje");
        Exigir(Texto("RedeLucro") == "—" && Texto("RedeFat").Contains("225,00"), "não exibir lucro se houver diferença de um centavo");
        Nuvem.Recusar = "get_dashboard_rede";
        Clicar("RedeHojeBtn");
        Aguardar(() => Campo<TextBlock>("RedeStatus").Visibility == Visibility.Visible && Texto("RedeMovimento").Contains("450"));
        Exigir(!Texto("RedeFat").Contains("225,00"), "não repetir o faturamento anterior se a consulta falha");
        Renderizar("erro");
    }

    sealed class Apresentacao : PresentationSource
    {
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null;
        public override Visual RootVisual { get; set; }
        public Apresentacao(Visual raiz)
        {
            RootVisual = raiz;
            RootChanged(null, raiz);
        }
    }

    static void Monitoramento()
    {
        Medir(1100);
        var caixas = Campo<ItemsControl>("RedeCaixasList");
        // Sem uma janela nativa, o WPF não dispara IsVisibleChanged por conta própria.
        _ = new Apresentacao((Visual)janela.Content);
        Aguardar(() => caixas.Items.Count == 2);
        Exigir(caixas.Items[0].ToString().Contains("Em dia") && caixas.Items[1].ToString().Contains("Sem sinal"),
            "distingue contato recente de caixa sem sinal");
        Renderizar("gestao");
        Nuvem.SemLojas = true;
        Atalho("Atualizar");
        Aguardar(() => Texto("RedeCaixasHora").Contains("Nenhuma"));
        Exigir(caixas.Items.Count == 0, "sem lojas não se repetem os estados anteriores");
        Renderizar("gestao-vazia");
        Nuvem.SemLojas = false;
        Nuvem.Recusar = "get_monitor_caixas";
        Atalho("Atualizar");
        Aguardar(() => Texto("RedeCaixasHora").Contains("indisponível"));
        Exigir(caixas.Items.Count == 0, "falha do monitor com HTTP 200 não mostra estado antigo");
        Renderizar("gestao-erro");
        Nuvem.Recusar = null;
    }

    static FrameworkElement Medir(int largura)
    {
        var raiz = (FrameworkElement)janela.Content;
        var tamanho = new Size(largura, 768);
        raiz.Measure(tamanho);
        raiz.Arrange(new Rect(tamanho));
        raiz.UpdateLayout();
        return raiz;
    }

    static void Renderizar(string nome)
    {
        foreach (int largura in new[] { 1100, 1366 })
        {
            var raiz = Medir(largura);
            var imagem = new RenderTargetBitmap(largura, 768, 96, 96, PixelFormats.Pbgra32);
            imagem.Render(raiz);
            if (nome == "visao")
                foreach (TabItem aba in Abas("RedeSubTabs").Items)
                {
                    var inicio = aba.TranslatePoint(new Point(), raiz);
                    Exigir(aba.ActualWidth > 30 && inicio.X >= 0 && inicio.X + aba.ActualWidth <= largura,
                        $"{aba.Header} cabe na tela de {largura}");
                }
            if (pasta == null) continue;
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(imagem));
            using var arquivo = File.Create(Path.Combine(pasta, $"{nome}-{largura}.png"));
            png.Save(arquivo);
        }
    }
}
