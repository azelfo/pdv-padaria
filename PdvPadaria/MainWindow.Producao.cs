using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Newtonsoft.Json.Linq;
using PdvPadaria.Services;

namespace PdvPadaria
{
    public partial class MainWindow
    {
        private string _emailProducao = "", _senhaProducao = "";
        private bool _consultandoProducao, _enviandoProducao;
        private JArray _registrosProducao = new JArray();
        // Sem resposta conclusiva, repetir exatamente os mesmos itens e a mesma chave.
        private JObject? _operacaoProducao;

        private sealed class ProdutoProducao
        {
            public string Id { get; set; } = "";
            public string Nome { get; set; } = "";
            public string Unidade { get; set; } = "";
            public decimal Saldo { get; set; }
        }

        private sealed class DestinoProducao
        {
            public string Id { get; set; } = "";
            public string Nome { get; set; } = "";
            public string Quantidade { get; set; } = "";
        }

        private void AbrirSomenteProducao(string email, string senha)
        {
            _emailProducao = email;
            _senhaProducao = senha;
            Title = "Produção - Padaria Venâncio";
            MenuDoCaixa.Visibility = EstadoDoCaixa.Visibility = SyncButton.Visibility = Visibility.Collapsed;
            // Também impede abrir as demais abas pelo teclado.
            ProducaoSecoes.Items.Remove(ProducaoTab);
            MainTabControl.Items.Clear();
            MainTabControl.Items.Add(ProducaoTab);
            MainTabControl.SelectedItem = ProducaoTab;
        }

        private bool PodeSairDaProducao()
        {
            if (_enviandoProducao)
            {
                MessageBox.Show(this, "Aguarde a resposta do registro de produção antes de sair.", "Produção");
                return false;
            }
            return _operacaoProducao == null || MessageBox.Show(this,
                "O registro pode ter sido gravado. Se sair agora, confira o histórico antes de lançar de novo. Sair mesmo assim?",
                "Registro sem confirmação", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private void ProducaoEquipe_Click(object sender, RoutedEventArgs e)
        {
            if (!_escopo.Sessao.EhDono || _escopo.Encerrado) return;
            const string url = "https://azelfo.github.io/pdv-padaria/";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { MessageBox.Show(this, "Abra o painel no navegador em " + url, "Equipe de produção"); }
        }

        private static DateTime HojeProducao => DateTime.UtcNow.AddHours(-3).Date;
        private static string Medida(decimal valor, string unidade) =>
            valor.ToString("0.###", CultureInfo.GetCultureInfo("pt-BR")) + " " + unidade;

        private static bool PerfilProducaoConfere(Sessao sessao, JObject dados)
        {
            var perfil = (string?)dados["perfil"];
            return ((sessao.EhDono && perfil == "DONO") ||
                    (sessao.EhPadeiroMestre && (perfil == "MESTRE" || perfil == "DONO"))) &&
                   sessao.UsuarioId.Length > 0 && sessao.UsuarioId == (string?)dados["usuarioId"] &&
                   sessao.RedeId.Length > 0 && sessao.RedeId == (string?)dados["redeId"];
        }

        private async Task<JObject> RpcProducao(string funcao, JObject parametros)
        {
            var sessao = _escopo.Sessao;
            if (!sessao.EhDono && !(sessao.EhPadeiroMestre && funcao is "get_producao" or "registrar_producao"))
                throw new UnauthorizedAccessException();
            _escopo.GarantirAtivo();
            var corpo = new JObject(parametros)
            {
                ["p_email"] = sessao.EhDono ? _donoEmail : _emailProducao,
                ["p_password"] = sessao.EhDono ? _donoPassword : _senhaProducao
            };
            string url = EnvService.Get("SUPABASE_URL").TrimEnd('/');
            string anon = EnvService.Get("SUPABASE_ANON_KEY");
            using var req = new HttpRequestMessage(HttpMethod.Post, url + "/rest/v1/rpc/" + funcao);
            req.Headers.Add("apikey", anon);
            req.Headers.Add("Authorization", "Bearer " + anon);
            req.Content = new StringContent(corpo.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            using var resp = await _redeHttp.SendAsync(req, sessao.Cancelamento);
            resp.EnsureSuccessStatusCode();
            var dados = JObject.Parse(await resp.Content.ReadAsStringAsync());
            _escopo.GarantirAtivo();
            return dados;
        }

        private static string FalhaProducao(string codigo) => codigo switch
        {
            "invalid_credentials" or "forbidden" => "Acesso à produção recusado. Entre novamente com uma conta autorizada.",
            "origin_not_found" => "A origem da produção não foi encontrada. Consulte o proprietário.",
            "insufficient_stock" => "Saldo insuficiente. Confira as quantidades.",
            "product_not_found" or "store_not_found" => "Produto ou loja indisponível.",
            "operation_conflict" => "Registro em conflito. Confira o histórico antes de lançar de novo.",
            "stock_conflict" => "O estoque mudou. Confira o saldo.",
            "invalid_payload" => "Confira o produto, as quantidades e os destinos.",
            _ => "Produção indisponível. Tente novamente."
        };

        private void AvisoProducao(string mensagem, bool erro = false)
        {
            ProducaoAviso.Text = mensagem;
            ProducaoAviso.Foreground = erro ? AppColors.Danger : AppColors.TextPrimary;
        }

        private void Producao_Loaded(object sender, RoutedEventArgs e)
        {
            if (ProducaoDia.SelectedDate == null) ProducaoDia.SelectedDate = HojeProducao;
            else _ = CarregarProducao();
        }

        private void ProducaoDia_Changed(object sender, SelectionChangedEventArgs e) => _ = CarregarProducao();
        private void ProducaoHoje_Click(object sender, RoutedEventArgs e)
        {
            var hoje = HojeProducao;
            ProducaoDia.DisplayDateEnd = hoje;
            if (ProducaoDia.SelectedDate == hoje) _ = CarregarProducao();
            else ProducaoDia.SelectedDate = hoje;
        }
        private void ProducaoAtualizar_Click(object sender, RoutedEventArgs e) => _ = CarregarProducao();

        private async Task CarregarProducao(string confirmacao = "")
        {
            if (_consultandoProducao || _operacaoProducao != null || _escopo.Encerrado || _encerrandoEmCurso ||
                (!_escopo.Sessao.EhDono && !_escopo.Sessao.EhPadeiroMestre)) return;
            _consultandoProducao = true;
            ProducaoConsulta.IsEnabled = ProducaoProduto.IsEnabled = ProducaoEditor.IsEnabled = false;
            ProducaoRepetir.Visibility = Visibility.Collapsed;
            var anterior = ProducaoProduto.SelectedItem as ProdutoProducao;
            var fornada = ProducaoQuantidade.Text;
            var rascunho = ProducaoDestinos.Items.Cast<DestinoProducao>().ToList();
            _registrosProducao = new JArray();
            ProducaoResumo.Text = ProducaoOrigem.Text = "";
            ProducaoHistorico.ItemsSource = ProducaoProduto.ItemsSource = ProducaoDestinos.ItemsSource = null;
            AvisoProducao(confirmacao + "Consultando…");
            try
            {
                ProducaoDia.DisplayDateEnd = HojeProducao;
                if (!(ProducaoDia.SelectedDate is DateTime data) || data > HojeProducao)
                {
                    AvisoProducao("Selecione uma data até hoje.", true);
                    return;
                }
                string dia = data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var dados = await RpcProducao("get_producao", new JObject { ["p_dia"] = dia });
                if (_encerrandoEmCurso || _escopo.Encerrado) return;
                if (dados["error"] != null || !PerfilProducaoConfere(_escopo.Sessao, dados))
                {
                    AvisoProducao(confirmacao + FalhaProducao((string?)dados["error"] ?? "forbidden"), true);
                    return;
                }
                var origem = (string?)dados["origem"]?["nome"];
                if ((string?)dados["dia"] != dia || string.IsNullOrWhiteSpace((string?)dados["origem"]?["id"]) ||
                    string.IsNullOrWhiteSpace(origem) ||
                    !(dados["produtos"] is JArray produtos) || !(dados["lojas"] is JArray lojas) ||
                    !(dados["registros"] is JArray registros)) throw new InvalidDataException();

                var historico = registros.Select(r =>
                {
                    bool entrada = (string?)r["acao"] == "FORNADA";
                    return new
                    {
                        Hora = ((DateTimeOffset)r["criadoEm"]!).ToOffset(TimeSpan.FromHours(-3)).ToString("HH:mm"),
                        Produto = (string?)r["produto"],
                        Destino = entrada ? "Fornada" : "Para " + (string?)r["destino"],
                        Autor = "Por " + (string?)r["autor"],
                        Quantidade = (entrada ? "+ " : "− ") + Medida((decimal)r["quantidade"]!, (string)r["unidade"]!),
                        Cor = entrada ? AppColors.Success : AppColors.Accent
                    };
                }).ToList();
                ProducaoOrigem.Text = $"Origem · {origem}    /    Horário de Brasília";
                ProducaoResumo.Text = $"Histórico de {data:dd/MM/yyyy} · " + (historico.Count == 0
                    ? "Nenhum registro" : historico.Count == 1 ? "1 registro" : $"{historico.Count} registros");
                ProducaoHistorico.ItemsSource = historico;
                _registrosProducao = registros;
                var destinos = lojas.ToObject<List<DestinoProducao>>()!;
                ProducaoDistribuir.IsEnabled = lojas.Count > 0;
                ProducaoDistribuir.Content = lojas.Count > 0 ? "Distribuir" : "Nenhuma loja de destino";
                ProducaoProduto.ItemsSource = produtos.ToObject<List<ProdutoProducao>>();
                ProducaoProduto.SelectedValue = anterior?.Id;
                if (ProducaoProduto.SelectedIndex < 0 && produtos.Count > 0) ProducaoProduto.SelectedIndex = 0;
                // O cadastro pode mudar de ordem entre duas leituras. Nunca reutilizar uma posição.
                if (confirmacao.Length == 0 && ProducaoProduto.SelectedItem is ProdutoProducao atual &&
                    anterior?.Id == atual.Id && anterior.Unidade == atual.Unidade)
                {
                    ProducaoQuantidade.Text = fornada;
                    foreach (var loja in destinos)
                        loja.Quantidade = rascunho.FirstOrDefault(d => d.Id == loja.Id)?.Quantidade ?? "";
                }
                ProducaoDestinos.ItemsSource = destinos;
                ProducaoProduto.IsEnabled = produtos.Count > 0;
                ProducaoEditor.Visibility = data == HojeProducao ? Visibility.Visible : Visibility.Collapsed;
                ProducaoEditor.IsEnabled = data == HojeProducao && produtos.Count > 0;
                AvisoProducao(confirmacao + (produtos.Count == 0 ? "Nenhum produto disponível."
                    : data != HojeProducao ? "Para registrar uma movimentação, volte para Hoje."
                    : $"Saldo consultado às {DateTime.UtcNow.AddHours(-3):HH:mm}."));
            }
            catch
            {
                if (!_escopo.Encerrado && !_encerrandoEmCurso)
                    AvisoProducao(confirmacao + "Consulta indisponível. Verifique a conexão e clique em Atualizar.", true);
            }
            finally
            {
                _consultandoProducao = false;
                ProducaoConsulta.IsEnabled = true;
            }
        }

        private static string TotaisDoProduto(JArray registros, string produtoId, string unidade)
        {
            var doDia = registros.Where(r => (string?)r["produtoId"] == produtoId).ToList();
            decimal produzido = doDia.Where(r => (string?)r["acao"] == "FORNADA").Sum(r => (decimal)r["quantidade"]!);
            var envios = doDia.Where(r => (string?)r["acao"] == "EXPEDICAO").ToList();
            decimal enviado = envios.Sum(r => (decimal)r["quantidade"]!);
            var porLoja = envios.GroupBy(r => (string?)r["destinoId"]).Select(g =>
                $"{g.First()["destino"]} · {Medida(g.Sum(r => (decimal)r["quantidade"]!), unidade)}");
            return $"Produzido {Medida(produzido, unidade)}   /   Enviado {Medida(enviado, unidade)}" +
                   (envios.Count == 0 ? "" : "\n" + string.Join("   /   ", porLoja));
        }

        private void ProducaoProduto_Changed(object sender, SelectionChangedEventArgs e)
        {
            ProducaoQuantidade.Clear();
            ProducaoSaldo.Text = ProducaoUnidade.Text = ProducaoTotais.Text = "";
            if (!_consultandoProducao)
            {
                ProducaoDestinos.ItemsSource = ProducaoDestinos.Items.Cast<DestinoProducao>()
                    .Select(d => new DestinoProducao { Id = d.Id, Nome = d.Nome }).ToList();
            }
            if (!(ProducaoProduto.SelectedItem is ProdutoProducao produto)) return;
            ProducaoSaldo.Text = "Saldo atual · " + Medida(produto.Saldo, produto.Unidade);
            ProducaoTotais.Text = $"{ProducaoDia.SelectedDate:dd/MM}   /   " + TotaisDoProduto(_registrosProducao, produto.Id, produto.Unidade);
            ProducaoUnidade.Text = produto.Unidade == "KG" ? "Informe em KG, com até 3 casas decimais."
                : $"Informe quantidades inteiras em {produto.Unidade}.";
        }

        private static decimal LerQuantidadeProducao(string texto, string unidade) => LerMedida(texto, unidade, false);

        private static decimal LerMedida(string texto, string unidade, bool aceitaZero)
        {
            string valor = texto.Trim().Replace(',', '.');
            int ponto = valor.IndexOf('.');
            if ((ponto >= 0 && (unidade != "KG" || ponto == valor.Length - 1 || valor.Length - ponto > 4)) ||
                !decimal.TryParse(valor, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal qtd) ||
                qtd < 0 || (!aceitaZero && qtd == 0) || qtd > 1000000)
                throw new FormatException(unidade == "KG" ? $"Informe de {(aceitaZero ? "0" : "0,001")} a 1000000 KG, com até 3 casas decimais."
                    : $"Informe um número inteiro de {(aceitaZero ? 0 : 1)} a 1000000.");
            return qtd;
        }

        private void ProducaoSalvar_Click(object sender, RoutedEventArgs e)
        {
            if (!ProducaoEditor.IsEnabled || _operacaoProducao != null || _encerrandoEmCurso ||
                _escopo.Encerrado || !(ProducaoProduto.SelectedItem is ProdutoProducao produto)) return;
            if (ProducaoDia.SelectedDate != HojeProducao)
            {
                AvisoProducao("Selecione Hoje e atualize antes de registrar.", true);
                return;
            }
            try
            {
                var operacao = MontarOperacaoProducao(produto, (string)((Button)sender).Tag, ProducaoQuantidade.Text,
                    ProducaoDestinos.Items.Cast<DestinoProducao>(), out string resumo);
                if (MessageBox.Show(this, resumo, "Confirmar produção", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                _operacaoProducao = operacao;
                _ = EnviarProducao();
            }
            catch (FormatException ex) { AvisoProducao(ex.Message, true); }
        }

        private static JObject MontarOperacaoProducao(ProdutoProducao produto, string acao, string fornada,
            IEnumerable<DestinoProducao> destinos, out string resumo)
        {
            var itens = new JArray();
            if (acao == "FORNADA")
            {
                decimal qtd = LerQuantidadeProducao(fornada, produto.Unidade);
                itens.Add(new JObject { ["quantidade"] = qtd });
                resumo = $"Registrar uma fornada de {Medida(qtd, produto.Unidade)} de {produto.Nome}?";
            }
            else if (acao == "EXPEDICAO")
            {
                var linhas = new List<string>();
                decimal total = 0;
                foreach (var loja in destinos)
                {
                    if (string.IsNullOrWhiteSpace(loja.Quantidade)) continue;
                    decimal qtd = LerQuantidadeProducao(loja.Quantidade, produto.Unidade);
                    total += qtd;
                    itens.Add(new JObject { ["lojaId"] = loja.Id, ["quantidade"] = qtd });
                    linhas.Add($"{loja.Nome} · {Medida(qtd, produto.Unidade)}");
                }
                if (itens.Count == 0) throw new FormatException("Preencha a quantidade de pelo menos uma loja.");
                if (total > produto.Saldo) throw new FormatException($"O total de {Medida(total, produto.Unidade)} supera o saldo. Confira ou atualize.");
                resumo = $"Distribuir {Medida(total, produto.Unidade)} de {produto.Nome}?\n\n{string.Join("\n", linhas)}" +
                         $"\n\nSaldo previsto na origem · {Medida(produto.Saldo - total, produto.Unidade)}";
            }
            else throw new FormatException("Selecione a operação.");
            return new JObject
            {
                ["p_operacao"] = Guid.NewGuid().ToString("D"), ["p_acao"] = acao,
                ["p_produto_id"] = produto.Id, ["p_itens"] = itens
            };
        }

        private void ProducaoRepetir_Click(object sender, RoutedEventArgs e) => _ = EnviarProducao();

        private static bool OperacaoConfirmada(JObject dados, string operacao) =>
            dados["error"] == null && dados["success"]?.Type == JTokenType.Boolean && (bool)dados["success"]! &&
            (string?)dados["operacao"] == operacao && dados["repetida"]?.Type == JTokenType.Boolean;

        private static bool RegistroConfirmado(JObject dados, string operacao) =>
            OperacaoConfirmada(dados, operacao) &&
            (dados["saldo"]?.Type == JTokenType.Integer || dados["saldo"]?.Type == JTokenType.Float);

        private async Task EnviarProducao()
        {
            if (_operacaoProducao == null || _enviandoProducao || _escopo.Encerrado || _encerrandoEmCurso) return;
            _enviandoProducao = true;
            ProducaoConsulta.IsEnabled = ProducaoEditor.IsEnabled = ProducaoProduto.IsEnabled = false;
            ProducaoRepetir.Visibility = Visibility.Collapsed;
            AvisoProducao("Registrando…");
            try
            {
                var dados = await RpcProducao("registrar_producao", _operacaoProducao);
                if (_escopo.Encerrado || _encerrandoEmCurso) return;
                if (dados["error"]?.Type == JTokenType.String)
                {
                    _operacaoProducao = null;
                    ProducaoConsulta.IsEnabled = true;
                    AvisoProducao(FalhaProducao((string)dados["error"]!) + " Clique em Atualizar.", true);
                    return;
                }
                if (!RegistroConfirmado(dados, (string)_operacaoProducao["p_operacao"]!)) throw new InvalidDataException();
                _operacaoProducao = null;
                _enviandoProducao = false;
                await CarregarProducao((bool)dados["repetida"]! ? "Registro já confirmado. " : "Registro confirmado. ");
            }
            catch
            {
                if (_escopo.Encerrado || _encerrandoEmCurso) return;
                AvisoProducao("Sem confirmação. Tente novamente para conferir o mesmo registro sem duplicar.", true);
                ProducaoRepetir.Visibility = Visibility.Visible;
            }
            finally { _enviandoProducao = false; }
        }
    }
}
