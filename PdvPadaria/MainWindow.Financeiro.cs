using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using PdvPadaria.Services;

namespace PdvPadaria
{
    public partial class MainWindow
    {
        private JObject? _financeiro, _operacaoDespesa;
        private JToken? _despesaCancelar;
        private bool _lendoFinanceiro, _enviandoDespesa;
        private string? _abrirLojaFinanceira;
        private sealed class OpcaoFinanceira
        {
            public string Id { get; set; } = "";
            public string Nome { get; set; } = "";
        }

        // No .NET 4.8 o SelectedValue pode ainda ser o anterior durante SelectionChanged.
        private static string? IdFinanceiro(ComboBox caixa) => (caixa.SelectedItem as OpcaoFinanceira)?.Id;
        private string LojaFinanceira => IdFinanceiro(FinanceiroFiltroLoja) ?? "";

        private static void SelecionarFinanceiro(ComboBox caixa, string id)
        {
            var lista = (List<OpcaoFinanceira>)caixa.ItemsSource;
            caixa.SelectedIndex = lista.FindIndex(o => o.Id == id);
        }

        private static void OpcoesFinanceiras(ComboBox caixa, IEnumerable<JToken> dados, string primeira)
        {
            string anterior = IdFinanceiro(caixa) ?? "";
            var opcoes = dados.Select(i => new OpcaoFinanceira { Id = (string)i["id"]!, Nome = (string)i["nome"]! }).ToList();
            opcoes.Insert(0, new OpcaoFinanceira { Nome = primeira });
            caixa.ItemsSource = opcoes;
            SelecionarFinanceiro(caixa, anterior);
        }
        private static DateTime DiaFinanceiro(JToken? data) =>
            DateTime.ParseExact((string)data!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        private void DashboardFinanceiro_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            if (_operacaoDespesa == null && !_lendoFinanceiro)
            {
                var inicio = DashStartDatePicker.SelectedDate ?? HojeProducao;
                var fim = DashEndDatePicker.SelectedDate ?? HojeProducao;
                if (fim < inicio || (fim - inicio).Days >= 93 || fim > HojeProducao)
                {
                    MessageBox.Show(this, "Selecione até 93 dias, sem datas futuras. A DRE usa dias completos de Brasília.", "DRE gerencial");
                    return;
                }
                FinanceiroInicio.DisplayDateEnd = FinanceiroFim.DisplayDateEnd = null;
                FinanceiroInicio.SelectedDate = inicio;
                FinanceiroFim.SelectedDate = fim;
                var loja = (DashStoreSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? _escopo.Sessao.LojaId;
                _abrirLojaFinanceira = loja == "TODAS" ? "" : loja;
                FinanceiroSecoes.SelectedIndex = 0;
            }
            RedeSubTabs.SelectedItem = FinanceiroTab;
            SidebarBtn_Click(BtnRede, e);
        }

        private bool PodeSairDoFinanceiro()
        {
            if (_enviandoDespesa)
            {
                MessageBox.Show(this, "Aguarde a resposta do lançamento antes de sair.", "Despesas");
                return false;
            }
            return _operacaoDespesa == null || MessageBox.Show(this,
                "A operação está sem confirmação. Se sair agora, confira o histórico antes de tentar novamente. Deseja sair?",
                "Despesas", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private static string ErroFinanceiro(string codigo) => codigo switch
        {
            "forbidden" or "invalid_credentials" => "Acesso recusado. Entre novamente como proprietário.",
            "invalid_period" => "Confira as datas. A consulta aceita até 93 dias, sem datas futuras.",
            "invalid_payload" => "Confira os dados da despesa e tente novamente.",
            "invalid_category" => "Categoria indisponível. Atualize as opções.",
            "store_not_found" => "Loja indisponível. Atualize as opções.",
            "expense_not_found" or "already_cancelled" => "Despesa inexistente ou já cancelada. Atualize o histórico.",
            "operation_conflict" => "Operação em conflito. Confira o histórico antes de repetir.",
            _ => "Financeiro indisponível. Confira a conexão e atualize."
        };

        private void AvisoFinanceiro(string texto, bool erro = false)
        {
            FinanceiroAviso.Foreground = erro ? AppColors.Danger : AppColors.TextPrimary;
            FinanceiroAviso.Text = texto;
        }

        private void Financeiro_Loaded(object sender, RoutedEventArgs e) => _ = ConsultarFinanceiro();
        private void FinanceiroAtualizar_Click(object sender, RoutedEventArgs e) => _ = ConsultarFinanceiro();

        private async Task ConsultarFinanceiro(string confirmacao = "")
        {
            if (!DonoAtivo || _lendoFinanceiro || _operacaoDespesa != null) return;
            _lendoFinanceiro = true;
            FinanceiroConsulta.IsEnabled = FinanceiroFiltroLoja.IsEnabled = false;
            FinanceiroRepetir.Visibility = FinanceiroSecoes.Visibility = Visibility.Collapsed;
            AvisoFinanceiro(confirmacao + "Consultando…");
            try
            {
                var periodo = new JObject();
                if (_financeiro != null || FinanceiroInicio.SelectedDate != null || FinanceiroFim.SelectedDate != null)
                {
                    if (FinanceiroInicio.SelectedDate is not DateTime inicio || FinanceiroFim.SelectedDate is not DateTime fim ||
                        fim < inicio || (fim - inicio).Days >= 93)
                    {
                        AvisoFinanceiro(confirmacao + ErroFinanceiro("invalid_period"), true);
                        return;
                    }
                    periodo = PeriodoCustos(inicio, fim);
                }
                var dados = await RpcProducao("get_financeiro", periodo);
                if (!DonoAtivo) return;
                if (dados["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, dados))
                {
                    AvisoFinanceiro(confirmacao + ErroFinanceiro((string?)dados["error"] ?? "forbidden"), true);
                    return;
                }
                if (periodo.Count != 0 && ((string?)dados["inicio"] != (string?)periodo["p_inicio"] ||
                    (string?)dados["fim"] != (string?)periodo["p_fim"])) throw new InvalidDataException();
                if (!FinanceiroValido(dados)) throw new InvalidDataException();
                _financeiro = dados;
                var hoje = DiaFinanceiro(dados["hoje"]);
                FinanceiroInicio.DisplayDateEnd = FinanceiroFim.DisplayDateEnd = DespesaDia.DisplayDateEnd = hoje;
                FinanceiroInicio.SelectedDate = DiaFinanceiro(dados["inicio"]);
                FinanceiroFim.SelectedDate = DiaFinanceiro(dados["fim"]);
                DespesaDia.DisplayDateStart = new DateTime(2000, 1, 1);
                if (DespesaDia.SelectedDate == null) DespesaDia.SelectedDate = hoje;
                var lojas = dados["lojas"]!;
                OpcoesFinanceiras(FinanceiroFiltroLoja, lojas, "Toda a rede");
                if (_abrirLojaFinanceira != null)
                {
                    SelecionarFinanceiro(FinanceiroFiltroLoja, _abrirLojaFinanceira);
                    _abrirLojaFinanceira = null;
                }
                if (FinanceiroFiltroLoja.SelectedIndex < 0)
                {
                    FinanceiroFiltroLoja.SelectedIndex = 0;
                    confirmacao += "Loja indisponível. Exibindo o total da rede. ";
                }
                OpcoesFinanceiras(DespesaLoja, lojas.Where(l => (bool?)l["ativa"] == true), "Gasto geral da rede");
                if (DespesaDescricao.Text == "" && DespesaValor.Text == "")
                    SelecionarFinanceiro(DespesaLoja, LojaFinanceira);
                OpcoesFinanceiras(DespesaCategoria, dados["categorias"]!, "Escolha a categoria");
                OpcoesFinanceiras(DespesaFiltroCategoria, dados["categorias"]!, "Todas as categorias");
                ExibirFinanceiro();
                FinanceiroFiltroLoja.IsEnabled = FinanceiroSecoes.IsEnabled = true;
                FinanceiroSecoes.Visibility = Visibility.Visible;
                AvisoFinanceiro($"{confirmacao}{FinanceiroInicio.SelectedDate:dd/MM/yyyy} a {FinanceiroFim.SelectedDate:dd/MM/yyyy} · Dias completos em Brasília · Todos os pagamentos");
            }
            catch
            {
                if (DonoAtivo) AvisoFinanceiro(confirmacao + ErroFinanceiro("indisponivel"), true);
            }
            finally
            {
                FinanceiroConsulta.IsEnabled = true;
                _lendoFinanceiro = false;
            }
        }

        private static readonly (string Campo, string Nome)[] ParcelasDre =
        {
            ("bruto", "Vendas brutas aprovadas"), ("desconto", "− Descontos"), ("tributos", "− Impostos sobre vendas"),
            ("receitaLiquida", "Receita líquida"), ("custoProducao", "− Custo da produção vendida"),
            ("custoRevenda", "− Custo das revendas"), ("perdas", "− Desperdício"), ("lucroBruto", "Lucro bruto"),
            ("operacionais", "− Despesas operacionais"), ("resultadoOperacional", "Resultado operacional"),
            ("financeiras", "− Despesas financeiras"), ("lucroLiquido", "Lucro líquido estimado")
        };

        private static bool FinanceiroValido(JObject dados)
        {
            bool Dinheiro(JToken? valor) => valor?.Type is JTokenType.Integer or JTokenType.Float && (decimal)valor % 1 == 0;
            bool Parcela(JToken? valor) => valor?.Type == JTokenType.Null || Dinheiro(valor);
            bool Dre(JToken d) => d["porCategoria"] is JArray categorias && categorias.All(c => Parcela(c["valor"])) &&
                ParcelasDre.All(p => Parcela(d[p.Campo])) && Parcela(d["despesasTotal"]) && Parcela(d["despesasRede"]) &&
                d["margem"]?.Type is JTokenType.Null or JTokenType.Integer or JTokenType.Float;
            return dados["rede"] is JObject rede && Dre(rede) && dados["porLoja"] is JArray porLoja && porLoja.All(Dre) &&
                dados["lojas"] is JArray lojas && lojas.All(l => porLoja.Any(d => (string?)d["lojaId"] == (string?)l["id"])) &&
                dados["categorias"] is JArray && dados["despesas"] is JArray despesas &&
                despesas.All(d => Dinheiro(d["valor"]) && d["cancelada"]?.Type == JTokenType.Boolean && Guid.TryParse((string?)d["id"], out _)) &&
                dados["pendencias"] is JArray pendencias && pendencias.All(p => Parcela(p["receita"]) && (decimal?)p["quantidade"] != null);
        }

        private static long? ValorDre(JToken dre, string campo)
        {
            // Nunca completar o resultado com custos zerados se falta uma parcela.
            if (campo is "lucroBruto" or "resultadoOperacional" or "lucroLiquido")
            {
                foreach (var p in ParcelasDre)
                {
                    if ((long?)dre[p.Campo] == null) return null;
                    if (p.Campo == campo) break;
                }
            }
            return (long?)dre[campo];
        }

        private static string ReaisDre(JToken dre, string campo) =>
            ValorDre(dre, campo) is long valor ? FormatBRL(valor) : "Pendente";

        private static string MargemDre(JToken dre)
        {
            if (ValorDre(dre, "lucroLiquido") == null) return "Pendente";
            if ((long?)dre["receitaLiquida"] <= 0) return "Sem receita líquida positiva";
            return (decimal?)dre["margem"] is decimal margem ? margem.ToString("0.00", PtCustos) + "%" : "Pendente";
        }

        private static System.Windows.Media.Brush CorDre(long? valor) =>
            valor == null ? AppColors.Accent : valor < 0 ? AppColors.Danger : valor == 0 ? AppColors.TextPrimary : AppColors.Success;

        private string NomeCategoria(JToken registro) => (string?)_financeiro!["categorias"]!
            .FirstOrDefault(c => (string?)c["id"] == (string?)registro["categoria"])?["nome"] ?? "Outra categoria";

        private void FinanceiroFiltroLoja_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_lendoFinanceiro || _financeiro == null || !DonoAtivo || _operacaoDespesa != null) return;
            if (DespesaDescricao.Text == "" && DespesaValor.Text == "") SelecionarFinanceiro(DespesaLoja, LojaFinanceira);
            ExibirFinanceiro();
        }

        private void FinanceiroVerLoja_Click(object sender, RoutedEventArgs e)
        {
            SelecionarFinanceiro(FinanceiroFiltroLoja, (string)((Button)sender).Tag);
            FinanceiroPaginaDre.ScrollToTop();
        }

        private void FinanceiroAbrirDespesas_Click(object sender, RoutedEventArgs e)
        {
            FinanceiroSecoes.SelectedIndex = 1;
            FinanceiroPagina.ScrollToTop();
        }

        private void ExibirFinanceiro()
        {
            string loja = LojaFinanceira;
            var lojas = (JArray)_financeiro!["porLoja"]!;
            var dre = loja == "" ? _financeiro["rede"]! : lojas.First(d => (string?)d["lojaId"] == loja);
            FinanceiroDreTitulo.Text = loja == "" ? "Toda a rede" : (string)dre["loja"]!;
            FinanceiroDre.ItemsSource = ParcelasDre.Select(p => new
            {
                Nome = p.Nome, Valor = ReaisDre(dre, p.Campo),
                Cor = ValorDre(dre, p.Campo) == null ? AppColors.Accent :
                    p.Campo is "lucroBruto" or "resultadoOperacional" or "lucroLiquido" ? CorDre(ValorDre(dre, p.Campo)) : AppColors.TextPrimary
            }).ToList();
            FinanceiroDreNota.Text = "A conta começa nas vendas e desconta custos, perdas, impostos e despesas. O resultado depende do que foi lançado e enviado pelos caixas.";
            FinanceiroLucro.Text = ReaisDre(dre, "lucroLiquido");
            FinanceiroLucro.Foreground = CorDre(ValorDre(dre, "lucroLiquido"));
            FinanceiroMargem.Text = "Margem líquida · " + MargemDre(dre);
            var categorias = dre["porCategoria"]!.Select(c => new
            {
                Nome = NomeCategoria(c), Valor = ReaisDre(c, "valor"), Cor = AppColors.TextPrimary
            }).ToList();
            categorias.Add(new { Nome = "Total de despesas", Valor = ReaisDre(dre, "despesasTotal"), Cor = AppColors.Accent });
            FinanceiroPorCategoria.ItemsSource = categorias;
            FinanceiroCentrais.Text = loja == "" ? $"Inclui {ReaisDre(dre, "despesasRede")} de gastos gerais, sem dividir entre as lojas."
                : "Os gastos gerais entram só no total da rede.";
            FinanceiroPorLojaBloco.Visibility = loja == "" ? Visibility.Visible : Visibility.Collapsed;
            FinanceiroPorLoja.ItemsSource = lojas.Select(d => new
            {
                Id = (string)d["lojaId"]!, Nome = (string)d["loja"]!,
                Detalhe = $"Receita líquida {ReaisDre(d, "receitaLiquida")}   ·   Despesas {ReaisDre(d, "despesasTotal")}",
                Resultado = $"Lucro líquido {ReaisDre(d, "lucroLiquido")}   ·   Margem {MargemDre(d)}",
                Cor = CorDre(ValorDre(d, "lucroLiquido"))
            }).ToList();
            var pendentes = _financeiro["pendencias"]!.Where(p => loja == "" || (string?)p["lojaId"] == loja).ToList();
            FinanceiroAlerta.Text = pendentes.Count > 0 ? "Faltam custos para calcular o lucro." : "";
            RedeExibirCustos.Visibility = pendentes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FinanceiroPendenciasBloco.Visibility = pendentes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RedeResolverFicha.Visibility = pendentes.Any(p => (string?)p["tipo"] == "FICHA") ? Visibility.Visible : Visibility.Collapsed;
            FinanceiroOrientacao.Text = "Para as próximas vendas, preencha a ficha em Produção → Custos. Para revendas, edite o preço de custo em Estoque Local no menu lateral. Vendas antigas continuam pendentes.";
            FinanceiroPendencias.ItemsSource = pendentes.Select(p => new
            {
                Nome = $"{p["produto"]}   ·   {p["loja"]}   ·   {Medida((decimal)p["quantidade"]!, (string)p["unidade"]!)}",
                Detalhe = ((string?)p["tipo"] == "FICHA" ? "Ficha técnica ausente" : "Revenda sem custo") +
                          "   ·   Receita " + ReaisDre(p, "receita")
            }).ToList();
            DespesaSomenteRede.Visibility = loja == "" ? Visibility.Visible : Visibility.Collapsed;
            DespesaSomenteRede.IsChecked = false;
            FecharCancelamento();
            ExibirDespesas();
        }

        private void DespesaFiltro_Changed(object sender, RoutedEventArgs e)
        {
            if (!_lendoFinanceiro && DonoAtivo && _financeiro != null && _operacaoDespesa == null) ExibirDespesas();
        }

        private static string QuandoDespesa(JToken? instante) =>
            ((DateTimeOffset)instante!).ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy HH:mm");

        private static List<JToken> FiltrarDespesas(JArray despesas, string loja, string categoria, bool centrais) =>
            despesas.Where(d => (loja != "" ? (string?)d["lojaId"] == loja : !centrais || d["lojaId"]?.Type == JTokenType.Null) &&
                (categoria == "" || (string?)d["categoria"] == categoria)).ToList();

        private void ExibirDespesas()
        {
            var despesas = FiltrarDespesas((JArray)_financeiro!["despesas"]!, LojaFinanceira,
                IdFinanceiro(DespesaFiltroCategoria) ?? "", DespesaSomenteRede.IsChecked == true);
            var validas = despesas.Where(d => !(bool)d["cancelada"]!).ToList();
            DespesaResumo.Text = despesas.Count == 0 ? "Nenhuma despesa para esta seleção."
                : $"Total {FormatBRL(validas.Sum(d => (long)d["valor"]!))}   ·   Lançamentos válidos {validas.Count}   ·   Cancelados {despesas.Count - validas.Count}";
            DespesaHistorico.ItemsSource = despesas.Select(d =>
            {
                bool cancelada = (bool)d["cancelada"]!;
                return new
                {
                    Id = (string)d["id"]!,
                    Titulo = $"{DiaFinanceiro(d["dia"]):dd/MM/yyyy}   ·   {d["loja"]}   ·   {NomeCategoria(d)}   ·   {FormatBRL((long)d["valor"]!)}",
                    Descricao = (string)d["descricao"]!,
                    Autor = $"Registrada por {d["autor"]} em {QuandoDespesa(d["criadoEm"])}",
                    Cancelamento = cancelada ? $"Cancelada por {d["canceladaPor"]} em {QuandoDespesa(d["canceladaEm"])}   ·   {d["motivo"]}" : "",
                    PodeCancelar = cancelada ? Visibility.Collapsed : Visibility.Visible,
                    Cancelada = cancelada ? Visibility.Visible : Visibility.Collapsed
                };
            }).ToList();
        }

        private static string TextoDespesa(string texto)
        {
            string limpo = Regex.Replace(texto.Trim(), @"\s+", " ");
            if (limpo.Count(c => !char.IsLowSurrogate(c)) is < 3 or > 140)
                throw new FormatException("Use de 3 a 140 caracteres na descrição ou no motivo.");
            return limpo;
        }

        private static JObject DadosDespesa(JObject painel, string? loja, DateTime? dia, string? categoria, string descricao, string valor)
        {
            if (loja == null || (loja != "" && !painel["lojas"]!.Any(l => (string?)l["id"] == loja && (bool?)l["ativa"] == true)))
                throw new FormatException("Escolha uma loja ativa ou uma despesa da rede.");
            if (dia == null || dia < new DateTime(2000, 1, 1) || dia > DiaFinanceiro(painel["hoje"]))
                throw new FormatException("Informe o dia da despesa entre 01/01/2000 e hoje.");
            if (string.IsNullOrEmpty(categoria) || !painel["categorias"]!.Any(c => (string?)c["id"] == categoria))
                throw new FormatException("Escolha a categoria da despesa.");
            if (!MoneyInput.TentarLerCentavos(valor, out int centavos) || centavos is < 1 or > 100000000)
                throw new FormatException("Informe um valor entre R$ 0,01 e R$ 1.000.000,00.");
            return new JObject
            {
                ["lojaId"] = loja == "" ? JValue.CreateNull() : new JValue(loja),
                ["dia"] = dia.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["categoria"] = categoria, ["descricao"] = TextoDespesa(descricao), ["valor"] = centavos
            };
        }

        private void DespesaLancar_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo || _financeiro == null || _operacaoDespesa != null || _lendoFinanceiro) return;
            try
            {
                var dados = DadosDespesa(_financeiro, IdFinanceiro(DespesaLoja), DespesaDia.SelectedDate,
                    IdFinanceiro(DespesaCategoria), DespesaDescricao.Text, DespesaValor.Text);
                string destino = dados["lojaId"]!.Type == JTokenType.Null ? "Gasto geral da rede" :
                    (string)_financeiro["lojas"]!.First(l => (string?)l["id"] == (string?)dados["lojaId"])["nome"]!;
                ConfirmarDespesa("LANCAR", dados,
                    $"Lançar {FormatBRL((long)dados["valor"]!)} em {destino}?\n\n{DespesaDia.SelectedDate:dd/MM/yyyy} · {NomeCategoria(dados)}\n{dados["descricao"]}");
            }
            catch (FormatException erro) { AvisoFinanceiro(erro.Message, true); }
        }

        private void DespesaAbrirCancelamento_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo || _financeiro == null || _operacaoDespesa != null) return;
            var id = (string)((Button)sender).Tag;
            var despesa = _financeiro["despesas"]!.FirstOrDefault(d => (string?)d["id"] == id && (bool?)d["cancelada"] == false);
            if (despesa == null) return;
            _despesaCancelar = despesa;
            DespesaMotivo.Clear();
            DespesaCancelarDetalhe.Text = $"{despesa["loja"]} · {DiaFinanceiro(despesa["dia"]):dd/MM/yyyy} · {NomeCategoria(despesa)}\n" +
                $"{despesa["descricao"]} · {FormatBRL((long)despesa["valor"]!)}";
            FinanceiroLancamento.Visibility = Visibility.Collapsed;
            FinanceiroCancelamento.Visibility = Visibility.Visible;
            FinanceiroPagina.ScrollToTop();
            DespesaMotivo.Focus();
        }

        private void DespesaVoltar_Click(object sender, RoutedEventArgs e) => FecharCancelamento();

        private void FecharCancelamento()
        {
            _despesaCancelar = null;
            FinanceiroCancelamento.Visibility = Visibility.Collapsed;
            FinanceiroLancamento.Visibility = Visibility.Visible;
            DespesaMotivo.Clear();
        }

        private void DespesaCancelar_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo || _despesaCancelar == null || _operacaoDespesa != null || _lendoFinanceiro) return;
            try
            {
                var dados = new JObject { ["id"] = _despesaCancelar["id"], ["motivo"] = TextoDespesa(DespesaMotivo.Text) };
                ConfirmarDespesa("CANCELAR", dados,
                    $"Cancelar esta despesa? Ela sairá do resultado e ficará no histórico.\n\n{DespesaCancelarDetalhe.Text}\nMotivo · {dados["motivo"]}");
            }
            catch (FormatException erro) { AvisoFinanceiro(erro.Message, true); }
        }

        private void ConfirmarDespesa(string acao, JObject dados, string mensagem)
        {
            if (MessageBox.Show(this, mensagem, "Confirmar despesa", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _operacaoDespesa = new JObject
            {
                ["p_operacao"] = Guid.NewGuid().ToString("D"), ["p_acao"] = acao, ["p_dados"] = dados
            };
            _ = SalvarDespesa();
        }

        private static bool DespesaConfirmada(JObject resposta, JObject pedido)
        {
            var id = (string?)pedido["p_acao"] == "LANCAR" ? pedido["p_operacao"] : pedido["p_dados"]!["id"];
            return resposta["error"] == null && resposta["success"]?.Type == JTokenType.Boolean && (bool)resposta["success"]! &&
                (string?)resposta["acao"] == (string?)pedido["p_acao"] &&
                (string?)resposta["operacao"] == (string?)pedido["p_operacao"] && (string?)resposta["id"] == (string?)id;
        }

        private void FinanceiroRepetir_Click(object sender, RoutedEventArgs e) => _ = SalvarDespesa();

        private static (DateTime De, DateTime Ate) IntervaloAposDespesa(DateTime de, DateTime ate, DateTime competencia) =>
            competencia < de || competencia > ate ? (competencia, competencia) : (de, ate);

        private async Task SalvarDespesa()
        {
            if (!DonoAtivo || _enviandoDespesa || _operacaoDespesa == null) return;
            _enviandoDespesa = true;
            FinanceiroConsulta.IsEnabled = FinanceiroSecoes.IsEnabled = FinanceiroFiltroLoja.IsEnabled = false;
            FinanceiroRepetir.Visibility = Visibility.Collapsed;
            AvisoFinanceiro("Aguardando confirmação…");
            try
            {
                var resposta = await RpcProducao("salvar_despesa", _operacaoDespesa);
                if (!DonoAtivo) return;
                if (resposta["error"]?.Type == JTokenType.String)
                {
                    string erro = (string)resposta["error"]!;
                    _operacaoDespesa = null;
                    FinanceiroConsulta.IsEnabled = true;
                    if (erro is "forbidden" or "invalid_credentials") FinanceiroSecoes.Visibility = Visibility.Collapsed;
                    else FinanceiroFiltroLoja.IsEnabled = FinanceiroSecoes.IsEnabled = true;
                    AvisoFinanceiro(ErroFinanceiro(erro), true);
                    return;
                }
                if (!DespesaConfirmada(resposta, _operacaoDespesa)) throw new InvalidDataException();
                var pedido = _operacaoDespesa;
                _operacaoDespesa = null;
                _enviandoDespesa = false;
                // Voltar ao intervalo realmente consultado, mesmo que o dono tenha digitado
                // outras datas sem clicar em Atualizar. Abrir o dia se ele ficou de fora.
                var de = DiaFinanceiro(_financeiro!["inicio"]);
                var ate = DiaFinanceiro(_financeiro["fim"]);
                string confirmacao = "Despesa cancelada. ";
                if ((string?)pedido["p_acao"] == "LANCAR")
                {
                    var dados = pedido["p_dados"]!;
                    DateTime dia = DiaFinanceiro(dados["dia"]);
                    (de, ate) = IntervaloAposDespesa(de, ate, dia);
                    if (LojaFinanceira != "") _abrirLojaFinanceira = (string?)dados["lojaId"] ?? "";
                    confirmacao = $"Despesa de {FormatBRL((long)dados["valor"]!)} lançada em {dia:dd/MM/yyyy}. ";
                    DespesaDescricao.Clear();
                    DespesaValor.Clear();
                    DespesaCategoria.SelectedIndex = DespesaFiltroCategoria.SelectedIndex = 0;
                }
                FinanceiroInicio.SelectedDate = de;
                FinanceiroFim.SelectedDate = ate;
                await ConsultarFinanceiro(confirmacao);
            }
            catch
            {
                if (!DonoAtivo) return;
                if (_operacaoDespesa == null)
                {
                    FinanceiroConsulta.IsEnabled = true;
                    AvisoFinanceiro("Operação confirmada. Atualize o histórico para conferir.");
                    return;
                }
                AvisoFinanceiro("Sem confirmação. Tente novamente para verificar a mesma operação sem duplicá-la.", true);
                FinanceiroRepetir.Visibility = Visibility.Visible;
            }
            finally { _enviandoDespesa = false; }
        }
    }
}
