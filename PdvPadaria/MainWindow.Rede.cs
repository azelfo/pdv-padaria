using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;

namespace PdvPadaria
{
    public partial class MainWindow
    {
        // As consultas do painel usam a sessão do dono. A loja selecionada para consulta
        // não altera a identidade, o token ou os filtros do caixa deste computador.
        private int _consultaRede, _consultaLoja;
        private bool _preparandoLojas;
        private JArray? _estoqueDaRede;
        private string? _abrirLojaConferencia;

        private DateTime InicioRede(DateTime hoje) => hoje.AddDays(1 - Math.Max(1, _redePeriodoDias));

        // Dashboard e detalhe usam limite superior exclusivo. O histórico de vendas
        // usa limite inclusivo. O financeiro recebe as datas sem horário.
        private (string from, string to) GetRedePeriodo()
        {
            var hoje = HojeProducao;
            return (InicioRede(hoje).ToString("yyyy-MM-ddT00:00:00", CultureInfo.InvariantCulture),
                    hoje.AddDays(1).ToString("yyyy-MM-ddT00:00:00", CultureInfo.InvariantCulture));
        }

        private static string DatasRede(DateTime inicio, DateTime fim) =>
            inicio == fim ? $"{fim:dd/MM/yyyy}" : $"{inicio:dd/MM/yyyy} a {fim:dd/MM/yyyy}";

        private void VisaoGeral_Loaded(object sender, RoutedEventArgs e) => _ = LoadRede();

        private async Task LoadRede()
        {
            if (!DonoAtivo) return;
            int consulta = ++_consultaRede;
            var hoje = HojeProducao;
            var inicio = InicioRede(hoje);
            RedeStatus.Visibility = RedeSemProdutos.Visibility = Visibility.Collapsed;
            RedeFat.Text = RedeVendas.Text = RedeLojas.Text = RedeDespesas.Text = RedeLucro.Text = "—";
            RedeLojasList.ItemsSource = RedeTopList.ItemsSource = null;
            RedeLucro.Foreground = AppColors.TextPrimary;
            RedeLucroTitulo.Text = "Lucro estimado";
            RedePeriodo.Text = $"{DatasRede(inicio, hoje)} · Consulta às {DateTime.UtcNow.AddHours(-3):HH:mm} de Brasília";
            RedeDicaFinanceira.Text = "Consultando vendas e despesas…";
            RedeLucroDica.Text = RedeContagem.Text = "";
            RedeSinal.Text = "Verificando a comunicação com as lojas…";
            RedeMovimento.Text = "Consultando a produção de hoje…";
            // Cada parte informa sua própria falha. Vendas continuam disponíveis
            // mesmo que a consulta de lucro ou a de conferência esteja indisponível.
            var vendas = CarregarVendasRede(consulta);
            await Task.WhenAll(vendas, CarregarResultadoRede(consulta, inicio, hoje, vendas),
                CarregarDiaRede(consulta, hoje));
        }

        private async Task<long?> CarregarVendasRede(int consulta)
        {
            try
            {
                var (de, ate) = GetRedePeriodo();
                var dados = await RpcProducao("get_dashboard_rede", new JObject { ["p_from"] = de, ["p_to"] = ate });
                if (!DonoAtivo || consulta != _consultaRede) return null;
                if (dados["error"] != null || dados["rede"] is not JObject resumo ||
                    dados["lojas"] is not JArray lojas || dados["top_produtos"] is not JArray produtos)
                    throw new InvalidDataException();

                var lista = lojas.Select(l =>
                {
                    int baixo = (int?)l["estoque_baixo"] ?? 0;
                    int acabou = (int?)l["estoque_acabou"] ?? 0;
                    int semContagem = (int?)l["estoque_sem_lancamento"] ?? 0;
                    int vendas = (int)l["vendas_qtd"]!;
                    return new RedeLojaView
                    {
                        StoreId = (string)l["storeId"]!, Nome = (string)l["nome"]!,
                        FatString = FormatBRL((long)l["faturamento_centavos"]!),
                        Resumo = (vendas == 1 ? "1 venda" : $"{vendas} vendas") +
                            $" · {l["estoque_produtos"]} produtos" + (semContagem > 0 ? $" · {semContagem} sem contagem" : ""),
                        AlertaText = $"{acabou + baixo} para repor",
                        TemAlerta = baixo + acabou > 0 ? Visibility.Visible : Visibility.Collapsed
                    };
                }).ToList();
                if (lista.Any(l => string.IsNullOrWhiteSpace(l.StoreId) || string.IsNullOrWhiteSpace(l.Nome)))
                    throw new InvalidDataException();
                var maisVendidos = produtos.Select(p => new RedeTopView
                {
                    Nome = (string)p["nome"]!, QtdString = "× " + FmtQtd((double)p["qtd"]!),
                    FatString = FormatBRL((long)p["faturamento_centavos"]!)
                }).ToList();

                var total = (long)resumo["faturamento_centavos"]!;
                RedeFat.Text = FormatBRL(total);
                int quantidade = (int)resumo["vendas_qtd"]!;
                int unidades = (int)resumo["lojas_total"]!;
                RedeVendas.Text = quantidade == 1 ? "1 venda aprovada" : $"{quantidade} vendas aprovadas";
                RedeLojas.Text = unidades == 1 ? "1 loja" : $"{unidades} lojas";
                RedeLojasList.ItemsSource = lista;
                AtualizarSeletoresRede(lista);
                RedeTopList.ItemsSource = maisVendidos;
                RedeSemProdutos.Visibility = maisVendidos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                return total;
            }
            catch
            {
                if (!DonoAtivo || consulta != _consultaRede) return null;
                RedeFat.Text = RedeVendas.Text = RedeLojas.Text = "—";
                RedeStatus.Text = "Não conseguimos consultar as vendas. Confira a internet e clique em Atualizar. Se continuar, entre novamente como dono.";
                RedeStatus.Visibility = Visibility.Visible;
                return null;
            }
        }

        private async Task CarregarResultadoRede(int consulta, DateTime inicio, DateTime fim, Task<long?> vendas)
        {
            try
            {
                var periodo = PeriodoCustos(inicio, fim);
                var dados = await RpcProducao("get_financeiro", periodo);
                long? vendido = await vendas;
                if (!DonoAtivo || consulta != _consultaRede) return;
                if (dados["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, dados) ||
                    (string?)dados["inicio"] != (string?)periodo["p_inicio"] || (string?)dados["fim"] != (string?)periodo["p_fim"] ||
                    !FinanceiroValido(dados)) throw new InvalidDataException();
                var rede = dados["rede"]!;
                if (!vendido.HasValue || ValorDre(rede, "bruto") - ValorDre(rede, "desconto") != vendido)
                {
                    RedeDicaFinanceira.Text = vendido.HasValue ? "As vendas e o financeiro têm totais diferentes. Atualize antes de comparar."
                        : "Consulte o Financeiro para conferir o resultado.";
                    return;
                }
                long? lucro = ValorDre(rede, "lucroLiquido");
                RedeLucroTitulo.Text = lucro < 0 ? "Prejuízo estimado" : "Lucro estimado";
                RedeLucro.Text = ReaisDre(rede, "lucroLiquido");
                RedeLucro.Foreground = CorDre(lucro);
                RedeDespesas.Text = ReaisDre(rede, "despesasTotal");
                RedeLucroDica.Text = lucro == null ? "Faltam custos de produtos" : "Após custos, perdas e despesas";
                RedeDicaFinanceira.Text = lucro == null
                    ? "Abra o cálculo para ver quais produtos estão sem custo."
                    : lucro < 0 ? "Os custos, perdas e gastos superaram as vendas. Confira o cálculo."
                    : "A estimativa usa as vendas recebidas e os gastos registrados.";
            }
            catch
            {
                if (!DonoAtivo || consulta != _consultaRede) return;
                RedeDespesas.Text = RedeLucro.Text = "—";
                RedeDicaFinanceira.Text = "Despesas e lucro indisponíveis. Tente atualizar novamente.";
            }
        }

        private async Task CarregarDiaRede(int consulta, DateTime hoje)
        {
            try
            {
                string dia = hoje.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var dados = await RpcProducao("get_conferencia_lojas", new JObject { ["p_dia"] = dia });
                if (!DonoAtivo || consulta != _consultaRede) return;
                if (dados["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, dados) ||
                    (string?)dados["dia"] != dia || (string?)dados["hoje"] != dia || dados["lojas"] is not JArray lojas ||
                    dados["linhas"] is not JArray linhas || !linhas.All(LinhaConferenciaValida)) throw new InvalidDataException();

                var sinal = lojas.Where(l => SinalConferencia(l).Length > 0).Select(l =>
                {
                    string motivo = (string?)l["sincronizacao"] switch
                    {
                        "SEM_SINAL" => "sem sinal",
                        "PENDENTE" => "com envio pendente",
                        _ => "sem monitoramento"
                    };
                    return $"{l["nome"]} {motivo}";
                }).ToList();
                RedeSinal.Text = lojas.Count == 0 ? "Nenhuma loja ativa para acompanhar." :
                    sinal.Count == 0 ? "Todas as lojas enviaram dados recentemente." :
                    $"{string.Join(" · ", sinal)}. Podem faltar vendas.";
                RedeSinal.Foreground = sinal.Count == 0 ? AppColors.TextPrimary : AppColors.Accent;
                var campos = new[] { "produzido", "expedido", "vendido", "desperdicio" };
                var grupos = linhas.Where(l => campos.Any(c => (decimal)l[c]! != 0)).GroupBy(l => (string)l["unidade"]!).ToList();
                RedeMovimento.Text = grupos.Count == 0 ? "Produção própria hoje · Sem movimentação registrada." :
                    "Produção própria hoje · " + string.Join("\n", grupos.Select(g =>
                    {
                        string Q(string campo) => Medida(g.Sum(l => (decimal)l[campo]!), g.Key);
                        return $"Feito {Q("produzido")} · Enviado {Q("expedido")} · Vendido {Q("vendido")} · Descartado {Q("desperdicio")}";
                    }));
                var conferir = linhas.Where(l => PrioridadeConferencia(l) == 3).ToList();
                RedeContagem.Foreground = conferir.Count == 0 ? AppColors.TextMuted : AppColors.Accent;
                if (conferir.Count == 0)
                    RedeContagem.Text = "No fim do dia, conte as sobras e compare com o esperado.";
                else
                {
                    var item = conferir[0];
                    var loja = lojas.First(l => (string?)l["id"] == (string?)item["lojaId"]);
                    decimal diferenca = (decimal?)item["diferenca"] ?? 0;
                    string motivo = (bool)item["desatualizada"]! ? "Conte de novo. Houve movimento após a contagem."
                        : Medida(Math.Abs(diferenca), (string)item["unidade"]!) + (diferenca < 0 ? " a menos." : " a mais.");
                    RedeContagem.Text = $"{loja["nome"]} · {item["produto"]} · {motivo}" +
                        (conferir.Count > 1 ? $" Mais {conferir.Count - 1} para conferir." : "");
                }
            }
            catch
            {
                if (!DonoAtivo || consulta != _consultaRede) return;
                RedeSinal.Text = "Não conseguimos verificar os caixas. Abra Gestão para conferir.";
                RedeMovimento.Text = "Produção de hoje indisponível. Tente atualizar novamente.";
            }
        }

        private void RedeFinanceiro_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            if (_operacaoDespesa == null && !_lendoFinanceiro)
            {
                var hoje = HojeProducao;
                FinanceiroInicio.DisplayDateEnd = FinanceiroFim.DisplayDateEnd = null;
                FinanceiroInicio.SelectedDate = InicioRede(hoje);
                FinanceiroFim.SelectedDate = hoje;
                _abrirLojaFinanceira = (sender as Button)?.Tag as string ?? "";
                FinanceiroSecoes.SelectedIndex = sender == RedeLancarDespesa ? 1 : 0;
                FinanceiroPaginaDre.ScrollToTop();
                FinanceiroPagina.ScrollToTop();
            }
            RedeSubTabs.SelectedItem = FinanceiroTab;
        }

        private void RedeConferencia_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            if (_operacaoConferencia == null && !_lendoConferencia)
                _abrirLojaConferencia = (sender as Button)?.Tag as string ?? "";
            LojasSecoes.SelectedItem = ConferenciaTab;
            RedeSubTabs.SelectedItem = LojasTab;
        }

        private void RedeCaixas_Click(object sender, RoutedEventArgs e)
        {
            if (DonoAtivo) RedeSubTabs.SelectedItem = GestaoTab;
        }

        private void RedeVerCustos_Click(object sender, RoutedEventArgs e)
        {
            if (DonoAtivo) FinanceiroPendenciasBloco.BringIntoView();
        }

        private void RedeCustos_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            ProducaoSecoes.SelectedItem = CustosTab;
            RedeSubTabs.SelectedItem = ProducaoRedeTab;
        }

        private void RedeVendas_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            RedeLojaFiltro.SelectedValue = ((Button)sender).Tag;
            LojasSecoes.SelectedItem = LojaDetalheTab;
            RedeSubTabs.SelectedItem = LojasTab;
        }

        private void RedeEstoque_Click(object sender, RoutedEventArgs e) => AbrirEstoqueRede((Button)sender, false);
        private void RedeRepor_Click(object sender, RoutedEventArgs e) => AbrirEstoqueRede((Button)sender, true);

        private void AbrirEstoqueRede(Button origem, bool repor)
        {
            if (!DonoAtivo) return;
            // Os filtros disparam eventos antes do Loaded da aba. Descarte já a
            // consulta e o saldo anteriores para não exibi-los sob o nome de outra loja.
            ++_consultaLoja;
            _estoqueDaRede = null;
            RedeEstoqueLista.ItemsSource = null;
            RedeEstoqueAviso.Text = "Consultando a loja…";
            RedeEstoqueFiltro.SelectedValue = origem.Tag;
            RedeEstoqueBusca.Clear();
            RedeEstoqueSituacao.SelectedIndex = repor ? 1 : 0;
            RedeSubTabs.SelectedItem = EstoqueRedeTab;
        }

        private void AtualizarSeletoresRede(List<RedeLojaView> lojas)
        {
            var emTela = EstoqueRedeTab.IsSelected ? RedeEstoqueFiltro :
                LojasTab.IsSelected && LojaDetalheTab.IsSelected ? RedeLojaFiltro : null;
            string? anterior = (emTela?.SelectedItem as RedeLojaView)?.StoreId;
            _preparandoLojas = true;
            try
            {
                _lojasCache = lojas;
                foreach (var caixa in new[] { RedeLojaFiltro, RedeEstoqueFiltro })
                {
                    var id = (caixa.SelectedItem as RedeLojaView)?.StoreId;
                    caixa.ItemsSource = lojas;
                    caixa.SelectedItem = lojas.FirstOrDefault(l => l.StoreId == id) ?? lojas.FirstOrDefault();
                }
            }
            finally { _preparandoLojas = false; }
            // Uma loja pode sair da lista entre abrir o resumo e receber sua resposta.
            // Não deixe os dados antigos sob o nome da nova seleção.
            if (anterior != null && anterior != (emTela?.SelectedItem as RedeLojaView)?.StoreId)
                _ = ConsultarLojaRede();
        }

        private void RedeLoja_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_preparandoLojas) return;
            if ((sender == RedeLojaFiltro && LojasTab.IsSelected && LojaDetalheTab.IsSelected) ||
                (sender == RedeEstoqueFiltro && EstoqueRedeTab.IsSelected)) _ = ConsultarLojaRede();
        }

        private void RedeLoja_Loaded(object sender, RoutedEventArgs e) => _ = ConsultarLojaRede();
        private void RedeLojaAtualizar_Click(object sender, RoutedEventArgs e) => _ = ConsultarLojaRede();

        private async Task ConsultarLojaRede()
        {
            if (!DonoAtivo) return;
            int consulta = ++_consultaLoja;
            bool estoque = EstoqueRedeTab.IsSelected;
            var caixa = estoque ? RedeEstoqueFiltro : RedeLojaFiltro;
            var aviso = estoque ? RedeEstoqueAviso : RedeLojaAviso;
            aviso.Text = "Consultando a loja…";
            if (estoque)
            {
                _estoqueDaRede = null;
                RedeEstoqueLista.ItemsSource = null;
                if (RedeEstoqueSituacao.SelectedIndex < 0) RedeEstoqueSituacao.SelectedIndex = 0;
            }
            else RedeLojaDados.Visibility = Visibility.Collapsed;

            try
            {
                if (caixa.Items.Count == 0)
                {
                    var lojas = _lojasCache.Count > 0 ? _lojasCache : await FetchLojasAsync();
                    if (!DonoAtivo || consulta != _consultaLoja) return;
                    if (caixa.Items.Count == 0) AtualizarSeletoresRede(lojas);
                }
                if (caixa.SelectedItem is not RedeLojaView loja || string.IsNullOrWhiteSpace(loja.StoreId))
                {
                    aviso.Text = "Nenhuma loja disponível. Confira a conexão e clique em Atualizar.";
                    return;
                }
                if (estoque)
                {
                    var dados = await RpcProducao("get_loja_estoque", new JObject { ["p_store_id"] = loja.StoreId });
                    if (!DonoAtivo || consulta != _consultaLoja || (RedeEstoqueFiltro.SelectedItem as RedeLojaView)?.StoreId != loja.StoreId) return;
                    if (dados["error"] != null || dados["produtos"] is not JArray produtos ||
                        !produtos.All(p => !string.IsNullOrWhiteSpace((string?)p["nome"]) &&
                            (decimal?)p["quantidade"] != null && (decimal?)p["minimo"] != null))
                        throw new InvalidDataException();
                    _estoqueDaRede = produtos;
                    ExibirEstoqueRede();
                }
                else await CarregarVendasLoja(consulta, loja.StoreId);
            }
            catch
            {
                if (!DonoAtivo || consulta != _consultaLoja) return;
                aviso.Text = "Não conseguimos consultar a loja. Confira a internet e clique em Atualizar.";
            }
        }

        private async Task CarregarVendasLoja(int consulta, string id)
        {
            var (de, ate) = GetRedePeriodo();
            var periodo = new JObject { ["p_from"] = de, ["p_to"] = ate, ["p_store_id"] = id };
            var dados = await RpcProducao("get_loja_detalhe", periodo);
            if (!DonoAtivo || consulta != _consultaLoja || (RedeLojaFiltro.SelectedItem as RedeLojaView)?.StoreId != id) return;
            if (dados["error"] != null || dados["resumo"] is not JObject resumo ||
                dados["cancelamentos"] is not JArray cancelamentos) throw new InvalidDataException();

            RedeLojaValor.Text = FormatBRL((long)resumo["faturamento_centavos"]!);
            RedeLojaQuantidade.Text = ((int)resumo["vendas_qtd"]!).ToString();
            int quantidade = (int)resumo["cancelados_qtd"]!;
            RedeLojaCanceladas.Text = quantidade == 0 ? "0" : $"{quantidade} · {FormatBRL((long)resumo["cancelados_centavos"]!)}";
            RedeLojaSemCancelamento.Visibility = quantidade == 0 ? Visibility.Visible : Visibility.Collapsed;
            RedeLojaCancelamentos.ItemsSource = cancelamentos.Select(c => new
            {
                DataString = ((DateTime)c["data"]!).ToString("dd/MM HH:mm"),
                Detalhe = $"{c["metodo"]} · {c["usuario"]}", ValorString = FormatBRL((long)c["total_centavos"]!),
                Cor = AppColors.Danger
            }).ToList();
            var inicio = DateTime.Parse(de, CultureInfo.InvariantCulture);
            var fim = DateTime.Parse(ate, CultureInfo.InvariantCulture).AddDays(-1);
            RedeLojaAviso.Text = DatasRede(inicio, fim) + " · Para mudar o período, escolha as datas em Visão geral.";
            RedeLojaDados.Visibility = Visibility.Visible;
            RedeHistorico.ItemsSource = null;
            RedeHistoricoAviso.Text = "Carregando as vendas…";
            try
            {
                periodo["p_to"] = fim.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59.999999";
                periodo["p_payment"] = "TODOS";
                var resposta = await RpcProducao("get_vendas_rede", periodo);
                if (!DonoAtivo || consulta != _consultaLoja || (RedeLojaFiltro.SelectedItem as RedeLojaView)?.StoreId != id) return;
                if (resposta["error"] != null || resposta["vendas"] is not JArray vendas ||
                    vendas.Any(v => (string?)v["storeId"] is string loja && loja != id)) throw new InvalidDataException();
                RedeHistorico.ItemsSource = vendas.Take(20).Select(v => new
                {
                    DataString = ((DateTime)v["data"]!).ToString("dd/MM HH:mm"),
                    Detalhe = $"{v["metodo"]?.ToString().Replace('_', ' ')} · {v["status"]}",
                    ValorString = FormatBRL((long)v["total_centavos"]!),
                    Cor = (string?)v["status"] == "APROVADO" ? AppColors.TextPrimary : AppColors.Danger
                }).ToList();
                RedeHistoricoAviso.Text = vendas.Count == 0 ? "Nenhuma venda registrada." :
                    "Até 20 vendas recentes. Para pesquisar outras, abra Histórico & Canc. e escolha a loja.";
            }
            catch
            {
                if (DonoAtivo && consulta == _consultaLoja)
                    RedeHistoricoAviso.Text = "Histórico indisponível. Clique em Atualizar para tentar de novo.";
            }
        }

        private void RedeEstoque_Filtrar(object sender, RoutedEventArgs e) => ExibirEstoqueRede();

        private void ExibirEstoqueRede()
        {
            if (_estoqueDaRede == null || !DonoAtivo) return;
            string busca = RedeEstoqueBusca.Text.Trim();
            int filtro = RedeEstoqueSituacao.SelectedIndex;
            var produtos = _estoqueDaRede.Select(p =>
            {
                decimal qtd = (decimal)p["quantidade"]!, minimo = (decimal)p["minimo"]!;
                string unidade = (string?)p["unitMeasure"] ?? (string?)p["unidade"] ?? "";
                string situacao = (string?)p["situacao"] ?? (qtd <= 0 ?
                    ((bool?)p["jaLancado"] == true ? "ACABOU" : "SEM_LANCAMENTO") :
                    (qtd <= minimo ? "BAIXO" : "OK"));
                bool repor = situacao is "BAIXO" or "ACABOU";
                bool contar = !repor && situacao != "OK";
                return new
                {
                    Nome = (string)p["nome"]!, Repor = repor, Contar = contar,
                    Situacao = situacao switch
                    {
                        "ACABOU" => "Acabou", "BAIXO" => "No mínimo", "OK" => "Disponível", _ => "Sem contagem"
                    },
                    Quantidade = contar ? "—" : Medida(qtd, unidade) + (minimo > 0 ? " · Mínimo " + Medida(minimo, unidade) : ""),
                    Cor = repor ? AppColors.Danger : contar ? AppColors.TextMuted : AppColors.TextPrimary
                };
            }).ToList();
            var visiveis = produtos.Where(p => (filtro == 1 ? p.Repor : filtro == 2 ? p.Contar : true) &&
                p.Nome.IndexOf(busca, StringComparison.CurrentCultureIgnoreCase) >= 0).OrderByDescending(p => p.Repor).ToList();
            RedeEstoqueLista.ItemsSource = visiveis;
            RedeEstoqueAviso.Text = visiveis.Count == 0 ? "Nenhum produto encontrado com esse filtro." :
                $"Na loja · {produtos.Count(p => p.Repor)} para repor · {produtos.Count(p => p.Contar)} sem contagem    Exibindo {visiveis.Count} de {produtos.Count}";
        }
    }
}
