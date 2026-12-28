using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PdvPadaria.Models;
using PdvPadaria.Services;

partial class Program
{
    static async Task EstoqueComHistorico(ServidorLocal servidor)
    {
        Configurar(servidor);
        var db = Banco();
        using var sync = new SyncService(db, new Sessao("u", "CAIXA", "a", "t"));
        db.Insert(new Product { Id = "antigo", TenantId = "t", Active = false, LocalStockQuantity = 7 });
        db.Insert(new Sale { Id = "v", StoreId = "a", TenantId = "t", IsSynced = true });
        db.Insert(new SaleItem { Id = "i", SaleId = "v", ProductId = "antigo", Quantity = 2 });
        db.Insert(new StockMovement { Id = "m", SaleId = "v", ProductId = "antigo", StoreId = "a",
            TenantId = "t", Quantity = 2, IsSynced = true });

        var dados = Cadastros();
        dados.OwnerAdjustments!.Clear();
        dados.Revisao = "v1";
        dados.Products!.Add(new Product { Id = "novo", TenantId = "t", Active = true });
        await Puxar(servidor, sync, dados);
        db.Execute("UPDATE Product SET LocalStockQuantity = 9 WHERE Id = 'novo'");

        foreach (var confirmados in new[] { 1, 2 })
        {
            if (confirmados == 2) await Puxar(servidor, sync, dados);
            var envio = sync.PushStockSnapshotAsync("t", "a");
            var req = await servidor.Receber();
            var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
            var saldos = json["p_payload"]!["stock"]!.ToDictionary(s => (string)s["productId"]!, s => (double)s["quantity"]!);
            Checa(saldos.Count == 2 && !saldos.ContainsKey("antigo"), "inativo só do histórico fica fora do envio");
            Checa(saldos["p"] == 50 && saldos["novo"] == 9, "envia ativo existente e ativo sem StoreProduct");
            Checa(json["p_payload"]!["stock"]!.Single(s => (string?)s["productId"] == "novo")["expectedQuantity"]?.Type == JTokenType.Null,
                "novo saldo exige que a linha continue ausente");
            await ServidorLocal.Responder(req, $"{{\"stock\":{confirmados}}}");
            Checa(await envio == (confirmados == 2), "exige confirmação de todos os saldos enviados");
        }
        Checa(db.Find<Product>("antigo") is { Active: false, LocalStockQuantity: 7 }
            && db.Find<Sale>("v").IsSynced && db.Find<SaleItem>("i").ProductId == "antigo"
            && db.Find<StockMovement>("m").ProductId == "antigo", "preserva produto, venda, item e movimento antigos");

        dados.Revisao = "v2";
        dados.StoreProducts![0].Quantity = 50;
        dados.StoreProducts.Add(new StoreProductDto { ProductId = "novo", StoreId = "a", Quantity = 9 });
        await Puxar(servidor, sync, dados);
        db.Insert(new Product { Id = "ativo-local", TenantId = "t", Active = true, LocalStockQuantity = 3 });
        var divergencia = sync.PushStockSnapshotAsync("t", "a");
        await ServidorLocal.Responder(await servidor.Receber(), "{\"stock\":0}");
        Checa(!await divergencia, "ativo ausente do catálogo continua exigindo confirmação");
    }

    static async Task Monitoramento(ServidorLocal servidor)
    {
        await SaldoPendente(servidor);
        await EstoqueComHistorico(servidor);
        Configurar(servidor);
        var db = Banco();
        var sessao = new Sessao("u", "CAIXA", "a", "t");
        using var sync = new SyncService(db, sessao);
        Checa(sync.LerFila().Vazia && sync.LerFila().UltimaVenda == null, "caixa novo");
        Venda(db, Contagem);
        Movimento(db, "SAIDA", 20, Contagem, "v");
        Movimento(db, "ENTRADA", 2, Contagem);
        Movimento(db, "ENTRADA", 5, Contagem, loja:"b");
        db.Insert(new Sale { Id = "b", StoreId = "b", PaymentStatus = "APROVADO", SaleDate = Contagem.AddHours(1) });
        var fila = sync.LerFila();
        Checa(fila.Vendas == 1 && fila.Movimentos == 2 && fila.UltimaVenda == Contagem, "fila e última venda da sessão");
        var envio = sync.InformarCaixaAsync(fila, "estoque");
        var req = await servidor.Receber();
        var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
        var dados = json["p_dados"]!;
        Checa(req.Request.Url!.AbsolutePath.EndsWith("/informar_caixa") &&
            (string?)json["p_token"] == "token-a-ficticio" && dados["storeId"] == null &&
            (int)dados["movimentos"]! == 2 && (int)dados["vendas"]! == 1 &&
            (string?)dados["erro"] == "estoque" && (DateTime)dados["ultimaVendaLocal"]! == Contagem, "telemetria sem loja fornecida pelo cliente");
        await ServidorLocal.Responder(req, "{\"ok\":true}");
        Checa(await envio, "monitor aceito");
        foreach (var resposta in new[] { "{\"ok\":true,\"error\":\"invalid_token\"}", "{}", "{\"ok\":\"true\"}", "inválido" })
        {
            envio = sync.InformarCaixaAsync(null, "local");
            await ServidorLocal.Responder(await servidor.Receber(), resposta);
            Checa(!await envio && sync.LerFila().Vendas == 1, "resposta inválida não confirma a fila");
        }

        var cadastros = Cadastros();
        cadastros.Revisao = "v1";
        cadastros.OwnerAdjustments!.Clear();
        cadastros.StoreProducts![0].Quantity = 50;
        db.Insert(new Product { Id = "legado", TenantId = "t", Active = false });
        await Puxar(servidor, sync, cadastros);
        Checa(await sync.PushStockSnapshotAsync("t","a").WaitAsync(TimeSpan.FromSeconds(1)), "inativo local não força envio com estoque igual");
        using var proximo = new SyncService(db, sessao);
        var pull = proximo.PullUpdatesAsync("t","a");
        req = await servidor.Receber();
        json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
        Checa((string?)json["p_revisao"] == "v1", "ciclo novo usa a revisão já aplicada na mesma sessão");
        const string igual = "{\"tenantId\":\"t\",\"storeId\":\"a\",\"revisao\":\"v1\",\"semAlteracao\":true}";
        await ServidorLocal.Responder(req, igual);
        Checa(await pull, "confirmação sem tráfego do catálogo");
        db.Execute("UPDATE Product SET LocalStockQuantity = 48 WHERE Id = 'p'");
        envio = proximo.PushStockSnapshotAsync("t","a");
        req = await servidor.Receber();
        json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
        Checa(json["p_payload"]!["stock"]!.Count() == 1 &&
            (int)json["p_payload"]!["stock"]![0]!["quantity"]! == 48, "revisão em cache envia apenas o saldo ativo alterado");
        await ServidorLocal.Responder(req, "{\"stock\":0}");
        Checa(!await envio, "estoque parcialmente confirmado é falha");
        await Puxar(servidor, proximo, cadastros);
        envio = proximo.PushStockSnapshotAsync("t","a");
        await ServidorLocal.Responder(await servidor.Receber(), "{\"stock\":1}");
        Checa(await envio, "estoque confirmado em nova tentativa");
        cadastros.Revisao = "v2";
        cadastros.StoreProducts[0].Quantity = 45;
        await Puxar(servidor, proximo, cadastros);
        Checa(!await proximo.PushStockSnapshotAsync("t","a").WaitAsync(TimeSpan.FromSeconds(1)) &&
            proximo.LastError.Contains("outro caixa"), "caixa ocioso não desfaz saldo alterado na nuvem");
        using var outra = new SyncService(db,new Sessao("u","CAIXA","a","t"));
        pull = outra.PullUpdatesAsync("t","a");
        await ServidorLocal.Responder(await servidor.Receber(), igual);
        Checa(!await pull, "troca de sessão exige leitura completa");
        sessao.Encerrar();
        Checa(!await sync.InformarCaixaAsync(fila,null), "sessão encerrada não informa estado");
    }
}
