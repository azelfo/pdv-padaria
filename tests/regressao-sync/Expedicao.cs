using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using PdvPadaria.Models;
using PdvPadaria.Services;

partial class Program
{
    static async Task Expedicao(ServidorLocal servidor)
    {
        Configurar(servidor);
        CadastrosDto Saida()
        {
            var dados = Cadastros();
            dados.Revisao = "apos-expedicao";
            dados.StoreProducts![0].Quantity = 80;
            dados.StoreProducts[0].UpdatedAt = Contagem.AddSeconds(-1);
            dados.OwnerAdjustments![0].Quantity = 80;
            dados.OwnerAdjustments[0].QuantityRemoved = 20;
            return dados;
        }

        async Task<bool> Reler(SyncService sync, CadastrosDto dados, bool semear = false)
        {
            var pull = sync.PullUpdatesAsync("t", "a", semear);
            var req = await servidor.Receber();
            var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
            Checa(json.Value<string>("p_revisao") == null, "não reaproveita revisão após erro ou mudança de saldo");
            await ServidorLocal.Responder(req, JsonConvert.SerializeObject(dados,
                new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver() }));
            return await pull.WaitAsync(TimeSpan.FromSeconds(5));
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            var dados = Saida();
            dados.Products![0].UnitMeasure = "KG";
            dados.OwnerAdjustments![0].QuantityRemoved = 0.2;
            Movimento(db, "SAIDA", 0.1, Contagem.AddMinutes(-5));
            Movimento(db, "SAIDA", 0.2, Contagem.AddMinutes(-3));
            dados.StoreProducts![0].Quantity = dados.OwnerAdjustments[0].Quantity = 0.299;
            Checa(!await Reler(sync, dados, true), "um grama em falta impede a carga");
            dados.StoreProducts[0].Quantity = dados.OwnerAdjustments[0].Quantity = 0.3;
            Checa(await Reler(sync, dados, true) && db.Find<Product>("p").LocalStockQuantity == 0,
                "0,300 kg cobre as saídas pendentes de 0,100 e 0,200 kg sem saldo residual");
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            db.Execute("UPDATE Product SET LocalStockQuantity=90 WHERE Id='p'");
            Movimento(db, "SAIDA", 10, Contagem.AddMinutes(-10), "v", "VENDA");
            var dados = Saida();
            dados.OwnerAdjustments![0].IsWaste = true;
            dados.OwnerAdjustments[0].QuantityRemoved = null;
            Checa(!await Reler(sync, dados) && db.Find<Product>("p").LocalStockQuantity == 90,
                "perda sem quantidade de saída não substitui o saldo");
            dados.OwnerAdjustments[0].QuantityRemoved = 20;
            await Puxar(servidor, sync, dados);
            await Puxar(servidor, sync, dados);
            var perda = db.Table<StockMovement>().Where(m => m.Reason == "PERDA").Single();
            Checa(perda.Type == "SAIDA" && perda.Quantity == 20 && perda.IsSynced &&
                perda.BalanceBefore == 90 && perda.BalanceAfter == 70 && db.Find<Product>("p").LocalStockQuantity == 70,
                "perda lançada pelo dono baixa só uma vez, preserva a venda offline e identifica o motivo");
            Checa(db.Table<StockMovement>().Where(m => !m.IsSynced).Count() == 1 &&
                db.Table<AppliedOwnerAdjustment>().Count() == 1, "só a venda local continua pendente");
        }

        foreach (bool semear in new[] { true, false })
        {
            using var sync = new SyncService(Banco(), new Sessao("u", "ATENDENTE", "a", "t"));
            var leitura = sync.PullUpdatesAsync("t", "a", semear);
            var req = await servidor.Receber();
            Checa(req.Request.Headers["X-PDV-Estoque"] == "2", "leitura informa suporte a expedições");
            await ServidorLocal.Responder(req, "{\"error\":\"update_required\"}");
            Checa(!await leitura && sync.LastError.Contains("Atualize o PDV") &&
                !await sync.PushStockSnapshotAsync("t", "a"), "versão incompatível exige atualização antes de enviar saldo");
        }

        foreach (bool primeiraCarga in new[] { true, false })
        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            var dados = Saida();
            dados.OwnerAdjustments!.Insert(0, new OwnerStockAdjustmentDto {
                Id = "base", ProductId = "p", Quantity = 100, CreatedAt = Contagem.AddDays(-1) });
            if (primeiraCarga) Movimento(db, "SAIDA", 10, Contagem.AddMinutes(-5));
            else db.Delete<Product>("p");
            await Puxar(servidor, sync, dados, primeiraCarga);
            await Puxar(servidor, sync, dados);
            Checa(db.Find<Product>("p").LocalStockQuantity == (primeiraCarga ? 70 : 80)
                && db.Find<AppliedOwnerAdjustment>("aj") != null, "saldo inicial já inclui expedição, preserva pendências");
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            var inicial = Cadastros();
            inicial.Revisao = "antes-expedicao";
            inicial.OwnerAdjustments!.Clear();
            inicial.StoreProducts![0].Quantity = 100;
            await Puxar(servidor, sync, inicial, true);
            Checa(await sync.PushStockSnapshotAsync("t","a"), "confere base da produção");

            Venda(db, Contagem.AddHours(-1));
            db.Execute("UPDATE SaleItem SET Quantity=10 WHERE SaleId='v'");
            Movimento(db, "SAIDA", 10, Contagem.AddHours(-1), "v", "VENDA");
            db.Execute("UPDATE Product SET LocalStockQuantity=90 WHERE Id='p'");
            var envio = sync.PushSalesAsync("t","a");
            var (venda, _) = await ReceberLote(servidor);
            await ServidorLocal.Responder(venda, "{\"sales\":1,\"items\":1,\"movements\":1}");
            Checa(await envio, "histórico da venda offline confirmado");
            await Puxar(servidor, sync, inicial);
            foreach (bool conflito in new[] { true, false })
            {
                var publicacao = sync.PushStockSnapshotAsync("t", "a");
                var req = await servidor.Receber();
                var corpo = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
                var linha = corpo["p_payload"]!["stock"]![0]!;
                Checa((double)linha["expectedQuantity"]! == (conflito ? 100 : 80)
                    && (double)linha["quantity"]! == (conflito ? 90 : 70), "saldo lido e saldo local viajam juntos");
                await ServidorLocal.Responder(req, conflito ? "{\"error\":\"stock_conflict\",\"stock\":1}" : "{\"stock\":1}");
                Checa(await publicacao != conflito && sync.PodeTrocarDeLoja("b").Ok != conflito, "não confirma foto desatualizada");
                Checa(!await sync.PushStockSnapshotAsync("t", "a").WaitAsync(TimeSpan.FromSeconds(1)), "nova foto exige releitura");
                var atualizado = Saida();
                if (!conflito) atualizado.StoreProducts![0].Quantity = 70;
                Checa(await Reler(sync, atualizado), "atualiza catálogo após expedição");
                Checa(db.Find<Product>("p").LocalStockQuantity == 70, "aplica expedição uma vez sem perder a venda");
            }
            var mov = db.Table<StockMovement>().Where(m => m.Reason == "EXPEDICAO").Single();
            Checa(mov.Type == "SAIDA" && mov.Quantity == 20 && mov.IsSynced && mov.BalanceBefore == 90
                && mov.BalanceAfter == 70 && sync.LerFila().Vazia, "movimento auditável não volta à fila");
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            db.Execute("UPDATE Product SET LocalStockQuantity=100");
            var dados = Saida();
            await Puxar(servidor, sync, dados);
            Checa(await sync.PushStockSnapshotAsync("t", "a"), "expedição de 20 confirmada em 80");
            Venda(db, Contagem.AddMinutes(1));
            Movimento(db, "SAIDA", 20, Contagem.AddMinutes(1), "v", "VENDA");
            db.Execute("UPDATE Product SET LocalStockQuantity=60");
            foreach (var cancelar in new[] { false, true })
            {
                if (cancelar)
                {
                    db.Execute("UPDATE Sale SET PaymentStatus='CANCELADO', IsSynced=0");
                    Movimento(db, "ENTRADA", 20, Contagem.AddMinutes(2), "v", "CANCELAMENTO_VENDA");
                    db.Execute("UPDATE Product SET LocalStockQuantity=80");
                    dados.StoreProducts![0].Quantity = 60;
                    dados.Revisao = "apos-venda";
                }
                var envio = sync.PushSalesAsync("t","a");
                var (venda, _) = await ReceberLote(servidor);
                await ServidorLocal.Responder(venda, cancelar
                    ? "{\"sales\":1,\"items\":0,\"movements\":2}" : "{\"sales\":1,\"items\":1,\"movements\":1}");
                Checa(await envio, "confirma venda ou estorno sem reenviar expedição");
                await Puxar(servidor, sync, dados);
                var foto = sync.PushStockSnapshotAsync("t", "a");
                Checa(!foto.IsCompleted, "estorno após resposta perdida não se confunde com caixa ocioso: " + sync.LastError);
                var req = await servidor.Receber();
                var json = JObject.Parse(await new StreamReader(req.Request.InputStream).ReadToEndAsync());
                var atual = json["p_payload"]!["stock"]![0]!;
                Checa((double)atual["quantity"]! == (cancelar ? 80 : 60)
                    && (double)atual["expectedQuantity"]! == (cancelar ? 60 : 80), "estorno repõe só a venda cancelada");
                await ServidorLocal.Responder(req, cancelar ? "{\"stock\":1}" : "");
                Checa(await foto == cancelar, "resposta vazia mantém a foto pendente até a releitura");
            }
            Checa(db.Table<StockMovement>().Count() == 3 && db.Table<AppliedOwnerAdjustment>().Count() == 1
                && sync.PodeTrocarDeLoja("b").Ok, "expedição, venda e cancelamento reconciliados uma vez");
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            db.Execute("UPDATE Product SET LocalStockQuantity=5 WHERE Id='p'");
            var dados = Saida();
            dados.OwnerAdjustments!.Insert(0, new OwnerStockAdjustmentDto {
                Id = "entrada", ProductId = "p", QuantityAdded = 2, Quantity = 100, CreatedAt = Contagem.AddMinutes(-5) });
            Checa(!await Reler(sync, dados) && sync.LastError.Contains("insuficiente"), "conflito local indica a expedição");
            Checa(!await sync.PushStockSnapshotAsync("t","a").WaitAsync(TimeSpan.FromSeconds(1)), "conflito impede publicar saldo");
            Checa(db.Find<Product>("p").LocalStockQuantity == 5 && db.Table<StockMovement>().Count() == 0
                && db.Table<AppliedOwnerAdjustment>().Count() == 0, "falta local não zera estoque nem confirma parcialmente");
            dados.OwnerAdjustments.Add(new OwnerStockAdjustmentDto {
                Id = "recontagem", ProductId = "p", Quantity = 4, CreatedAt = Contagem.AddHours(1) });
            dados.StoreProducts![0].Quantity = 4;
            Checa(await Reler(sync, dados) && db.Find<Product>("p").LocalStockQuantity == 4,
                "nova contagem física do dono resolve a pendência");
        }

        {
            var db = Banco();
            using var sync = new SyncService(db, new Sessao("u", "ATENDENTE", "a", "t"));
            foreach (var valor in new[] { -1.0, 0, double.PositiveInfinity, double.NaN, 20 })
            {
                var dados = Saida();
                dados.OwnerAdjustments![0].QuantityRemoved = valor;
                if (valor == 20) dados.OwnerAdjustments[0].QuantityAdded = 10;
                Checa(!await Reler(sync, dados), "expedição inválida ou ambígua recusada");
            }
            Movimento(db, "SAIDA", 90, Contagem.AddMinutes(-10));
            Checa(!await Reler(sync, Saida(), true) && sync.LastError.Contains("insuficiente")
                && db.Find<Product>("p").LocalStockQuantity == 50 && db.Table<AppliedOwnerAdjustment>().Count() == 0,
                "semeadura não grava saldo negativo após vendas pendentes");
        }
    }
}
