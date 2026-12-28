using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using PdvPadaria.Models;
using PdvPadaria.Services;
using SQLite;

// Apenas SQLite em memoria, credenciais ficticias e HTTP em loopback; nunca le o .env real.
partial class Program
{
    private static readonly DateTime Contagem = new DateTime(2026, 10, 12, 10, 0, 0);
    private static string pasta = string.Empty;
    private static int verificacoes;

    static async Task Main()
    {
        SQLitePCL.Batteries_V2.Init();
        pasta = Path.Combine(Path.GetTempPath(), "pdv-regressao-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pasta);
        Environment.SetEnvironmentVariable("PDV_DADOS_DIR", pasta);
        try
        {
            using var servidor = new ServidorLocal();
            await Ajustes(servidor);
            await ReposicaoComVendaOffline(servidor);
            await Expedicao(servidor);
            await TrocaDurantePull(servidor);
            await EncerramentoDuranteAck(servidor);
            await FilaEmLotes(servidor);
            await FalhaNoSegundoLote(servidor);
            await CancelamentoDuranteEnvio(servidor);
            await TokenCapturado(servidor);
            await BarreiraDeEfeitos();
            await Monitoramento(servidor);
            Console.WriteLine($"PASSA: {verificacoes} verificacoes locais de sincronizacao.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PDV_DADOS_DIR", null);
            var destino = Path.GetFullPath(pasta);
            if (destino.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(destino, true);
        }
    }

    static void Checa(bool ok, string nome)
    {
        if (!ok) throw new InvalidOperationException(nome);
        verificacoes++;
    }

    static void Configurar(ServidorLocal servidor, string token = "token-a-ficticio")
    {
        var config = (Dictionary<string, string>)typeof(EnvService)
            .GetField("_envVars", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        config.Clear();
        config["SUPABASE_URL"] = servidor.Url;
        config["SUPABASE_ANON_KEY"] = "anon-ficticia";
        typeof(EnvService).GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, true);
        File.WriteAllText(Path.Combine(pasta, "caixa-token.dat"), token);
    }

    static SQLiteConnection Banco()
    {
        var db = new SQLiteConnection(":memory:");
        db.CreateTable<Product>(); db.CreateTable<Sale>(); db.CreateTable<SaleItem>();
        db.CreateTable<StockMovement>(); db.CreateTable<AppliedOwnerAdjustment>();
        db.CreateTable<Category>(); db.CreateTable<BreadConfig>();
        db.Insert(new Product { Id = "p", Name = "Pao", TenantId = "t", LocalStockQuantity = 50 });
        return db;
    }

    static void Movimento(SQLiteConnection db, string tipo, double quantidade, DateTime em,
        string? venda = null, string motivo = "AJUSTE_MANUAL", string loja = "a") =>
        db.Insert(new StockMovement { ProductId = "p", StoreId = loja, TenantId = "t", Type = tipo,
            Quantity = quantidade, CreatedAt = em, SaleId = venda, Reason = motivo });

    static void Venda(SQLiteConnection db, DateTime em, bool cancelada = false)
    {
        db.Insert(new Sale { Id = "v", StoreId = "a", TenantId = "t", SaleDate = em,
            PaymentStatus = cancelada ? "CANCELADO" : "APROVADO" });
        db.Insert(new SaleItem { SaleId = "v", ProductId = "p", Quantity = 20 });
    }

    static CadastrosDto Cadastros() => new CadastrosDto {
        StoreId = "a", TenantId = "t", Categories = new List<Category>(),
        Products = new List<Product> { new Product { Id = "p", Name = "Pao", TenantId = "t" } },
        StoreProducts = new List<StoreProductDto> { new StoreProductDto {
            ProductId = "p", StoreId = "a", Quantity = 123, UpdatedAt = Contagem.AddMinutes(30) } },
        BreadConfigs = new List<BreadConfig>(),
        OwnerAdjustments = new List<OwnerStockAdjustmentDto> { new OwnerStockAdjustmentDto {
            Id = "aj", ProductId = "p", Quantity = 100, CreatedAt = Contagem, MinStock = 5 } }
    };

    static async Task Puxar(ServidorLocal servidor, SyncService sync, CadastrosDto dados, bool semear = false)
    {
        var pull = sync.PullUpdatesAsync("t", "a", semear);
        var req = await servidor.Receber();
        Checa(req.Request.Url!.AbsolutePath.EndsWith(semear ? "/pull_cadastros" : "/pull_cadastros_condicional"), "RPC de leitura esperada");
        await ServidorLocal.Responder(req, JsonConvert.SerializeObject(dados,
            new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver() }));
        Checa(await pull.WaitAsync(TimeSpan.FromSeconds(5)), "pull deve funcionar: " + sync.LastError);
    }

    static async Task ReposicaoComVendaOffline(ServidorLocal servidor)
    {
        foreach (var minutos in new[] { -60, 0, 60 })
        foreach (var entrada in new[] { 10, 20 })
        {
            Configurar(servidor);
            using var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            var dados = Cadastros();
            dados.StoreName = "Loja A";
            var aj = dados.OwnerAdjustments![0];
            dados.OwnerAdjustments.Clear();
            dados.StoreProducts![0].Quantity = 100;
            db.Insert(new BreadConfig { Id = "removida", StoreId = "a" });
            db.Insert(new BreadConfig { Id = "outra", StoreId = "b" });
            await Puxar(servidor, sync, dados, true);
            Checa(db.Find<BreadConfig>("removida") == null && db.Find<BreadConfig>("outra") != null,
                "lista vazia retira as faixas desativadas somente desta loja");
            Checa(sync.Sessao.CadastrosAplicados?.StoreName == "Loja A", "nome vem do catálogo da sessão");
            Checa(await sync.PushStockSnapshotAsync("t","a"), "saldo inicial conferido");

            var quando = Contagem.AddMinutes(minutos);
            Venda(db, quando);
            db.Execute("UPDATE SaleItem SET Quantity=10 WHERE SaleId='v'");
            Movimento(db, "SAIDA", 10, quando, "v", "VENDA");
            db.Execute("UPDATE Product SET LocalStockQuantity=90 WHERE Id='p'");
            var envio = sync.PushSalesAsync("t","a");
            var (req, _) = await ReceberLote(servidor);
            await ServidorLocal.Responder(req, "{\"sales\":1,\"items\":1,\"movements\":1}");
            Checa(await envio, "nuvem confirmou venda antes do pull");
            aj.QuantityAdded = entrada;
            aj.Quantity = dados.StoreProducts[0].Quantity = 100 + entrada;
            dados.OwnerAdjustments.Add(aj);
            await Puxar(servidor, sync, dados);
            await Puxar(servidor, sync, dados);
            Checa(db.Find<Product>("p").LocalStockQuantity == 90 + entrada, "preserva venda e aplica a soma uma vez");
            var saldo = sync.PushStockSnapshotAsync("t","a");
            var foto = await servidor.Receber().WaitAsync(TimeSpan.FromSeconds(5));
            var corpo = JObject.Parse(await new StreamReader(foto.Request.InputStream).ReadToEndAsync());
            Checa((double)corpo["p_payload"]!["stock"]![0]!["quantity"]! == 90 + entrada, "saldo corrigido enviado");
            await ServidorLocal.Responder(foto, "{\"stock\":1}");
            Checa(await saldo, "confirmação de saldo após a reposição");
        }

        foreach (bool primeiraCarga in new[] { true, false })
        {
            Configurar(servidor);
            using var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            if (!primeiraCarga) db.Delete<Product>("p");
            var dados = Cadastros();
            dados.OwnerAdjustments![0].QuantityAdded = 20;
            dados.OwnerAdjustments[0].Quantity = dados.StoreProducts![0].Quantity = 120;
            dados.StoreProducts[0].UpdatedAt = Contagem.AddSeconds(-1);
            await Puxar(servidor, sync, dados, primeiraCarga);
            await Puxar(servidor, sync, dados);
            Checa(db.Find<Product>("p").LocalStockQuantity == 120, "não reaplica soma incluída na carga inicial ou no produto novo");
        }
    }

    static async Task Ajustes(ServidorLocal servidor)
    {
        foreach (var caso in new[] { "reposicao", "perda", "estorno-anterior", "venda", "legado", "cancelada", "escopo", "semeadura" })
        {
            Configurar(servidor);
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "DONO", "a", "t"));
            double esperado = 100;
            switch (caso)
            {
                case "reposicao": Movimento(db, "ENTRADA", 20, Contagem.AddMinutes(1)); esperado = 120; break;
                case "perda": Movimento(db, "SAIDA", 10, Contagem.AddMinutes(1)); esperado = 90; break;
                case "estorno-anterior":
                    Venda(db, Contagem.AddMinutes(-1), true);
                    Movimento(db, "SAIDA", 20, Contagem.AddMinutes(-1), "v", "VENDA");
                    Movimento(db, "ENTRADA", 20, Contagem.AddMinutes(1), "v", "CANCELAMENTO_VENDA");
                    esperado = 120; break;
                case "venda":
                case "cancelada":
                    Venda(db, Contagem.AddMinutes(1), caso == "cancelada");
                    Movimento(db, "SAIDA", 20, Contagem.AddMinutes(1), "v", "VENDA");
                    if (caso == "cancelada") Movimento(db, "ENTRADA", 20, Contagem.AddMinutes(2), "v", "CANCELAMENTO_VENDA");
                    esperado = caso == "venda" ? 80 : 100; break;
                case "legado": Venda(db, Contagem.AddMinutes(1)); esperado = 80; break;
                case "escopo":
                    Movimento(db, "ENTRADA", 90, Contagem.AddMinutes(1), loja: "b");
                    Movimento(db, "ENTRADA", 70, Contagem.AddMinutes(-1));
                    Movimento(db, "ENTRADA", 200, Contagem.AddMinutes(1), motivo: "AJUSTE_DONO"); break;
                case "semeadura": Movimento(db, "ENTRADA", 20, Contagem.AddMinutes(1)); esperado = 143; break;
            }
            var dados = Cadastros();
            await Puxar(servidor, sync, dados, caso == "semeadura");
            Checa(db.Find<Product>("p").LocalStockQuantity == esperado, "saldo: " + caso);
            Checa(db.Find<AppliedOwnerAdjustment>("aj") != null, "ajuste confirmado: " + caso);
            if (caso != "semeadura") Checa(db.Find<Product>("p").MinStock == 5, "minimo aplicado");
            db.Execute("UPDATE Product SET LocalStockQuantity = LocalStockQuantity + 3");
            await Puxar(servidor, sync, dados);
            Checa(db.Find<Product>("p").LocalStockQuantity == esperado + 3, "retry nao reaplica: " + caso);
        }
    }

    static async Task TrocaDurantePull(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        using var escopo = new EscopoDeSessao(new Sessao("u", "DONO", "a", "t"));
        using var sync = new SyncService(db, escopo.Sessao);
        var pull = sync.PullUpdatesAsync("t", "a");
        var req = await servidor.Receber();
        escopo.Dispose();
        Configurar(servidor, "token-b-ficticio");
        db.Execute("UPDATE Product SET LocalStockQuantity=50");
        await ServidorLocal.Responder(req, JsonConvert.SerializeObject(Cadastros()));
        Checa(!await pull.WaitAsync(TimeSpan.FromSeconds(5)), "pull antigo deve ser cancelado");
        Checa(db.Find<Product>("p").LocalStockQuantity == 50, "resposta antiga nao altera loja nova");
        Checa(!await sync.PushStockSnapshotAsync("t", "a"), "sessao encerrada nao publica estoque");
        Checa(!await sync.PushSalesAsync("t", "a"), "sessao encerrada nao confirma nem fila vazia");

        // Mesmo uma resposta ja lida antes do cancelamento nao pode atravessar a barreira de gravacao.
        var aplicar = typeof(SyncService).GetMethod("ApplyOwnerAdjustments", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var aplicado = (bool)aplicar.Invoke(sync, new object?[] { "t", "a", Cadastros().OwnerAdjustments, null })!;
        Checa(!aplicado && db.Find<Product>("p").LocalStockQuantity == 50, "ajuste tardio recusado na transacao");
    }

    static async Task EncerramentoDuranteAck(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        Venda(db, Contagem);
        Movimento(db, "SAIDA", 20, Contagem, "v", "VENDA");
        using var escopo = new EscopoDeSessao(new Sessao("u", "DONO", "a", "t"));
        using var sync = new SyncService(db, escopo.Sessao);
        var envio = sync.PushSalesAsync("t", "a");
        var req = await servidor.Receber();
        var resultado = await escopo.EncerrarAsync(() => envio, TimeSpan.FromMilliseconds(20));
        await ServidorLocal.Responder(req, "{\"sales\":1,\"items\":1,\"movements\":1}");
        Checa(resultado == ResultadoDoEncerramento.FicouPendente, "timeout conserva aviso de pendencia");
        Checa(!await envio.WaitAsync(TimeSpan.FromSeconds(5)), "envio em voo cancelado");
        Checa(!db.Find<Sale>("v").IsSynced, "ACK tardio nao apaga venda da fila");
        Checa(db.Table<StockMovement>().Where(m => !m.IsSynced).Count() == 1, "ACK tardio nao apaga movimento");
    }

    static async Task<(HttpListenerContext req, JObject dados)> ReceberLote(ServidorLocal servidor)
    {
        var req = await servidor.Receber();
        Checa(req.Request.Url!.AbsolutePath.EndsWith("/push_vendas"), "fila usa push_vendas");
        var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
        return (req, (JObject)json["p_payload"]!);
    }

    static async Task FilaEmLotes(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        using var sync = new SyncService(db, new Sessao("u", "DONO", "a", "t"));
        db.Insert(new Sale { Id = "outra", StoreId = "b", TenantId = "t" });
        Movimento(db, "SAIDA", 1, Contagem, loja: "b");
        for (int i = 0; i < 200; i++)
        {
            var id = $"v{i}";
            db.Insert(new Sale { Id = id, StoreId = "a", TenantId = "t", SaleDate = Contagem.AddSeconds(i) });
            db.Insert(new SaleItem { SaleId = id, ProductId = "p", Quantity = 1 });
            Movimento(db, "SAIDA", 1, Contagem, id, "VENDA");
            if (i < 130) Movimento(db, "ENTRADA", 1, Contagem, i % 2 == 0 ? null : "");
        }

        Checa(!await sync.PushSalesAsync("t", "b"), "recusa loja fora da sessao");
        int consultas = 0;
        db.Tracer = sql => { if (sql.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)) consultas++; };
        db.Trace = true;
        var envio = sync.PushSalesAsync("t", "a");
        for (int lote = 0; lote < 4; lote++)
        {
            var (req, dados) = await ReceberLote(servidor);
            var vendas = (JArray)dados["sales"]!;
            var itens = (JArray)dados["items"]!;
            var movs = (JArray)dados["movements"]!;
            var ids = vendas.Select(v => (string)v["id"]!).ToHashSet();
            Checa(ids.SetEquals(Enumerable.Range(lote * 50, 50).Select(i => $"v{i}")), "mais antigas primeiro");
            Checa(itens.Count == 50 && itens.All(i => ids.Contains((string)i["saleId"]!)), "itens por lote");
            Checa(movs.Count == 50 + Math.Clamp(130 - lote * 50, 0, 50)
                && movs.All(m => (string?)m["storeId"] == "a")
                && movs.Count(m => ids.Contains((string)m["saleId"]!)) == 50, "movimentos e avulsos da loja");
            await ServidorLocal.Responder(req, JsonConvert.SerializeObject(
                new { sales = vendas.Count, items = itens.Count, movements = movs.Count }));
        }
        Checa(await envio.WaitAsync(TimeSpan.FromSeconds(5)), "fila termina: " + sync.LastError);
        db.Trace = false;
        Console.WriteLine($"200 vendas e 130 movimentos avulsos em 4 lotes, {consultas} SELECTs.");
        Checa(consultas > 0 && consultas <= 22, "leituras por lote, sem consultas por venda");
        Checa(db.Table<Sale>().Where(v => !v.IsSynced).Single().StoreId == "b", "mantem venda da outra loja");
        Checa(db.Table<StockMovement>().Where(m => !m.IsSynced).Single().StoreId == "b", "mantem movimento da outra loja");
    }

    static async Task FalhaNoSegundoLote(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        using var sync = new SyncService(db, new Sessao("u", "DONO", "a", "t"));
        for (int i = 0; i < 51; i++) Movimento(db, "ENTRADA", 1, Contagem);
        var envio = sync.PushSalesAsync("t", "a");
        var (primeiro, dados) = await ReceberLote(servidor);
        Checa(dados["movements"]!.Count() == 50, "limita avulsos mesmo sem vendas");
        await ServidorLocal.Responder(primeiro, "{\"sales\":0,\"items\":0,\"movements\":50}");
        var (segundo, resto) = await ReceberLote(servidor);
        await ServidorLocal.Responder(segundo, "{\"error\":\"invalid_scope\",\"sales\":0,\"items\":0,\"movements\":1}");
        Checa(!await envio, "erro em HTTP 200 interrompe fila");
        var pendente = db.Table<StockMovement>().Where(m => !m.IsSynced).Single();
        Checa(pendente.Id == (string?)resto["movements"]![0]!["id"], "somente o primeiro lote confirmado");
        var retry = sync.PushSalesAsync("t", "a");
        var (req, repetido) = await ReceberLote(servidor);
        Checa(JToken.DeepEquals(resto, repetido), "retry preserva IDs e nao repete o lote aceito");
        await ServidorLocal.Responder(req, "{\"sales\":0,\"items\":0,\"movements\":1}");
        Checa(await retry && db.Find<StockMovement>(pendente.Id).IsSynced, "confirma pendente");
        Movimento(db, "SAIDA", 1, Contagem, "sem-venda");
        Checa(!await sync.PushSalesAsync("t", "a"), "movimento sem venda impede falso sucesso");
    }

    static async Task CancelamentoDuranteEnvio(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        using var sync = new SyncService(db, new Sessao("u", "DONO", "a", "t"));
        Venda(db, Contagem);
        Movimento(db, "SAIDA", 20, Contagem, "v", "VENDA");
        foreach (var resposta in new[] {
            "{\"sales\":0,\"items\":1,\"movements\":1}", "{\"sales\":1,\"items\":1,\"movements\":0}",
            "{\"sales\":1,\"items\":2,\"movements\":1}", "{\"sales\":1,\"items\":-1,\"movements\":1}",
            "{\"sales\":1,\"items\":0.5,\"movements\":1}", "{\"sales\":1,\"items\":1}", "{}" })
        {
            var tentativa = sync.PushSalesAsync("t", "a");
            var (req, _) = await ReceberLote(servidor);
            await ServidorLocal.Responder(req, resposta);
            Checa(!await tentativa && !db.Find<Sale>("v").IsSynced
                && !db.Table<StockMovement>().Single().IsSynced, "contagem invalida preserva lote: " + resposta);
        }
        var envio = sync.PushSalesAsync("t", "a");
        var (antes, _) = await ReceberLote(servidor);
        db.Execute("UPDATE Sale SET PaymentStatus='CANCELADO' WHERE Id='v'");
        Movimento(db, "ENTRADA", 20, Contagem, "v", "CANCELAMENTO_VENDA");
        await ServidorLocal.Responder(antes, "{\"sales\":1,\"items\":0,\"movements\":1}");
        var (depois, dados) = await ReceberLote(servidor);
        Checa(!db.Find<Sale>("v").IsSynced && (string?)dados["sales"]![0]!["paymentStatus"] == "CANCELADO"
            && dados["movements"]!.Count() == 2, "cancelamento e estorno entram no proximo lote");
        await ServidorLocal.Responder(depois, "{\"sales\":1,\"items\":0,\"movements\":2}");
        Checa(await envio && db.Find<Sale>("v").IsSynced && db.Table<StockMovement>().Count(m => m.IsSynced) == 2,
            "reenvio aceita itens ja gravados");
    }

    static async Task TokenCapturado(ServidorLocal servidor)
    {
        Configurar(servidor);
        using var sync = new SyncService(Banco(), new Sessao("u", "DONO", "a", "t"));
        await Puxar(servidor, sync, Cadastros());
        File.WriteAllText(Path.Combine(pasta, "caixa-token.dat"), "token-b-ficticio");
        var envio = sync.PushStockSnapshotAsync("t", "a");
        var req = await servidor.Receber();
        var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
        Checa(json["p_token"]!.ToString() == "token-a-ficticio", "sync nao troca de credencial entre etapas");
        await ServidorLocal.Responder(req, "{\"stock\":1}");
        Checa(await envio, "snapshot legado continua funcionando");
    }

    static async Task BarreiraDeEfeitos()
    {
        var sessao = new Sessao("u", "DONO", "a", "t");
        using var entrou = new ManualResetEventSlim();
        using var liberar = new ManualResetEventSlim();
        using var encerrando = new ManualResetEventSlim();
        var gravacao = Task.Run(() => sessao.ExecutarSeAtiva(() => { entrou.Set(); liberar.Wait(); }));
        Checa(entrou.Wait(TimeSpan.FromSeconds(5)), "efeito iniciou");
        var fim = Task.Run(() => { encerrando.Set(); sessao.Encerrar(); });
        Checa(encerrando.Wait(TimeSpan.FromSeconds(5)), "logout iniciou");
        Checa(!fim.Wait(TimeSpan.FromMilliseconds(30)), "logout espera transacao que ja iniciou");
        liberar.Set();
        await Task.WhenAll(gravacao, fim).WaitAsync(TimeSpan.FromSeconds(5));
        bool recusou = false;
        try { sessao.ExecutarSeAtiva(() => throw new Exception("efeito nao deveria executar")); }
        catch (ObjectDisposedException) { recusou = true; }
        Checa(recusou, "logout impede novos efeitos");
    }

    sealed class ServidorLocal : IDisposable
    {
        private readonly HttpListener listener = new HttpListener();
        public string Url { get; }
        public ServidorLocal()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            Url = $"http://127.0.0.1:{port}";
            listener.Prefixes.Add(Url + "/");
            listener.Start();
        }
        public Task<HttpListenerContext> Receber() => listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        public static async Task Responder(HttpListenerContext ctx, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            try
            {
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
            catch (HttpListenerException) { } // O cliente cancelado ja pode ter fechado o socket.
            finally { ctx.Response.Close(); }
        }
        public void Dispose() => listener.Close();
    }
}
