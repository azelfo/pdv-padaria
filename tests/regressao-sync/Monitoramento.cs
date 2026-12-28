using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PdvPadaria.Models;
using PdvPadaria.Services;

partial class Program
{
    static async Task Monitoramento(ServidorLocal servidor)
    {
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
        await Puxar(servidor, sync, cadastros);
        Checa(await sync.PushStockSnapshotAsync("t","a").WaitAsync(TimeSpan.FromSeconds(1)), "estoque igual não gera requisição");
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
        Checa((int)json["p_payload"]!["stock"]![0]!["quantity"]! == 48, "mantém saldo absoluto");
        await ServidorLocal.Responder(req, "{\"stock\":0}");
        Checa(!await envio, "estoque parcialmente confirmado é falha");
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
