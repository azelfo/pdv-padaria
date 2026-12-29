using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using PdvPadaria.Services;

namespace PdvPadaria
{
    public partial class MainWindow
    {
        private static readonly CultureInfo PtCustos = CultureInfo.GetCultureInfo("pt-BR");
        private bool _lendoCustos, _salvandoCustos;
        private JObject? _painelCustos, _operacaoCustos;
        private readonly ObservableCollection<ItemDaFicha> _itensDaFicha = new ObservableCollection<ItemDaFicha>();

        private sealed class ItemDaFicha
        {
            public JToken Ingrediente { get; set; } = null!;
            public string Id => (string)Ingrediente["id"]!;
            public string Nome => (string)Ingrediente["nome"]!;
            public string Unidade => (string)Ingrediente["unidade"]!;
            public string Quantidade { get; set; } = "";
            public string PrecoUnitario => PrecoPorMedida(Ingrediente);
        }

        private bool PodeSairDosCustos()
        {
            if (_salvandoCustos)
            {
                MessageBox.Show(this, "Aguarde a confirmação do cadastro antes de sair.", "Custos");
                return false;
            }
            return _operacaoCustos == null || MessageBox.Show(this,
                "Cadastro sem confirmação. Se sair, confira o que foi salvo antes de repetir. Sair mesmo assim?",
                "Custos", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private void AvisoCustos(string texto, bool erro = false)
        {
            CustosAviso.Text = texto;
            CustosAviso.Foreground = erro ? AppColors.Danger : AppColors.TextPrimary;
        }

        private static string ErroCustos(string codigo) => codigo switch
        {
            "invalid_period" => "Escolha até 93 dias, sem incluir datas futuras.",
            "invalid_credentials" or "forbidden" => "Acesso recusado. Entre novamente como proprietário.",
            "duplicate_name" => "Ingrediente já cadastrado. Selecione o nome para atualizar o preço.",
            "stale_version" => "O cadastro mudou. Atualize e confira a versão mais recente.",
            "ingredient_not_found" or "product_not_found" => "Produto ou ingrediente indisponível. Atualize o cadastro.",
            "invalid_cost" => "O custo de cada lote deve ficar entre R$ 0,01 e R$ 1.000.000,00.",
            "invalid_payload" => "Confira unidades, quantidades e valores antes de salvar.",
            "operation_conflict" => "Operação em conflito. Atualize para conferir o cadastro.",
            _ => "Custos indisponíveis. Tente atualizar novamente."
        };

        private void Custos_Loaded(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo || _painelCustos != null) return;
            CustosFichaItens.ItemsSource = _itensDaFicha;
            _ = ConsultarCustos();
        }

        private void CustosAtualizar_Click(object sender, RoutedEventArgs e) => _ = ConsultarCustos();

        private static JObject PeriodoCustos(DateTime inicio, DateTime fim)
        {
            if (inicio > fim || (fim - inicio).TotalDays >= 93) throw new FormatException(ErroCustos("invalid_period"));
            return new JObject
            {
                ["p_inicio"] = inicio.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["p_fim"] = fim.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
        }

        private static bool CadastrosCustosValidos(JArray ingredientes, JArray produtos)
        {
            var ids = new HashSet<string>();
            foreach (var i in ingredientes)
            {
                if (string.IsNullOrWhiteSpace((string?)i["id"]) || !ids.Add((string)i["id"]!) ||
                    string.IsNullOrWhiteSpace((string?)i["nome"]) || (string?)i["unidade"] is not ("KG" or "L" or "UN") ||
                    (int?)i["versao"] is not > 0 || (decimal?)i["embalagem"] is not (>= 0.001m and <= 1000000m) ||
                    (int?)i["preco"] is not (>= 1 and <= 100000000)) return false;
            }
            foreach (var p in produtos)
            {
                if (string.IsNullOrWhiteSpace((string?)p["id"]) || string.IsNullOrWhiteSpace((string?)p["nome"]) ||
                    string.IsNullOrWhiteSpace((string?)p["unidade"]) || (long?)p["precoVenda"] == null) return false;
                if (p["ficha"]?.Type == JTokenType.Null) continue;
                if (p["ficha"] is not JObject ficha || (int?)ficha["versao"] is not > 0 ||
                    (decimal?)ficha["rendimento"] is not > 0 || (int?)ficha["extras"] is not >= 0 ||
                    (long?)ficha["custoLote"] is not > 0 || (long?)ficha["custoUnitario"] is not >= 0 ||
                    ficha["itens"] is not JArray itens || itens.Count is < 1 or > 50 ||
                    itens.Any(i => !ids.Contains((string)i["ingredienteId"]!) || (decimal?)i["quantidade"] is not > 0))
                    return false;
            }
            return true;
        }

        private static bool MovimentosCustosValidos(JArray resultados, JArray consumo)
        {
            bool Numero(JToken? valor) => valor?.Type is JTokenType.Float or JTokenType.Integer;
            bool Centavos(JToken? valor) => Numero(valor) && (decimal)valor! % 1 == 0;
            bool Referencias(JToken l) => !string.IsNullOrWhiteSpace((string?)l["lojaId"]) &&
                !string.IsNullOrWhiteSpace((string?)l["produtoId"]) && !string.IsNullOrWhiteSpace((string?)l["unidade"]);
            string[] quantidades = { "produzido", "vendido", "perdido", "producaoSemFicha", "vendaSemFicha", "perdaSemFicha" };
            string[] custos = { "custoProducao", "custoVendido", "custoPerda", "lucro" };
            return resultados.All(l => Referencias(l) && Centavos(l["receita"]) && quantidades.All(c => Numero(l[c])) &&
                       custos.All(c => l[c]?.Type == JTokenType.Null || Centavos(l[c]))) &&
                consumo.All(l => Referencias(l) && !string.IsNullOrWhiteSpace((string?)l["ingredienteId"]) &&
                       Numero(l["quantidade"]) && Centavos(l["custo"]));
        }

        private async Task ConsultarCustos(string confirmacao = "")
        {
            if (!DonoAtivo || _lendoCustos || _operacaoCustos != null) return;
            _lendoCustos = true;
            CustosPeriodo.IsEnabled = false;
            CustosRepetir.Visibility = Visibility.Collapsed;
            try
            {
                var periodo = new JObject();
                if (CustosInicio.SelectedDate != null || CustosFim.SelectedDate != null || _painelCustos != null)
                {
                    if (!(CustosInicio.SelectedDate is DateTime de) || !(CustosFim.SelectedDate is DateTime ate))
                        throw new FormatException(ErroCustos("invalid_period"));
                    periodo = PeriodoCustos(de, ate);
                }
                CustosSecoes.Visibility = Visibility.Collapsed;
                AvisoCustos(confirmacao + "Consultando custos…");
                var painel = await RpcProducao("get_custos_producao", periodo);
                if (!DonoAtivo) return;
                if (painel["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, painel))
                {
                    AvisoCustos(confirmacao + ErroCustos((string?)painel["error"] ?? "forbidden"), true);
                    return;
                }
                if (painel["produtos"] is not JArray produtos || painel["ingredientes"] is not JArray ingredientes ||
                    !CadastrosCustosValidos(ingredientes, produtos) ||
                    painel["lojas"] is not JArray || painel["consumo"] is not JArray consumo || painel["resultados"] is not JArray resultados ||
                    !MovimentosCustosValidos(resultados, consumo) ||
                    (periodo.Count > 0 && ((string?)painel["inicio"] != (string?)periodo["p_inicio"] ||
                                          (string?)painel["fim"] != (string?)periodo["p_fim"]))) throw new InvalidDataException();
                DateTime Data(string chave) => DateTime.ParseExact((string)painel[chave]!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var inicio = Data("inicio");
                var fim = Data("fim");
                CustosInicio.DisplayDateEnd = CustosFim.DisplayDateEnd = Data("hoje");
                CustosInicio.SelectedDate = inicio;
                CustosFim.SelectedDate = fim;
                var anterior = SelecionadoCustos("produtos", CustosFichaProduto);
                bool primeira = _painelCustos == null;
                _painelCustos = painel;
                PreencherCustos(primeira, anterior);
                CustosSecoes.IsEnabled = true;
                CustosSecoes.Visibility = Visibility.Visible;
                AvisoCustos($"{confirmacao}Resultados de {inicio:dd/MM/yyyy} a {fim:dd/MM/yyyy} · Brasília · Preços e fichas atuais");
            }
            catch (FormatException) when (CustosSecoes.Visibility == Visibility.Visible)
            {
                AvisoCustos(confirmacao + ErroCustos("invalid_period"), true);
            }
            catch
            {
                if (DonoAtivo) AvisoCustos(confirmacao + "Não foi possível consultar os custos. Confira a conexão e atualize.", true);
            }
            finally
            {
                _lendoCustos = false;
                CustosPeriodo.IsEnabled = true;
            }
        }

        private static void OpcoesCustos(ComboBox caixa, IEnumerable<(string Id, string Nome)> valores, string primeira)
        {
            var anterior = (string?)caixa.SelectedValue;
            var lista = valores.OrderBy(v => v.Nome).Select(v => new { v.Id, v.Nome }).ToList();
            lista.Insert(0, new { Id = "", Nome = primeira });
            caixa.ItemsSource = lista;
            caixa.SelectedValue = anterior ?? "";
            if (caixa.SelectedIndex < 0) caixa.SelectedIndex = 0;
        }

        private JToken? SelecionadoCustos(string conjunto, ComboBox caixa) =>
            _painelCustos?[conjunto]?.FirstOrDefault(i => (string?)i["id"] == (string?)caixa.SelectedValue);

        private static int VersaoFicha(JToken produto) =>
            (int?)produto["versaoFicha"] ?? (int?)(produto["ficha"] as JObject)?["versao"] ?? 0;

        private void PreencherCustos(bool primeira, JToken? anterior)
        {
            var ingredientes = (JArray)_painelCustos!["ingredientes"]!;
            var produtos = (JArray)_painelCustos["produtos"]!;
            var opcoes = ingredientes.Select(i => ((string)i["id"]!, $"{i["nome"]} · {i["unidade"]}")).ToList();
            OpcoesCustos(CustosIngrediente, opcoes, "Cadastrar ingrediente");
            OpcoesCustos(CustosFichaIngrediente, opcoes, ingredientes.Count == 0 ? "Cadastre o primeiro ingrediente" : "Selecione o ingrediente");
            OpcoesCustos(CustosFichaProduto, produtos.Select(p => ((string)p["id"]!,
                $"{p["nome"]} · {p["unidade"]} · {(p["ficha"] is JObject ? "Com ficha" : "Sem ficha")}")), "Selecione o produto");
            CustosListaTitulo.Text = ingredientes.Count == 0 ? "Cadastre os ingredientes antes de montar a primeira ficha." : "Ingredientes cadastrados";
            CustosIngredientesLista.ItemsSource = ingredientes.Select(i => new
            {
                Id = (string)i["id"]!, Nome = (string)i["nome"]!,
                Detalhe = $"{Medida((decimal)i["embalagem"]!, (string)i["unidade"]!)} por {FormatBRL((long)i["preco"]!)}   ·   {PrecoPorMedida(i)}"
            }).ToList();
            ExibirIngrediente();
            var produto = SelecionadoCustos("produtos", CustosFichaProduto);
            // Cadastrar um ingrediente no meio da montagem preserva o rascunho da mesma ficha.
            bool preservar = anterior != null && produto != null && (string?)produto["id"] == (string?)anterior["id"] &&
                (string?)produto["unidade"] == (string?)anterior["unidade"] && VersaoFicha(produto) == VersaoFicha(anterior) &&
                _itensDaFicha.All(item => ingredientes.Any(i => (string?)i["id"] == item.Id));
            ExibirFicha(preservar);
            OpcoesCustos(CustosFiltroLoja, _painelCustos["lojas"]!.Select(l => ((string)l["id"]!, (string)l["nome"]!)), "Todas as lojas");
            var mov = _painelCustos["resultados"]!.Concat(_painelCustos["consumo"]!);
            var opcoesProduto = produtos.Select(p => (Id: (string)p["id"]!, Nome: (string)p["nome"]!))
                .Concat(mov.Select(l => (Id: (string)l["produtoId"]!, Nome: (string)l["produto"]!)));
            OpcoesCustos(CustosFiltroProduto, opcoesProduto.GroupBy(p => p.Id).Select(g => g.First()), "Todos os produtos");
            ExibirResultadoCustos();
            if (primeira) CustosSecoes.SelectedIndex = ingredientes.Count == 0 ? 0 : produtos.Any(p => p["ficha"] is JObject) ? 2 : 1;
        }

        private static decimal QuantidadeCusto(string texto, bool inteira = false)
        {
            try { return LerMedida(texto, inteira ? "UN" : "KG", false); }
            catch (FormatException)
            {
                throw new FormatException(inteira ? "Use um rendimento inteiro entre 1 e 1000000."
                    : "Informe de 0,001 a 1000000, com até três casas decimais.");
            }
        }

        private static int ValorCusto(string texto, bool extra)
        {
            if (extra && string.IsNullOrWhiteSpace(texto)) return 0;
            if (!MoneyInput.TentarLerCentavos(texto, out int valor) || valor > 100000000 || (!extra && valor == 0))
                throw new FormatException(extra ? "Informe os extras em reais, com até duas casas decimais."
                    : "Informe um preço entre R$ 0,01 e R$ 1.000.000,00.");
            return valor;
        }

        private static string PrecoPorMedida(JToken ingrediente) =>
            ((decimal)ingrediente["preco"]! / (decimal)ingrediente["embalagem"]! / 100m).ToString("C4", PtCustos) +
            " por " + ingrediente["unidade"];

        private void CustosIngrediente_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_lendoCustos && DonoAtivo) ExibirIngrediente();
        }

        private void CustosAtualizarPreco_Click(object sender, RoutedEventArgs e)
        {
            CustosIngrediente.SelectedValue = ((Button)sender).Tag;
            // No .NET Framework o SelectionChanged pode ocorrer antes de SelectedValue mudar.
            ExibirIngrediente();
            CustosIngredientesPagina.ScrollToTop();
            CustosPreco.Focus();
            CustosPreco.SelectAll();
        }

        private void ExibirIngrediente()
        {
            var atual = SelecionadoCustos("ingredientes", CustosIngrediente);
            CustosNome.IsEnabled = CustosUnidade.IsEnabled = atual == null;
            CustosNome.Text = (string?)atual?["nome"] ?? "";
            CustosUnidade.SelectedValue = (string?)atual?["unidade"] ?? "KG";
            CustosEmbalagem.Text = ((decimal?)atual?["embalagem"])?.ToString("0.###", PtCustos) ?? "";
            CustosPreco.Text = ((decimal?)atual?["preco"] / 100m)?.ToString("F2", PtCustos) ?? "";
            CustosSalvarIngrediente.Content = atual == null ? "Cadastrar ingrediente" : "Salvar novo preço";
            AtualizarPrecoUnitario();
        }

        private void CustosPreco_Changed(object sender, RoutedEventArgs e)
        {
            if (!_lendoCustos && _painelCustos != null) AtualizarPrecoUnitario();
        }

        private void AtualizarPrecoUnitario()
        {
            try
            {
                decimal embalagem = QuantidadeCusto(CustosEmbalagem.Text);
                int preco = ValorCusto(CustosPreco.Text, false);
                CustosPrecoUnitario.Text = (preco / embalagem / 100m).ToString("C4", PtCustos) + " por " + CustosUnidade.SelectedValue;
            }
            catch (FormatException erro)
            {
                CustosPrecoUnitario.Text = CustosEmbalagem.Text == "" ? "Preencha a embalagem para ver o custo por medida." : erro.Message;
            }
        }

        private static JObject DadosIngrediente(JToken? atual, string nome, string unidade, string embalagem, string preco)
        {
            nome = (string?)atual?["nome"] ?? System.Text.RegularExpressions.Regex.Replace(nome.Trim(), @"\s+", " ");
            unidade = (string?)atual?["unidade"] ?? unidade;
            if (nome.Length < 2 || nome.Length > 80 || unidade is not ("KG" or "L" or "UN"))
                throw new FormatException("Informe um nome de 2 a 80 caracteres e uma unidade de compra.");
            return new JObject
            {
                ["id"] = atual?["id"] ?? JValue.CreateNull(), ["versao"] = (int?)atual?["versao"] ?? 0,
                ["nome"] = nome, ["unidade"] = unidade, ["embalagem"] = QuantidadeCusto(embalagem), ["preco"] = ValorCusto(preco, false)
            };
        }

        private void CustosSalvarIngrediente_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var atual = SelecionadoCustos("ingredientes", CustosIngrediente);
                var dados = DadosIngrediente(atual, CustosNome.Text, (string)CustosUnidade.SelectedValue, CustosEmbalagem.Text, CustosPreco.Text);
                string resumo = $"{dados["nome"]} · {Medida((decimal)dados["embalagem"]!, (string)dados["unidade"]!)} por {FormatBRL((long)dados["preco"]!)}";
                if (atual != null) resumo += "\nO novo preço se aplica a todas as fichas a partir de agora.";
                ConfirmarCusto("INGREDIENTE", dados, resumo);
            }
            catch (FormatException erro) { CustosPrecoUnitario.Text = erro.Message; }
        }

        private void CustosFichaProduto_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_lendoCustos && DonoAtivo) ExibirFicha();
        }

        private void ExibirFicha(bool preservar = false)
        {
            var produto = SelecionadoCustos("produtos", CustosFichaProduto);
            var ficha = produto?["ficha"] as JObject;
            CustosFichaIngrediente.SelectedIndex = 0;
            CustosRendimentoRotulo.Text = produto == null ? "Rendimento" : $"Rendimento ({produto["unidade"]})";
            CustosRendimento.IsEnabled = CustosExtras.IsEnabled = CustosFichaIngrediente.IsEnabled = produto != null;
            CustosFichaAtual.Text = produto == null ? "Selecione o produto para consultar ou montar a ficha."
                : $"Venda atual {FormatBRL((long)produto["precoVenda"]!)} por {produto["unidade"]}   ·   " +
                  (ficha == null ? ((int?)produto["versaoFicha"] > 0 ? "A unidade mudou. Refaça a ficha na nova unidade." : "Sem ficha") :
                    $"Ficha atual · Lote {FormatBRL((long)ficha["custoLote"]!)} · Unitário {CustoUnitario((long)ficha["custoUnitario"]!)}");
            if (preservar)
            {
                for (int i = 0; i < _itensDaFicha.Count; i++)
                {
                    var item = _itensDaFicha[i];
                    var atualizado = _painelCustos!["ingredientes"]!.First(v => (string?)v["id"] == item.Id);
                    _itensDaFicha[i] = new ItemDaFicha { Ingrediente = atualizado, Quantidade = item.Quantidade };
                }
                ExibirPreviaFicha();
                return;
            }
            _itensDaFicha.Clear();
            CustosRendimento.Text = ((decimal?)ficha?["rendimento"])?.ToString("0.###", PtCustos) ?? "";
            CustosExtras.Text = (((decimal?)ficha?["extras"] ?? 0) / 100m).ToString("F2", PtCustos);
            if (ficha != null)
            {
                foreach (var item in ficha["itens"]!)
                {
                    var ingrediente = _painelCustos!["ingredientes"]!.First(i => (string?)i["id"] == (string?)item["ingredienteId"]);
                    _itensDaFicha.Add(new ItemDaFicha { Ingrediente = ingrediente, Quantidade = ((decimal)item["quantidade"]!).ToString("0.###", PtCustos) });
                }
            }
            ExibirPreviaFicha();
        }

        private void CustosAdicionar_Click(object sender, RoutedEventArgs e)
        {
            if (CustosFichaProduto.SelectedIndex <= 0) { CustosFichaPrevia.Text = "Selecione um produto."; return; }
            var ingrediente = SelecionadoCustos("ingredientes", CustosFichaIngrediente);
            if (ingrediente == null) { CustosFichaPrevia.Text = "Selecione um ingrediente já cadastrado."; return; }
            if (_itensDaFicha.Any(i => i.Id == (string)ingrediente["id"]!))
            { CustosFichaPrevia.Text = "Esse ingrediente já está no lote. Ajuste a quantidade na lista."; return; }
            if (_itensDaFicha.Count >= 50) { CustosFichaPrevia.Text = "O limite é de 50 ingredientes por lote."; return; }
            _itensDaFicha.Add(new ItemDaFicha { Ingrediente = ingrediente });
            CustosFichaIngrediente.SelectedIndex = 0;
            ExibirPreviaFicha();
        }

        private void CustosRemover_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).DataContext is ItemDaFicha item) _itensDaFicha.Remove(item);
            ExibirPreviaFicha();
        }

        private void CustosItem_Changed(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox campo && campo.DataContext is ItemDaFicha item && campo.IsKeyboardFocusWithin)
            {
                item.Quantidade = campo.Text;
                ExibirPreviaFicha();
            }
        }

        private void CustosFicha_Changed(object sender, TextChangedEventArgs e)
        {
            if (!_lendoCustos && _painelCustos != null) ExibirPreviaFicha();
        }

        private static string CustoUnitario(long valor) => valor == 0 ? "menos de " + FormatBRL(1) : FormatBRL(valor);

        private static JObject DadosFicha(JToken? produto, string rendimento, string extras, IEnumerable<ItemDaFicha> itens, out string previa)
        {
            if (produto == null) throw new FormatException("Selecione um produto para montar a ficha.");
            string unidade = (string)produto["unidade"]!;
            decimal produz = QuantidadeCusto(rendimento, unidade != "KG");
            int adicional = ValorCusto(extras, true);
            decimal lote = adicional;
            var usados = new HashSet<string>();
            var lista = new JArray();
            foreach (var item in itens)
            {
                if (!usados.Add(item.Id) || usados.Count > 50) throw new FormatException("Use até 50 ingredientes distintos.");
                decimal qtd;
                try { qtd = QuantidadeCusto(item.Quantidade); }
                catch (FormatException) { throw new FormatException($"Confira a quantidade de {item.Nome} em {item.Unidade}. Use até três casas decimais."); }
                lote += qtd * (decimal)item.Ingrediente["preco"]! / (decimal)item.Ingrediente["embalagem"]!;
                lista.Add(new JObject
                {
                    ["ingredienteId"] = item.Id, ["quantidade"] = qtd, ["versaoIngrediente"] = (int)item.Ingrediente["versao"]!
                });
            }
            if (lista.Count == 0) throw new FormatException("Adicione os ingredientes do lote.");
            // O preço da embalagem é em centavos. Arredondar só após somar e dividir pelo rendimento.
            long Centavos(decimal valor) => (long)decimal.Round(valor, 0, MidpointRounding.AwayFromZero);
            if (Centavos(lote) < 1 || Centavos(lote) > 100000000) throw new FormatException(ErroCustos("invalid_cost"));
            previa = $"Lote {FormatBRL(Centavos(lote))} · {CustoUnitario(Centavos(lote / produz))} por {unidade}";
            return new JObject
            {
                ["produtoId"] = produto["id"], ["unidade"] = unidade,
                ["versao"] = VersaoFicha(produto),
                ["rendimento"] = produz, ["extras"] = adicional, ["itens"] = lista
            };
        }

        private void ExibirPreviaFicha()
        {
            try
            {
                DadosFicha(SelecionadoCustos("produtos", CustosFichaProduto), CustosRendimento.Text, CustosExtras.Text,
                    _itensDaFicha, out string previa);
                CustosFichaPrevia.Text = previa;
            }
            catch (FormatException erro) { CustosFichaPrevia.Text = erro.Message; }
        }

        private void CustosSalvarFicha_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var produto = SelecionadoCustos("produtos", CustosFichaProduto);
                var dados = DadosFicha(produto, CustosRendimento.Text, CustosExtras.Text, _itensDaFicha, out string previa);
                ConfirmarCusto("FICHA", dados, $"{produto!["nome"]} · Rendimento de {Medida((decimal)dados["rendimento"]!, (string)dados["unidade"]!)}\n{previa}\nA ficha passa a valer a partir de agora.");
            }
            catch (FormatException erro) { CustosFichaPrevia.Text = erro.Message; }
        }

        private void ConfirmarCusto(string acao, JObject dados, string resumo)
        {
            if (!DonoAtivo || _lendoCustos || _operacaoCustos != null) return;
            if (MessageBox.Show(this, resumo, "Confirmar cadastro", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _operacaoCustos = new JObject
            {
                ["p_operacao"] = Guid.NewGuid().ToString("D"), ["p_acao"] = acao, ["p_dados"] = dados
            };
            _ = SalvarCusto();
        }

        private static bool CustoConfirmado(JObject resposta, JObject operacao)
        {
            var dados = operacao["p_dados"]!;
            string? alvo = (string?)dados["produtoId"] ?? (string?)dados["id"];
            string? id = (string?)resposta["id"];
            return resposta["error"] == null && resposta["success"]?.Type == JTokenType.Boolean && (bool)resposta["success"]! &&
                   (string?)resposta["acao"] == (string?)operacao["p_acao"] && !string.IsNullOrWhiteSpace(id) &&
                   (alvo == null || id == alvo) && resposta["versao"]?.Type == JTokenType.Integer &&
                   (int)resposta["versao"]! == (int)dados["versao"]! + 1;
        }

        private void CustosRepetir_Click(object sender, RoutedEventArgs e) => _ = SalvarCusto();

        private async Task SalvarCusto()
        {
            if (!DonoAtivo || _salvandoCustos || _operacaoCustos == null) return;
            _salvandoCustos = true;
            CustosPeriodo.IsEnabled = CustosSecoes.IsEnabled = false;
            CustosRepetir.Visibility = Visibility.Collapsed;
            AvisoCustos("Salvando…");
            try
            {
                var resposta = await RpcProducao("salvar_custo_producao", _operacaoCustos);
                if (!DonoAtivo) return;
                if (resposta["error"]?.Type == JTokenType.String)
                {
                    string erro = (string)resposta["error"]!;
                    _operacaoCustos = null;
                    CustosPeriodo.IsEnabled = true;
                    if (erro is "forbidden" or "invalid_credentials") CustosSecoes.Visibility = Visibility.Collapsed;
                    else if (erro is not ("stale_version" or "operation_conflict")) CustosSecoes.IsEnabled = true;
                    AvisoCustos(ErroCustos(erro), true);
                    return;
                }
                if (!CustoConfirmado(resposta, _operacaoCustos)) throw new InvalidDataException();
                _operacaoCustos = null;
                _salvandoCustos = false;
                await ConsultarCustos((string?)resposta["acao"] == "FICHA" ? "Ficha salva. " : "Ingrediente salvo. ");
            }
            catch
            {
                if (!DonoAtivo) return;
                AvisoCustos("Sem confirmação. Tente novamente para conferir o mesmo cadastro sem duplicá-lo.", true);
                CustosRepetir.Visibility = Visibility.Visible;
            }
            finally { _salvandoCustos = false; }
        }

        private void CustosFiltro_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_lendoCustos && DonoAtivo && _painelCustos != null) ExibirResultadoCustos();
        }

        private static string MedidasDoPeriodo(IEnumerable<JToken> linhas, string campo)
        {
            var totais = linhas.GroupBy(l => (string)l["unidade"]!).Select(g =>
                new { Unidade = g.Key, Quantidade = g.Sum(l => (decimal)l[campo]!) }).ToList();
            return string.Join(" + ", totais.Select(t => Medida(t.Quantidade, t.Unidade)));
        }

        private static object ResultadoDoPeriodo(string nome, List<JToken> linhas)
        {
            // Somente os movimentos com ficha na data do evento têm custo conhecido.
            bool Falta(string campo) => linhas.Any(l => (decimal)l[campo]! > 0);
            long? Total(string campo) => linhas.Any(l => (long?)l[campo] == null) ? null : linhas.Sum(l => (long)l[campo]!);
            string Valor(long? centavos) => centavos.HasValue ? FormatBRL(centavos.Value) : "—";
            long receita = linhas.Sum(l => (long)l["receita"]!);
            var vendido = Falta("vendaSemFicha") ? null : Total("custoVendido");
            var perdido = Falta("perdaSemFicha") ? null : Total("custoPerda");
            var produzido = Falta("producaoSemFicha") ? null : Total("custoProducao");
            var lucro = vendido == null || perdido == null ? null : Total("lucro");
            string margem = receita > 0 && lucro.HasValue ? (100m * lucro.Value / receita).ToString("0.##", PtCustos) + "%" : "—";
            var semFicha = new List<string>();
            string Qtd(string campo) => MedidasDoPeriodo(linhas, campo);
            if (Falta("producaoSemFicha")) semFicha.Add("produção " + Qtd("producaoSemFicha"));
            if (Falta("vendaSemFicha")) semFicha.Add("venda " + Qtd("vendaSemFicha"));
            if (Falta("perdaSemFicha")) semFicha.Add("desperdício " + Qtd("perdaSemFicha"));
            return new
            {
                Nome = nome,
                Resultado = $"Lucro {Valor(lucro)}   ·   Margem {margem}",
                Cor = lucro == null ? AppColors.TextMuted : lucro < 0 ? AppColors.Danger : AppColors.Success,
                Valores = $"Receita {FormatBRL(receita)}   ·   Custo vendido {Valor(vendido)}   ·   Desperdício {Valor(perdido)}",
                Quantidades = $"Produzido {Qtd("produzido")} por {Valor(produzido)}   ·   Vendido {Qtd("vendido")}   ·   Desperdício {Qtd("perdido")}",
                Aviso = "Sem ficha na data do movimento · " + string.Join("   /   ", semFicha),
                TemAviso = semFicha.Count == 0 ? Visibility.Collapsed : Visibility.Visible
            };
        }

        private static List<object> ConsumoDoPeriodo(IEnumerable<JToken> consumo) => consumo
            .GroupBy(i => ((string)i["ingredienteId"]!, (string)i["unidade"]!))
            .OrderBy(g => (string?)g.First()["nome"]).Select(g =>
            {
                decimal quantidade = g.Sum(i => (decimal)i["quantidade"]!);
                return (object)new
                {
                    Nome = (string)g.First()["nome"]!,
                    Quantidade = quantidade > 0 && quantidade < 0.001m ? "< 0,001 " + g.Key.Item2 : Medida(quantidade, g.Key.Item2),
                    Custo = FormatBRL(g.Sum(i => (long)i["custo"]!))
                };
            }).ToList();

        private void ExibirResultadoCustos()
        {
            string loja = (string?)CustosFiltroLoja.SelectedValue ?? "";
            string produto = (string?)CustosFiltroProduto.SelectedValue ?? "";
            bool Inclui(JToken l) => (loja == "" || loja == (string?)l["lojaId"]) &&
                                     (produto == "" || produto == (string?)l["produtoId"]);
            var linhas = _painelCustos!["resultados"]!.Where(Inclui).ToList();
            CustosSemMovimento.Visibility = linhas.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CustosTotal.Visibility = CustosDetalhes.Visibility = linhas.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            CustosTotal.Content = linhas.Count == 0 ? null : ResultadoDoPeriodo("Total selecionado", linhas);
            CustosPorLoja.ItemsSource = linhas.GroupBy(l => (string)l["lojaId"]!).OrderBy(g => (string?)g.First()["loja"])
                .Select(g => ResultadoDoPeriodo((string)g.First()["loja"]!, g.ToList())).ToList();
            CustosPorProduto.ItemsSource = linhas.GroupBy(l => ((string)l["produtoId"]!, (string)l["unidade"]!))
                .OrderBy(g => (string?)g.First()["produto"])
                .Select(g => ResultadoDoPeriodo($"{g.First()["produto"]} · {g.Key.Item2}", g.ToList())).ToList();
            var consumo = _painelCustos["consumo"]!.Where(Inclui).ToList();
            CustosConsumo.ItemsSource = ConsumoDoPeriodo(consumo);
            bool parcial = linhas.Any(l => (decimal)l["producaoSemFicha"]! > 0);
            string resumo = consumo.Count == 0 ? "Nenhum consumo calculado para esta seleção."
                : (parcial ? "Custo parcial dos ingredientes " : "Custo dos ingredientes ") + FormatBRL(consumo.Sum(i => (long)i["custo"]!)) + ".";
            CustosConsumoResumo.Text = $"{resumo} O consumo é estimado pelas fornadas em {_painelCustos["origem"]!["nome"]}, sem baixa de estoque." +
                (parcial ? " As fornadas sem ficha ficaram fora da estimativa." : "");
        }
    }
}
