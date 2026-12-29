using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

sealed class NuvemSimulada : HttpMessageHandler
{
    public int Chamadas;
    public string Inesperada;
    public bool SemCusto, TotaisDiferentes, SemLojas;
    public string Recusar;
    public string Perfil;
    public string UltimoEstoque;
    public JObject Periodo;
    public TaskCompletionSource<bool> LiberarEstoqueB;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage pedido, CancellationToken cancelamento)
    {
        Chamadas++;
        var parametros = JObject.Parse(await pedido.Content.ReadAsStringAsync());
        var dados = Consultar(pedido.RequestUri.AbsolutePath, parametros);
        if (LiberarEstoqueB != null && pedido.RequestUri.AbsolutePath == "/rest/v1/rpc/get_loja_estoque" &&
            (string)parametros["p_store_id"] == "b") await LiberarEstoqueB.Task;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(dados)) };
    }

    object Consultar(string rota, JObject parametros)
    {
        var agora = DateTimeOffset.UtcNow;
        var hoje = agora.AddHours(-3).ToString("yyyy-MM-dd");
        string loja = (string)parametros["p_store_id"];
        bool centro = loja == "a";
        var vazio = Array.Empty<object>();
        var lojas = new[]
        {
            new { id = "a", nome = "Padaria Centro", ativa = true, origem = false, sincronizacao = "EM_DIA" },
            new { id = "b", nome = "Padaria Norte", ativa = true, origem = true, sincronizacao = "SEM_SINAL" }
        };
        string inicio = (string)parametros["p_inicio"] ?? hoje, fim = (string)parametros["p_fim"] ?? hoje;
        if (rota == "/rest/v1/rpc/" + Recusar) return new { error = "forbidden" };
        switch (rota)
        {
            case "/rest/v1/rpc/get_dashboard_rede":
                return new
                {
                    rede = new { faturamento_centavos = 22500, vendas_qtd = 30, lojas_total = 2 },
                    lojas = new[]
                    {
                        new { storeId = "a", nome = "Padaria Centro", vendas_qtd = 30, faturamento_centavos = 22500, estoque_produtos = 3, estoque_acabou = 1, estoque_baixo = 0, estoque_sem_lancamento = 1 },
                        new { storeId = "b", nome = "Padaria Norte", vendas_qtd = 0, faturamento_centavos = 0, estoque_produtos = 3, estoque_acabou = 0, estoque_baixo = 0, estoque_sem_lancamento = 2 }
                    },
                    top_produtos = new[] { new { nome = "Pão", qtd = 450, faturamento_centavos = 22500 } }
                };
            case "/rest/v1/rpc/get_monitor_caixas":
                object Caixa(string id, string nome, DateTimeOffset contato) => new { id, nome,
                    ultimaVenda = id == "a" ? agora : (DateTimeOffset?)null, totalCentavos = 750,
                    caixas = new[] { new { terminal = "Balcão", contato, sucesso = contato, vendas = 0, movimentos = 0,
                        ultimaVendaLocal = id == "a" ? agora : (DateTimeOffset?)null } } };
                return new { agora, lojas = SemLojas ? vazio : new[] {
                    Caixa("a", "Padaria Centro", agora), Caixa("b", "Padaria Norte", agora.AddMinutes(-12)) } };
            case "/rest/v1/rpc/get_loja_detalhe":
                return new { resumo = new { faturamento_centavos = centro ? 22500 : 0, vendas_qtd = centro ? 30 : 0,
                    cancelados_qtd = 0, cancelados_centavos = 0 }, cancelamentos = vazio };
            case "/rest/v1/rpc/get_vendas_rede":
                return new { vendas = centro ? new object[] { new { id = "v", storeId = loja, data = agora, total_centavos = 750,
                    status = "APROVADO", metodo = "PIX", itens = 15 } } : vazio };
            case "/rest/v1/rpc/get_loja_estoque":
                UltimoEstoque = loja;
                object Item(string nome, int quantidade, string situacao) =>
                    new { nome, quantidade, situacao, minimo = 2, unitMeasure = "UN", jaLancado = situacao != "SEM_LANCAMENTO" };
                return new { produtos = new[] { Item("Pão", centro ? 40 : 90, "OK"), Item("Rosca", 0, "SEM_LANCAMENTO"),
                    Item("Bolo", 0, centro ? "ACABOU" : "SEM_LANCAMENTO") } };
            case "/rest/v1/rpc/get_producao":
                return new { perfil = Perfil, usuarioId = "u", redeId = "r", dia = hoje, origem = lojas[1],
                    lojas = new[] { lojas[0] }, produtos = new[] { new { id = "p", nome = "Pão", saldo = 90, unidade = "UN" } },
                    registros = new object[] {
                        new { produtoId = "p", produto = "Pão", autor = "Teste", acao = "FORNADA", quantidade = 590, unidade = "UN", criadoEm = agora },
                        new { produtoId = "p", produto = "Pão", autor = "Teste", acao = "EXPEDICAO", quantidade = 500,
                            unidade = "UN", criadoEm = agora, destinoId = "a", destino = "Padaria Centro" } } };
            case "/rest/v1/rpc/get_custos_producao":
                return new { perfil = Perfil, usuarioId = "u", redeId = "r", hoje, inicio, fim, lojas, origem = lojas[1], consumo = vazio,
                    resultados = vazio, produtos = vazio, ingredientes = vazio };
            case "/rest/v1/rpc/get_conferencia_lojas":
                return new { perfil = Perfil, usuarioId = "u", redeId = "r", hoje, dia = hoje, lojas, registros = vazio,
                    linhas = new object[] { new { produtoId = "p", produto = "Pão", unidade = "UN", lojaId = "a", revisao = "v1",
                        ativo = true, desatualizada = false, inicial = 0, produzido = 0, expedido = 0, reposicao = 0, enviado = 500,
                        vendido = 450, desperdicio = 10, esperado = 40, saldoAtual = 40, sobra = 35, diferenca = -5 },
                        new { produtoId = "p", produto = "Pão", unidade = "UN", lojaId = "b", revisao = "v2",
                            ativo = true, desatualizada = false, inicial = 0, produzido = 590, expedido = 500, reposicao = 0, enviado = 0,
                            vendido = 0, desperdicio = 0, esperado = 90, saldoAtual = 90, sobra = 90, diferenca = 0 } } };
            case "/rest/v1/rpc/get_financeiro":
                Periodo = parametros;
                var resultado = new { lojaId = "a", loja = "Padaria Centro", bruto = 23000, desconto = TotaisDiferentes ? 499 : 500, tributos = 0,
                    receitaLiquida = 22500, custoProducao = SemCusto ? (int?)null : 9000, custoRevenda = 0,
                    perdas = 200, lucroBruto = 13300, operacionais = 1000, resultadoOperacional = 12300, financeiras = 0,
                    lucroLiquido = 12300, despesasTotal = 1000, despesasRede = 0, margem = 54.67, porCategoria = vazio };
                var semVendas = new { lojaId = "b", loja = "Padaria Norte", bruto = 0, desconto = 0, tributos = 0,
                    receitaLiquida = 0, custoProducao = 0, custoRevenda = 0, perdas = 0, lucroBruto = 0, operacionais = 0,
                    resultadoOperacional = 0, financeiras = 0, lucroLiquido = 0, despesasTotal = 0, despesasRede = 0, margem = 0, porCategoria = vazio };
                return new { perfil = Perfil, usuarioId = "u", redeId = "r", hoje, inicio, fim, lojas,
                    rede = resultado, porLoja = new object[] { resultado, semVendas }, categorias = vazio, despesas = vazio,
                    pendencias = SemCusto ? new object[] { new { produto = "Pão", lojaId = "a", loja = "Padaria Centro",
                        tipo = "FICHA", unidade = "UN", quantidade = 450, receita = 22500 } } : vazio };
            default:
                Inesperada = rota;
                return new { error = "forbidden" };
        }
    }
}
