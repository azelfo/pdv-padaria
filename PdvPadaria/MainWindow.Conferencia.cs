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
        private bool _lendoConferencia, _enviandoConferencia;
        private JObject? _operacaoConferencia;
        private string _diaConferencia = "", _hojeConferencia = "";
        private Dictionary<string, JToken> _lojasConferencia = new Dictionary<string, JToken>();
        private JArray _linhasConferencia = new JArray(), _registrosConferencia = new JArray();
        private bool DonoAtivo => _escopo.Sessao.EhDono && !_escopo.Encerrado && !_encerrandoEmCurso;

        private bool PodeSairDaConferencia()
        {
            if (_enviandoConferencia)
            {
                MessageBox.Show(this, "Aguarde o registro da conferência antes de sair.", "Conferência");
                return false;
            }
            return _operacaoConferencia == null || MessageBox.Show(this,
                "Não houve confirmação. Se sair, confira o histórico antes de repetir a operação. Sair mesmo assim?",
                "Conferência", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private static string ErroConferencia(string erro) => erro switch
        {
            "invalid_credentials" or "forbidden" => "Acesso recusado. Entre novamente como proprietário.",
            "invalid_day" => "Só é possível registrar a conferência de hoje em Brasília.",
            "stale_balance" or "stock_conflict" => "Os dados mudaram. Confira o novo saldo antes de registrar.",
            "invalid_reason" => "Confira o motivo. Para desperdício, use de 3 a 160 caracteres.",
            "invalid_payload" => "Confira o tipo de lançamento e a quantidade.",
            "insufficient_stock" => "O desperdício supera o estoque disponível.",
            "operation_conflict" => "Conflito de registro. Confira o histórico antes de repetir.",
            "store_not_found" or "product_not_found" => "A loja ou o produto não está disponível.",
            _ => "Conferência indisponível. Tente novamente."
        };

        private static bool LinhaConferenciaValida(JToken linha)
        {
            bool Numero(string campo) => linha[campo]?.Type is JTokenType.Integer or JTokenType.Float;
            bool Opcional(string campo) => linha[campo]?.Type == JTokenType.Null || Numero(campo);
            bool Texto(string campo) => !string.IsNullOrWhiteSpace((string?)linha[campo]);
            return Texto("lojaId") && Texto("produtoId") && Texto("produto") && Texto("unidade") && Texto("revisao") &&
                   linha["ativo"]?.Type == JTokenType.Boolean && linha["desatualizada"]?.Type == JTokenType.Boolean &&
                   Numero("enviado") && Numero("produzido") && Numero("expedido") && Numero("reposicao") &&
                   Numero("vendido") && Numero("desperdicio") && Opcional("inicial") && Opcional("saldoAtual") &&
                   Opcional("esperado") && Opcional("sobra") && Opcional("diferenca") &&
                   (!Numero("diferenca") || (Numero("sobra") && Numero("esperado") && !(bool)linha["desatualizada"]!));
        }

        private void AvisoConferencia(string texto, bool erro = false)
        {
            ConferenciaAviso.Foreground = erro ? AppColors.Danger : AppColors.TextPrimary;
            ConferenciaAviso.Text = texto;
        }

        private void Conferencia_Loaded(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo) return;
            if (_abrirLojaConferencia != null) ConferenciaHoje_Click(sender, e);
            else if (ConferenciaDia.SelectedDate == null) ConferenciaDia.SelectedDate = HojeProducao;
            else _ = ConsultarConferencia();
        }

        private void ConferenciaDia_Changed(object sender, SelectionChangedEventArgs e) => _ = ConsultarConferencia();
        private void ConferenciaAtualizar_Click(object sender, RoutedEventArgs e) => _ = ConsultarConferencia();
        private void ConferenciaHoje_Click(object sender, RoutedEventArgs e)
        {
            var hoje = HojeProducao;
            ConferenciaDia.DisplayDateEnd = hoje;
            if (ConferenciaDia.SelectedDate == hoje) _ = ConsultarConferencia();
            else ConferenciaDia.SelectedDate = hoje;
        }

        private async Task ConsultarConferencia(string confirmacao = "")
        {
            if (!DonoAtivo || _lendoConferencia || _operacaoConferencia != null) return;
            _lendoConferencia = true;
            ConferenciaConsulta.IsEnabled = false;
            ConferenciaRepetir.Visibility = ConferenciaDados.Visibility = Visibility.Collapsed;
            AvisoConferencia(confirmacao + "Consultando…");
            try
            {
                if (!(ConferenciaDia.SelectedDate is DateTime data))
                {
                    AvisoConferencia("Selecione a data da conferência.", true);
                    return;
                }
                string dia = data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var resultado = await RpcProducao("get_conferencia_lojas", new JObject { ["p_dia"] = dia });
                if (!DonoAtivo) return;
                if (resultado["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, resultado))
                {
                    AvisoConferencia(confirmacao + ErroConferencia((string?)resultado["error"] ?? "forbidden"), true);
                    return;
                }
                if ((string?)resultado["dia"] != dia || !DateTime.TryParseExact((string?)resultado["hoje"], "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var hoje) || !(resultado["lojas"] is JArray lojas) ||
                    !(resultado["linhas"] is JArray linhas) || !(resultado["registros"] is JArray registros) ||
                    !linhas.All(LinhaConferenciaValida)) throw new InvalidDataException();

                _diaConferencia = dia;
                _hojeConferencia = (string)resultado["hoje"]!;
                ConferenciaDia.DisplayDateEnd = hoje;
                _lojasConferencia = lojas.ToDictionary(l => (string)l["id"]!);
                _linhasConferencia = linhas;
                _registrosConferencia = registros;
                void Opcoes(ComboBox caixa, string todos, IEnumerable<(string Id, string Nome)> valores)
                {
                    string? anterior = caixa.SelectedValue as string;
                    var lista = valores.OrderBy(v => v.Nome).Select(v => new { v.Id, v.Nome }).ToList();
                    lista.Insert(0, new { Id = "", Nome = todos });
                    caixa.ItemsSource = lista;
                    caixa.SelectedValue = anterior ?? "";
                    if (caixa.SelectedIndex < 0) caixa.SelectedIndex = 0;
                }
                Opcoes(ConferenciaLoja, "Todas as lojas", lojas.Select(l => ((string)l["id"]!, (string)l["nome"]!)));
                Opcoes(ConferenciaProduto, "Todos os produtos", linhas.GroupBy(l => (string)l["produtoId"]!)
                    .Select(g => (g.Key, (string)g.First()["produto"]!)));
                if (_abrirLojaConferencia != null)
                {
                    ConferenciaLoja.SelectedValue = _abrirLojaConferencia;
                    if (ConferenciaLoja.SelectedIndex < 0) ConferenciaLoja.SelectedIndex = 0;
                    ConferenciaProduto.SelectedIndex = 0;
                    _abrirLojaConferencia = null;
                    ConferenciaPagina.ScrollToTop();
                }
                ExibirConferencia();
                ConferenciaDados.IsEnabled = true;
                ConferenciaDados.Visibility = Visibility.Visible;
                AvisoConferencia(confirmacao + (dia == _hojeConferencia
                    ? $"Conferência de {data:dd/MM/yyyy} · Atualizada às {DateTime.UtcNow.AddHours(-3):HH:mm}"
                    : $"Consulta de {data:dd/MM/yyyy} · Novos registros estão disponíveis em Hoje."));
            }
            catch
            {
                if (DonoAtivo) AvisoConferencia(confirmacao + "Não foi possível consultar. Verifique a conexão e atualize.", true);
            }
            finally
            {
                _lendoConferencia = false;
                if (ConferenciaDados.Visibility != Visibility.Visible)
                {
                    ConferenciaLoja.ItemsSource = ConferenciaProduto.ItemsSource = null;
                    _lojasConferencia.Clear();
                    _linhasConferencia = new JArray();
                    _registrosConferencia = new JArray();
                }
                ConferenciaConsulta.IsEnabled = true;
            }
        }

        private static string SinalConferencia(JToken loja) => (string?)loja["sincronizacao"] switch
        {
            "EM_DIA" => "",
            "PENDENTE" => "Sincronização pendente. Podem faltar vendas.",
            "SEM_SINAL" => "Caixa sem sinal. Podem faltar vendas.",
            _ => "Sem monitoramento do caixa. Verifique se todas as vendas chegaram."
        };

        private static int PrioridadeConferencia(JToken linha)
        {
            bool Tem(string campo) => ((decimal?)linha[campo] ?? 0) != 0;
            if (Tem("diferenca") || (bool)linha["desatualizada"]!) return 3;
            if (Tem("enviado") || Tem("vendido") || Tem("desperdicio") || Tem("produzido") ||
                Tem("expedido") || Tem("reposicao")) return 2;
            if (Tem("saldoAtual") || Tem("inicial") || Tem("esperado") || Tem("sobra")) return 1;
            return 0;
        }

        private sealed class ResumoConferencia
        {
            public JToken? Linha { get; set; }
            public string Nome { get; set; } = "";
            public string Enviado { get; set; } = "";
            public string Vendido { get; set; } = "";
            public string Perda { get; set; } = "";
            public string Sobra { get; set; } = "";
            public string Esperado { get; set; } = "";
            public string Diferenca { get; set; } = "";
            public string Detalhes { get; set; } = "";
            public string Alerta { get; set; } = "";
            public System.Windows.Media.Brush Cor { get; set; } = AppColors.TextMuted;
        }

        // O esperado vem do servidor. Uma contagem de base no meio do dia muda a janela
        // do cálculo, enquanto vendas, remessas e ajustes abrangem o dia inteiro.
        private static ResumoConferencia ResumirConferencia(string nome, List<JToken> linhas, bool individual, string sinal)
        {
            var primeira = linhas[0];
            string unidade = (string)primeira["unidade"]!;
            string Total(string campo)
            {
                if (linhas.Any(l => l[campo] == null || l[campo]!.Type == JTokenType.Null)) return "—";
                return linhas.Sum(l => (decimal)l[campo]!).ToString("0.###", CultureInfo.GetCultureInfo("pt-BR"));
            }
            int antigas = linhas.Count(l => (bool)l["desatualizada"]!);
            int faltam = linhas.Count(l => (decimal?)l["sobra"] == null);
            int semBase = linhas.Count(l => (decimal?)l["esperado"] == null);
            var avisos = new List<string>();
            if (sinal.Length > 0) avisos.Add(sinal);
            if (antigas > 0) avisos.Add(individual ? "Movimento após a contagem. Conte novamente." : $"Recontar {antigas}");
            if (faltam > 0) avisos.Add(individual ? "Sem contagem" : $"Sem contagem · {faltam}");
            if (semBase > 0) avisos.Add(individual ? "Sem base para calcular o esperado" : $"Sem base · {semBase}");
            if (individual && !(bool)primeira["ativo"]!) avisos.Add("Produto inativo");
            string inicio = "Abertura";
            if (linhas.Any(l => (DateTimeOffset?)l["baseEm"] != null))
                inicio = individual ? "Base às " + HoraConferencia(primeira["baseEm"]!) + " · saldo" : "Bases e aberturas";
            var diferenca = antigas + faltam + semBase == 0 ? Total("diferenca") : "—";
            if (!individual)
            {
                var validas = linhas.Where(l => !(bool)l["desatualizada"]! && (decimal?)l["diferenca"] != null).ToList();
                decimal falta = -validas.Sum(l => Math.Min(0, (decimal)l["diferenca"]!));
                decimal excesso = validas.Sum(l => Math.Max(0, (decimal)l["diferenca"]!));
                bool parcial = validas.Count < linhas.Count;
                if (validas.Count > 0 && (parcial || falta > 0 || excesso > 0))
                {
                    string baseTotal = parcial ? $"Parcial · {validas.Count} de {linhas.Count} produtos" : "Conferidos";
                    string sobra = Medida(validas.Sum(l => (decimal)l["sobra"]!), unidade);
                    avisos.Insert(0, $"{baseTotal} · Sobra {sobra} · Faltam {Medida(falta, unidade)} · A mais {Medida(excesso, unidade)}");
                    if (parcial || (falta > 0 && excesso > 0)) diferenca = parcial ? "Parcial" : "Diverge";
                }
            }
            string saldo = individual && (decimal?)primeira["saldoAtual"] != null ? "   ·   Saldo atual " + Total("saldoAtual") : "";
            return new ResumoConferencia
            {
                Nome = nome + " · " + unidade, Linha = individual ? primeira : null,
                Enviado = Total("enviado"), Vendido = Total("vendido"), Perda = Total("desperdicio"),
                Sobra = antigas > 0 && !individual ? "—" : Total("sobra"), Esperado = Total("esperado"),
                Diferenca = diferenca,
                Cor = diferenca == "—" ? AppColors.TextMuted : diferenca == "0" ? AppColors.Success : AppColors.Accent,
                Detalhes = $"{inicio} {Total("inicial")}   ·   Produzido {Total("produzido")}   ·   Expedido {Total("expedido")}   ·   Outros ajustes {Total("reposicao")}{saldo}",
                Alerta = string.Join("   /   ", avisos)
            };
        }

        private static string HoraConferencia(JToken data) =>
            ((DateTimeOffset)data).ToOffset(TimeSpan.FromHours(-3)).ToString("HH:mm");

        private void ConferenciaFiltro_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_lendoConferencia && ConferenciaDados.Visibility == Visibility.Visible && DonoAtivo &&
                _operacaoConferencia == null) ExibirConferencia();
        }

        private void ExibirConferencia()
        {
            string loja = (string?)ConferenciaLoja.SelectedValue ?? "";
            string produto = (string?)ConferenciaProduto.SelectedValue ?? "";
            bool Inclui(JToken l) => (loja == "" || (string?)l["lojaId"] == loja) &&
                                     (produto == "" || (string?)l["produtoId"] == produto);
            var linhas = _linhasConferencia.Where(Inclui).ToList();
            string Nome(JToken l) => (string)_lojasConferencia[(string)l["lojaId"]!]["nome"]!;
            var totais = new List<ResumoConferencia>();
            foreach (var unidade in linhas.GroupBy(l => (string)l["unidade"]!))
            {
                var grupos = unidade.GroupBy(l => (string)l["lojaId"]!).OrderBy(g => Nome(g.First())).ToList();
                if (grupos.Count > 1) totais.Add(ResumirConferencia("Total da rede", unidade.ToList(), false, ""));
                foreach (var grupo in grupos)
                {
                    var dados = _lojasConferencia[grupo.Key];
                    string nome = Nome(grupo.First()) + ((bool)dados["origem"]! ? " (origem)" : "");
                    totais.Add(ResumirConferencia(nome, grupo.ToList(), false, SinalConferencia(dados)));
                }
            }
            ConferenciaTotais.ItemsSource = totais;
            ConferenciaTitulo.Text = linhas.Count == 0 ? "Nenhum produto para os filtros selecionados."
                : _diaConferencia == _hojeConferencia ? "Selecione um produto da loja para conferir" : "Movimento por produto";
            ConferenciaItens.ItemsSource = linhas.OrderByDescending(PrioridadeConferencia).ThenBy(Nome).ThenBy(l => (string?)l["produto"])
                .Select(l => ResumirConferencia($"{l["produto"]} · {Nome(l)}", new List<JToken> { l }, true, "")).ToList();
            if (linhas.Count == 1) ConferenciaItens.SelectedIndex = 0;
            var produtos = linhas.ToDictionary(l => ((string)l["lojaId"]!, (string)l["produtoId"]!));
            var historico = _registrosConferencia.Where(Inclui).OrderByDescending(r => (DateTimeOffset)r["criadoEm"]!).Select(r =>
            {
                produtos.TryGetValue(((string)r["lojaId"]!, (string)r["produtoId"]!), out var p);
                string unidade = (string?)r["unidade"] ?? (string?)p?["unidade"] ?? "";
                string acao = (string?)r["acao"] == "PERDA" ? "Desperdício" : "Sobra física";
                string motivo = (string?)r["motivo"] ?? "";
                return new
                {
                    Registro = $"{HoraConferencia(r["criadoEm"]!)}   ·   {Nome(r)}   ·   {p?["produto"] ?? "Produto fora do catálogo"}   ·   {acao} {Medida((decimal)r["quantidade"]!, unidade)}",
                    Detalhe = "Por " + r["autor"] + (motivo.Length > 0 ? "   ·   " + motivo : "")
                };
            }).ToList();
            ConferenciaHistoricoTitulo.Text = historico.Count == 0 ? "Nenhum registro de sobra ou desperdício" : "Histórico de contagens e desperdícios";
            ConferenciaHistorico.ItemsSource = historico;
        }

        private JToken? ItemConferencia => (ConferenciaItens.SelectedItem as ResumoConferencia)?.Linha;
        private string AcaoConferencia => (string?)((ComboBoxItem?)ConferenciaAcao.SelectedItem)?.Tag ?? "";

        private void ConferenciaItem_Changed(object sender, SelectionChangedEventArgs e)
        {
            ConferenciaEditor.Visibility = Visibility.Collapsed;
            if (!DonoAtivo || _diaConferencia != _hojeConferencia || ItemConferencia is not JToken linha || !(bool)linha["ativo"]!) return;
            string saldo = (decimal?)linha["saldoAtual"] is decimal atual ? Medida(atual, (string)linha["unidade"]!) : "sem registro";
            ConferenciaSelecao.Text = $"{_lojasConferencia[(string)linha["lojaId"]!]["nome"]} · {linha["produto"]} · Saldo atual {saldo}";
            ConferenciaUnidade.Text = $"Qtde. ({linha["unidade"]})";
            ConferenciaAcao.SelectedIndex = 0;
            ConferenciaQuantidade.Clear();
            ConferenciaMotivo.Clear();
            ConferenciaEditor.Visibility = Visibility.Visible;
            AtualizarPreviaConferencia();
            if (ConferenciaEditor.IsVisible && ConferenciaItens.IsKeyboardFocusWithin) ConferenciaEditor.BringIntoView();
        }

        private void ConferenciaAcao_Changed(object sender, SelectionChangedEventArgs e)
        {
            ConferenciaQuantidade.Clear();
            ConferenciaMotivo.Clear();
            AtualizarPreviaConferencia();
        }

        private void ConferenciaPrevia_Changed(object sender, TextChangedEventArgs e) => AtualizarPreviaConferencia();

        private static string PreviaConferencia(JToken linha, string acao, string texto, string motivo, out decimal quantidade)
        {
            bool perda = acao == "PERDA";
            string unidade = (string)linha["unidade"]!;
            quantidade = LerMedida(texto, unidade, !perda);
            if (motivo.Trim().Length > 160 || (perda && motivo.Count(c => !char.IsWhiteSpace(c) && !char.IsLowSurrogate(c)) < 3))
                throw new FormatException("Informe um motivo com 3 a 160 caracteres.");
            string Qtd(decimal n) => Medida(n, unidade);
            if (perda)
            {
                if ((decimal?)linha["saldoAtual"] is not decimal saldo || saldo < quantidade)
                    throw new FormatException("Desperdício acima do estoque disponível. Confira a quantidade ou atualize.");
                string aviso = (decimal?)linha["sobra"] != null ? " Faça nova contagem após a baixa." : "";
                return $"Baixar {Qtd(quantidade)} do estoque. Saldo previsto {Qtd(saldo - quantidade)}. " +
                       $"Desperdício do dia {Qtd((decimal)linha["desperdicio"]! + quantidade)}.{aviso}";
            }
            var esperado = (decimal?)linha["esperado"];
            return $"Contar {Qtd(quantidade)} aproveitáveis, sem alterar o estoque. Só vale a última contagem. " +
                   (esperado.HasValue ? $"Diferença prevista {Qtd(quantidade - esperado.Value)}." : "Sem base para calcular a diferença.");
        }

        private void AtualizarPreviaConferencia()
        {
            if (ItemConferencia is not JToken linha || AcaoConferencia.Length == 0) return;
            bool perda = AcaoConferencia == "PERDA";
            ConferenciaMotivoRotulo.Text = perda ? "Motivo" : "Motivo (opcional)";
            ConferenciaSalvar.Content = perda ? "Registrar desperdício" : "Registrar sobra";
            ConferenciaSalvar.IsEnabled = false;
            if (string.IsNullOrWhiteSpace(ConferenciaQuantidade.Text))
            {
                ConferenciaPrevia.Text = perda ? "O desperdício baixa o estoque. Informe o motivo."
                    : "Conte o que ficou aproveitável, inclusive zero. A contagem não altera o estoque.";
                return;
            }
            try
            {
                ConferenciaPrevia.Text = PreviaConferencia(linha, AcaoConferencia, ConferenciaQuantidade.Text, ConferenciaMotivo.Text, out _);
                ConferenciaSalvar.IsEnabled = true;
            }
            catch (FormatException erro) { ConferenciaPrevia.Text = erro.Message; }
        }

        private void ConferenciaSalvar_Click(object sender, RoutedEventArgs e)
        {
            if (!DonoAtivo || _lendoConferencia || _operacaoConferencia != null || _diaConferencia != _hojeConferencia ||
                ItemConferencia is not JToken linha || !(bool)linha["ativo"]! || !ConferenciaSalvar.IsEnabled) return;
            string motivo = ConferenciaMotivo.Text.Trim();
            string previa = PreviaConferencia(linha, AcaoConferencia, ConferenciaQuantidade.Text, motivo, out decimal quantidade);
            string sinal = SinalConferencia(_lojasConferencia[(string)linha["lojaId"]!]);
            string resumo = $"{ConferenciaSelecao.Text} · {ConferenciaDia.SelectedDate:dd/MM/yyyy}\n\n{previa}" +
                (motivo.Length > 0 ? "\nMotivo · " + motivo : "") + (sinal.Length > 0 ? "\n\n" + sinal : "");
            if (MessageBox.Show(this, resumo, (string)ConferenciaSalvar.Content, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _operacaoConferencia = new JObject
            {
                ["p_dia"] = _diaConferencia, ["p_loja_id"] = linha["lojaId"], ["p_produto_id"] = linha["produtoId"],
                ["p_acao"] = AcaoConferencia, ["p_quantidade"] = quantidade, ["p_motivo"] = motivo,
                ["p_operacao"] = Guid.NewGuid().ToString("D"), ["p_revisao"] = linha["revisao"]
            };
            _ = RegistrarConferencia();
        }

        private void ConferenciaRepetir_Click(object sender, RoutedEventArgs e) => _ = RegistrarConferencia();

        private async Task RegistrarConferencia()
        {
            if (!DonoAtivo || _enviandoConferencia || _operacaoConferencia == null) return;
            _enviandoConferencia = true;
            ConferenciaConsulta.IsEnabled = ConferenciaDados.IsEnabled = false;
            ConferenciaRepetir.Visibility = Visibility.Collapsed;
            ConferenciaPagina.ScrollToTop();
            AvisoConferencia("Registrando…");
            try
            {
                var dados = await RpcProducao("registrar_conferencia", _operacaoConferencia);
                if (!DonoAtivo) return;
                if (dados["error"]?.Type == JTokenType.String)
                {
                    _operacaoConferencia = null;
                    ConferenciaConsulta.IsEnabled = true;
                    ConferenciaDados.Visibility = Visibility.Collapsed;
                    AvisoConferencia(ErroConferencia((string)dados["error"]!) + " Clique em Atualizar.", true);
                    return;
                }
                if (!OperacaoConfirmada(dados, (string)_operacaoConferencia["p_operacao"]!)) throw new InvalidDataException();
                _operacaoConferencia = null;
                _enviandoConferencia = false;
                await ConsultarConferencia((bool)dados["repetida"]! ? "Registro já confirmado. " : "Registro confirmado. ");
            }
            catch
            {
                if (!DonoAtivo) return;
                AvisoConferencia("Sem confirmação. Tente novamente para conferir o mesmo registro sem duplicar.", true);
                ConferenciaRepetir.Visibility = Visibility.Visible;
            }
            finally { _enviandoConferencia = false; }
        }
    }
}
