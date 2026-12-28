using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PdvPadaria.Services;
using SQLite;

partial class Program
{
    static async Task SaldoPendente(ServidorLocal servidor)
    {
        Configurar(servidor);
        var caminho = Path.Combine(pasta, "reinicio.db");
        using (var origem = Banco()) origem.Backup(caminho);
        SyncService Abrir(SQLiteConnection db) => new SyncService(db, new Sessao("u", "CAIXA", "a", "t"));

        void Vender(SQLiteConnection db)
        {
            Venda(db, Contagem);
            Movimento(db, "SAIDA", 20, Contagem, "v", "VENDA");
            db.Execute("UPDATE Product SET LocalStockQuantity = 30 WHERE Id = 'p'");
        }

        async Task<bool> EnviarVenda(SyncService sync)
        {
            var envio = sync.PushSalesAsync("t", "a");
            var (req, _) = await ReceberLote(servidor);
            await ServidorLocal.Responder(req, "{\"sales\":1,\"items\":1,\"movements\":1}");
            return await envio.WaitAsync(TimeSpan.FromSeconds(5));
        }

        using (var db = new SQLiteConnection(caminho))
        using (var sync = Abrir(db))
        {
            Vender(db);
            db.Execute("CREATE TEMP TRIGGER falha BEFORE INSERT ON SaldoPendente BEGIN SELECT RAISE(ABORT, 'falha simulada'); END");
            Checa(!await EnviarVenda(sync) && sync.LerFila().Vendas == 1 && sync.LerFila().Movimentos == 1,
                "se o marcador falha, nenhuma confirmação local é gravada");
            db.Execute("DROP TRIGGER falha");
            Checa(await EnviarVenda(sync) && sync.LerFila().Vazia, "histórico enviado");
            Checa(!sync.PodeTrocarDeLoja("b").Ok, "bloqueia troca mesmo antes da tentativa de publicar saldo");
            var dados = Cadastros();
            dados.OwnerAdjustments!.Clear();
            dados.StoreProducts![0].Quantity = 50;
            await Puxar(servidor, sync, dados);
            var foto = sync.PushStockSnapshotAsync("t", "a");
            await ServidorLocal.Responder(await servidor.Receber(), "{\"error\":\"recusado\",\"stock\":1}");
            Checa(!await foto && !sync.PodeTrocarDeLoja("b").Ok, "falha da foto mantém o bloqueio");
        }

        using (var sync = Abrir(new SQLiteConnection(caminho)))
        {
            Checa(sync.PodeTrocarDeLoja("a").Ok && !sync.PodeTrocarDeLoja("b").Ok,
                "bloqueio sobrevive ao reinício e permite retomar a loja original");
            var dados = Cadastros();
            dados.OwnerAdjustments!.Clear();
            dados.StoreProducts![0].Quantity = 50;
            await Puxar(servidor, sync, dados);
            var foto = sync.PushStockSnapshotAsync("t", "a");
            var req = await servidor.Receber();
            var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
            Checa((int)json["p_payload"]!["stock"]![0]!["quantity"]! == 30, "reenvia saldo local preservado");
            await ServidorLocal.Responder(req, "{\"stock\":1}");
            Checa(await foto && sync.PodeTrocarDeLoja("b").Ok, "foto confirmada libera troca");
        }

        var memoria = Banco();
        using var caixa = Abrir(memoria);
        var inicial = Cadastros();
        inicial.OwnerAdjustments!.Clear();
        await Puxar(servidor, caixa, inicial);
        var anterior = caixa.PushStockSnapshotAsync("t", "a");
        var primeira = await servidor.Receber();
        Checa(!caixa.PodeTrocarDeLoja("b").Ok, "foto avulsa já bloqueia troca durante a requisição");
        Vender(memoria);
        Checa(await EnviarVenda(caixa), "venda nova confirmada durante publicação anterior");
        await ServidorLocal.Responder(primeira, "{\"stock\":1}");
        Checa(await anterior && !caixa.PodeTrocarDeLoja("b").Ok, "confirmação antiga não libera saldo posterior");
        var igual = Cadastros();
        igual.OwnerAdjustments!.Clear();
        igual.StoreProducts![0].Quantity = 30;
        await Puxar(servidor, caixa, igual);
        Checa(await caixa.PushStockSnapshotAsync("t", "a").WaitAsync(TimeSpan.FromSeconds(1))
            && caixa.PodeTrocarDeLoja("b").Ok, "saldo igual confirmado pela leitura dispensa reenviar");
    }
}
