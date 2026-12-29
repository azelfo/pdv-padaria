using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using SQLite;
using Newtonsoft.Json;
using PdvPadaria.Models;

namespace PdvPadaria.Services
{
    public partial class SyncService : IDisposable
    {
        public string LastError { get; private set; } = string.Empty;
        private readonly SQLiteConnection _dbConnection;
        private readonly string _storeToken;

        // HttpClient ÚNICO e compartilhado entre todos os syncs. Um SyncService é criado a cada
        // ciclo de 60s; criar um HttpClient por ciclo esgota sockets (TIME_WAIT). Estático resolve.
        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private string _supabaseUrl = string.Empty;
        private string _supabaseAnonKey = string.Empty;

        /// <summary>Sessão dona deste sincronizador. Sem ela não existe instância.</summary>
        public Sessao Sessao { get; }

        public SyncService(SQLiteConnection dbConnection, Sessao sessao)
        {
            // Exigir a sessão no construtor é o que transforma "lembrar de passar a loja"
            // numa regra do compilador: não há como montar um sincronizador sem contexto.
            Sessao = sessao ?? throw new ArgumentNullException(nameof(sessao));
            _storeToken = Sessao.ExecutarSeAtiva(StoreIdentityService.TokenAtual);

            _dbConnection = dbConnection;
            // Espera até 5s por locks (concorrência com a conexão de vendas) em vez de falhar na hora.
            _dbConnection.BusyTimeout = TimeSpan.FromSeconds(5);
            _dbConnection.Execute("CREATE TABLE IF NOT EXISTS SaldoPendente (StoreId TEXT PRIMARY KEY NOT NULL, Revisao TEXT NOT NULL)");

            CarregarConfiguracao();
        }

        // Fecha a conexão SQLite criada para este ciclo de sync (evita vazar handles).
        public void Dispose()
        {
            try { _dbConnection?.Close(); } catch { }
            try { _dbConnection?.Dispose(); } catch { }
        }

        // Carrega configurações diretamente do arquivo .env local para falar com o Supabase
        private void CarregarConfiguracao()
        {
            _supabaseUrl = EnvService.Get("SUPABASE_URL");
            _supabaseAnonKey = EnvService.Get("SUPABASE_ANON_KEY");
        }

        #region Leitura das respostas das RPCs de escrita

        /// <summary>
        /// Traduz o CORPO de uma resposta das RPCs de escrita (push_vendas / push_estoque)
        /// em uma mensagem de erro, ou null se a gravação foi aceita.
        ///
        /// Existe porque essas funções devolvem HTTP 200 mesmo quando recusam o envio: o
        /// motivo vem dentro do JSON, em {"error": "..."}. Enquanto o PDV olhava só o status
        /// HTTP, uma recusa passava por sucesso — as vendas eram marcadas como enviadas e
        /// apagadas da fila, e o estoque nunca chegava ao painel.
        /// </summary>
        private string? ErroDaResposta(string corpo, params (string campo, int minimo, int maximo)[] contagens)
        {
            if (string.IsNullOrWhiteSpace(corpo))
                return "A nuvem nao confirmou o envio. As operacoes continuam na fila local.";

            Newtonsoft.Json.Linq.JObject? obj;
            try
            {
                obj = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(corpo);
            }
            catch
            {
                return "A nuvem devolveu uma resposta invalida. As operacoes continuam na fila local.";
            }

            if (obj == null)
                return "A nuvem devolveu uma resposta invalida. As operacoes continuam na fila local.";

            string codigo = obj["error"]?.ToString() ?? string.Empty;
            if (codigo == "invalid_token")
            {
                Sessao.ExecutarSeAtiva(StoreIdentityService.MarcarTokenInvalido);
                return "A credencial de sincronizacao desta maquina nao vale mais. " +
                       "Enquanto isso, NENHUMA venda e NENHUM estoque deste caixa sobe para a nuvem. " +
                       "Para resolver: com a internet funcionando, saia e entre de novo. " +
                       "O caixa renova a credencial sozinho.";
            }

            if (codigo == "venda_de_outra_loja")
                return "Ha venda na fila que foi feita em OUTRA loja. Ela nao pode subir " +
                       "enquanto este caixa estiver operando pela loja atual — subiria " +
                       "carimbada na loja errada. Entre com o usuario da loja onde essa " +
                       "venda foi feita para ela subir, e depois volte.";

            if (codigo == "stock_conflict")
                return "O estoque mudou na nuvem durante o envio. Sincronize novamente para conferir o novo saldo.";

            if (codigo == "update_required")
                return "Atualize o PDV para sincronizar as entradas e saídas de produção desta loja. O saldo local foi preservado.";

            if (!string.IsNullOrEmpty(codigo))
                return $"A nuvem recusou o envio: {codigo}";

            foreach (var (campo, minimo, maximo) in contagens)
            {
                var valor = obj[campo];
                if (valor?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
                    || !int.TryParse(valor.ToString(), out int recebido) || recebido < minimo || recebido > maximo)
                    return $"A nuvem não confirmou a quantidade de {campo}. As operações continuam na fila local.";
            }

            return null;
        }

        #endregion

        #region Métodos de Push (Envio de Vendas locais para a Nuvem)

        /// <summary>
        /// Envia todas as vendas locais pendentes diretamente para o banco do Supabase
        /// </summary>
        public async Task<bool> PushSalesAsync(string tenantId, string storeId)
        {
            LastError = string.Empty;
            if (string.IsNullOrWhiteSpace(storeId) || storeId != Sessao.LojaId || tenantId != Sessao.RedeId)
            {
                LastError = "A loja ou a rede da fila não corresponde à sessão atual.";
                return false;
            }

            if (string.IsNullOrEmpty(_supabaseUrl) || string.IsNullOrEmpty(_supabaseAnonKey))
            {
                LastError = "Faltam SUPABASE_URL ou SUPABASE_ANON_KEY no arquivo .env desta maquina.";
                System.Diagnostics.Debug.WriteLine("[Push Error]: Credenciais do Supabase ausentes no .env");
                return false;
            }

            try
            {
                const int limite = 50;
                while (true)
                {
                    Sessao.GarantirAtiva();
                    List<Sale> vendas = null!;
                    List<StockMovement> movimentos = null!;
                    var itens = new List<SaleItem>();

                    // Venda e estorno precisam refletir o mesmo instante. A transação termina antes do HTTP.
                    _dbConnection.RunInTransaction(() =>
                    {
                        vendas = _dbConnection.Query<Sale>(
                            "SELECT * FROM Sale WHERE StoreId = ? AND IsSynced = 0 ORDER BY SaleDate, Id LIMIT ?",
                            storeId, limite);
                        movimentos = _dbConnection.Query<StockMovement>(
                            "SELECT * FROM StockMovement WHERE StoreId = ? AND IsSynced = 0 " +
                            "AND COALESCE(SaleId, '') = '' ORDER BY CreatedAt, Id LIMIT ?", storeId, limite);
                        if (vendas.Count == 0)
                        {
                            if (movimentos.Count == 0 && _dbConnection.ExecuteScalar<int>(
                                "SELECT EXISTS(SELECT 1 FROM StockMovement WHERE StoreId = ? AND IsSynced = 0)", storeId) != 0)
                                throw new InvalidOperationException("Há movimentos pendentes sem uma venda na fila desta loja.");
                            return;
                        }

                        var ids = vendas.Select(v => v.Id).ToList();
                        itens = _dbConnection.Table<SaleItem>().Where(i => ids.Contains(i.SaleId)).ToList();
                        movimentos.AddRange(_dbConnection.Table<StockMovement>()
                            .Where(m => m.StoreId == storeId && ids.Contains(m.SaleId!)).ToList());
                    });

                    if (vendas.Count == 0 && movimentos.Count == 0) return true;
                    if (!await PushVendasRpcAsync(vendas, itens, movimentos)) return false;

                    // Se houve cancelamento durante o HTTP, o novo estado e o estorno seguem no próximo lote.
                    Sessao.ExecutarSeAtiva(() =>
                    {
                        _dbConnection.RunInTransaction(() =>
                        {
                            DateTime agora = DateTime.Now;
                            foreach (var grupo in vendas.GroupBy(v => v.PaymentStatus))
                                ConfirmarIds("UPDATE Sale SET IsSynced = 1, SyncedAt = ? " +
                                    "WHERE StoreId = ? AND IsSynced = 0 AND PaymentStatus IS ?",
                                    grupo.Select(v => v.Id), agora, storeId, grupo.Key);
                            ConfirmarIds("UPDATE StockMovement SET IsSynced = 1, SyncedAt = ? " +
                                "WHERE StoreId = ? AND IsSynced = 0", movimentos.Select(m => m.Id), agora, storeId);
                            // push_vendas confirma o histórico. O saldo ainda depende de push_estoque.
                            MarcarSaldoPendente(storeId);
                        });
                        // O estorno pode devolver o último saldo confirmado mesmo com venda publicada sem resposta.
                        foreach (var mov in movimentos)
                            if (!mov.IsSynced) Sessao.SaldosConfirmados?.Remove(mov.ProductId);
                    });
                }

            }
            catch (Exception ex)
            {
                // Sem isto o caixa mostrava "Falha na sincronizacao:" e nada depois: erro
                // sem motivo, que nao da ao operador nem como descrever o que aconteceu.
                if (string.IsNullOrEmpty(LastError)) LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[Push Error]: {ex.Message}");
                return false;
            }
        }

        private void ConfirmarIds(string sql, IEnumerable<string> ids, params object[] parametros)
        {
            // Um lote de vendas pode conter mais movimentos que o limite de parâmetros do SQLite.
            var todos = ids.ToArray();
            for (int i = 0; i < todos.Length; i += 500)
            {
                var parte = todos.Skip(i).Take(500).ToArray();
                var marcadores = string.Join(",", parte.Select(_ => "?"));
                _dbConnection.Execute(sql + $" AND Id IN ({marcadores})", parametros.Concat(parte).ToArray());
            }
        }

        // Envia vendas/itens/movimentos num único payload para a função RPC push_vendas.
        // A função grava server-side (security definer), então a anon key não precisa
        // de permissão de escrita direta nas tabelas — fica só com EXECUTE na função.
        private async Task<bool> PushVendasRpcAsync(List<Sale> sales, List<SaleItem> items, List<StockMovement> movements)
        {
            try
            {
                // Token da loja: o servidor carimba storeId/tenantId a partir dele (ignora o payload).
                string storeToken = _storeToken;
                if (string.IsNullOrEmpty(storeToken))
                {
                    LastError = "Esta maquina ainda nao tem credencial de sincronizacao. " +
                                "Entre com o usuario desta loja estando conectado a internet.";
                    return false;
                }

                // Mapeia classes C# (PascalCase) para colunas do Postgres (camelCase)
                var settings = new JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                };
                var body = new
                {
                    p_payload = new
                    {
                        sales = sales,
                        items = items,
                        movements = movements
                    },
                    p_token = storeToken
                };
                var requestBody = JsonConvert.SerializeObject(body, settings);
                var content = new StringContent(requestBody, Encoding.UTF8, "application/json");

                var url = $"{_supabaseUrl.TrimEnd('/')}/rest/v1/rpc/push_vendas";
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Content = content;
                    request.Headers.Add("apikey", _supabaseAnonKey);
                    request.Headers.Add("Authorization", $"Bearer {_supabaseAnonKey}");

                    using var response = await Sessao.ExecutarSeAtiva(
                        () => _httpClient.SendAsync(request, Sessao.Cancelamento));
                    string corpo = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        LastError = $"Erro HTTP {response.StatusCode} no push_vendas: {corpo}";
                        System.Diagnostics.Debug.WriteLine($"[Supabase RPC Error]: {LastError}");
                        return false;
                    }

                    // A funcao push_vendas devolve HTTP 200 mesmo quando RECUSA o envio
                    // (ex.: {"error":"invalid_token"}). Confiar so no status HTTP fazia o
                    // PDV marcar as vendas como sincronizadas e nunca mais tentar de novo:
                    // a venda sumia de vez. O erro tem que vir do CORPO da resposta.
                    // A RPC atualiza vendas e movimentos repetidos, mas ignora itens já inseridos.
                    string? erroRpc = ErroDaResposta(corpo, ("sales", sales.Count, sales.Count),
                        ("items", 0, items.Count), ("movements", movements.Count, movements.Count));
                    if (erroRpc != null)
                    {
                        LastError = erroRpc;
                        System.Diagnostics.Debug.WriteLine($"[Supabase RPC push_vendas recusado]: {corpo}");
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[Supabase RPC push_vendas Error]: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Push de estoque (protocolo legado)

        private Dictionary<string, StoreProductDto>? _estoqueLido;

        private string MarcarSaldoPendente(string storeId)
        {
            string revisao = Guid.NewGuid().ToString("N");
            _dbConnection.Execute("INSERT OR REPLACE INTO SaldoPendente (StoreId, Revisao) VALUES (?, ?)", storeId, revisao);
            return revisao;
        }

        /// <summary>
        /// Publica a foto absoluta do estoque local na RPC legada push_estoque.
        /// A loja e derivada do token no servidor; o storeId serve apenas para impedir
        /// que uma maquina ainda sem identidade publique uma foto sem destino conhecido.
        /// </summary>
        public async Task<bool> PushStockSnapshotAsync(string tenantId, string storeId)
        {
            var estoqueLido = _estoqueLido;
            if (estoqueLido == null)
            {
                if (string.IsNullOrEmpty(LastError)) LastError = "Atualize o estoque da loja antes de enviar o saldo.";
                return false;
            }
            _estoqueLido = null;
            if (string.IsNullOrEmpty(_supabaseUrl) || string.IsNullOrEmpty(_supabaseAnonKey))
            {
                LastError = "Credenciais do Supabase ausentes.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(storeId) || storeId != Sessao.LojaId || tenantId != Sessao.RedeId)
            {
                LastError = "A loja do estoque não corresponde à sessão atual.";
                return false;
            }

            string storeToken = _storeToken;
            if (string.IsNullOrWhiteSpace(storeToken))
            {
                LastError = "Esta maquina ainda nao tem credencial de sincronizacao. " +
                            "Entre com o usuario desta loja estando conectado a internet.";
                return false;
            }

            try
            {
                List<Product> products = null!;
                List<Product> alterados = null!;
                string? revisao = null;
                // A revisão precisa corresponder exatamente aos saldos lidos, mesmo com outra venda em curso.
                Sessao.ExecutarSeAtiva(() => _dbConnection.RunInTransaction(() =>
                {
                    products = _dbConnection.Table<Product>().Where(p => p.TenantId == tenantId).ToList();
                    // Um produto inativo pode sobreviver só no histórico local. A RPC não aceita esse ID.
                    if (Sessao.CadastrosAplicados?.Products is List<Product> catalogo)
                    {
                        var ids = new HashSet<string>(catalogo.Select(p => p.Id));
                        products.RemoveAll(p => !p.Active && !ids.Contains(p.Id));
                    }

                    alterados = products.Where(p =>
                        !estoqueLido.TryGetValue(p.Id, out var saldo) || saldo.Quantity != p.LocalStockQuantity).ToList();
                    if (alterados.Count > 0 && Sessao.CadastrosAplicados != null)
                        Sessao.CadastrosAplicados.Revisao = null;

                    // Um caixa ocioso não deve desfazer uma atualização de outro terminal desta loja.
                    var anteriores = Sessao.SaldosConfirmados;
                    if (anteriores != null && alterados.Any(p =>
                        anteriores.TryGetValue(p.Id, out var confirmado) && confirmado == p.LocalStockQuantity &&
                        estoqueLido.ContainsKey(p.Id)))
                        throw new InvalidOperationException("O estoque mudou em outro caixa. Confira os saldos da loja no painel antes de continuar.");

                    revisao = alterados.Count > 0 ? MarcarSaldoPendente(storeId)
                        : _dbConnection.ExecuteScalar<string>("SELECT Revisao FROM SaldoPendente WHERE StoreId = ?", storeId);
                }));
                if (products.Count == 0 && revisao != null)
                {
                    LastError = "Não há produtos para conferir o saldo pendente desta loja.";
                    return false;
                }
                void ConfirmarSaldos() => Sessao.ExecutarSeAtiva(() => {
                    // Uma venda posterior à leitura está na fila ou já gerou uma revisão diferente.
                    if (revisao != null)
                        _dbConnection.Execute(
                            "DELETE FROM SaldoPendente WHERE StoreId = ? AND Revisao = ? " +
                            "AND NOT EXISTS (SELECT 1 FROM Sale WHERE StoreId = ? AND IsSynced = 0) " +
                            "AND NOT EXISTS (SELECT 1 FROM StockMovement WHERE StoreId = ? AND IsSynced = 0)",
                            storeId, revisao, storeId, storeId);
                    Sessao.SaldosConfirmados = products.ToDictionary(p => p.Id, p => p.LocalStockQuantity);
                });
                if (alterados.Count == 0)
                {
                    ConfirmarSaldos();
                    return true;
                }

                // A RPC compara o saldo sob bloqueio antes de gravar. Nulo exige que a linha ainda não exista.
                var snapshot = alterados.Select(p => new
                {
                    ProductId = p.Id,
                    Quantity = p.LocalStockQuantity,
                    ExpectedQuantity = estoqueLido.TryGetValue(p.Id, out var saldo) ? saldo.Quantity : (double?)null
                }).ToList();
                var settings = new JsonSerializerSettings
                {
                    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                };
                var body = new { p_payload = new { stock = snapshot }, p_token = storeToken };
                var content = new StringContent(
                    JsonConvert.SerializeObject(body, settings), Encoding.UTF8, "application/json");

                var url = $"{_supabaseUrl.TrimEnd('/')}/rest/v1/rpc/push_estoque";
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Content = content;
                    request.Headers.Add("apikey", _supabaseAnonKey);
                    request.Headers.Add("Authorization", $"Bearer {_supabaseAnonKey}");

                    using var response = await Sessao.ExecutarSeAtiva(
                        () => _httpClient.SendAsync(request, Sessao.Cancelamento));
                    string corpo = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                    {
                        LastError = $"Erro HTTP {response.StatusCode} no push_estoque: {corpo}";
                        System.Diagnostics.Debug.WriteLine($"[Supabase RPC push_estoque Error]: {LastError}");
                        return false;
                    }

                    string? erroRpc = ErroDaResposta(corpo, ("stock", snapshot.Count, snapshot.Count));
                    if (erroRpc != null)
                    {
                        LastError = erroRpc;
                        System.Diagnostics.Debug.WriteLine($"[Supabase RPC push_estoque recusado]: {corpo}");
                        return false;
                    }

                    ConfirmarSaldos();
                    return true;
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[Push Estoque Error]: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Troca de loja desta máquina

        /// <summary>
        /// Confere se esta máquina pode virar caixa de outra loja.
        ///
        /// A credencial troca no login, mas o SQLite também guarda o ESTOQUE. Antes de baixar
        /// o saldo da loja nova, precisamos garantir que não há operação antiga esperando.
        ///
        /// Pendencias da loja que esta entrando sao preservadas e reaplicadas sobre o snapshot
        /// correto. A troca so e recusada se houver operacao de OUTRA loja: ela nao pode subir
        /// usando a credencial nova.
        ///
        /// Não apaga nada. O histórico sincronizado pode continuar no SQLite, separado pelo
        /// StoreId, e o saldo da loja nova é semeado somente depois do registro funcionar.
        /// </summary>
        public (bool Ok, string Motivo) PodeTrocarDeLoja(string storeId)
        {
            try
            {
                Sessao.GarantirAtiva();
                // Pendencias da propria loja podem ser preservadas: o pull de semeadura
                // baixa o snapshot correto e reaplica somente os deltas desses movimentos.
                // O que nao pode e levar operacoes de OUTRA loja junto com a troca.
                int vendasPendentes = _dbConnection.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM Sale WHERE IsSynced = 0 " +
                    "AND (StoreId IS NULL OR StoreId = '' OR StoreId <> ?)", storeId);
                int movimentosPendentes = _dbConnection.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM StockMovement WHERE IsSynced = 0 " +
                    "AND (StoreId IS NULL OR StoreId = '' OR StoreId <> ?)", storeId);

                if (vendasPendentes > 0 || movimentosPendentes > 0)
                {
                    return (false,
                        $"Esta maquina ainda tem {vendasPendentes} venda(s) e {movimentosPendentes} " +
                        "movimento(s) de estoque de outra loja esperando para subir. " +
                        "Conecte a internet e espere a sincronizacao terminar antes de usar " +
                        "esta maquina em outra loja.");
                }

                if (_dbConnection.ExecuteScalar<int>(
                    "SELECT EXISTS(SELECT 1 FROM SaldoPendente WHERE StoreId <> ?)", storeId) != 0)
                    return (false, "O saldo de estoque da loja anterior ainda não foi confirmado. " +
                        "Entre nessa loja com internet e sincronize antes de trocar.");

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PodeTrocarDeLoja]: {ex.Message}");
                return (false, "Nao foi possivel conferir a troca de loja: " + ex.Message);
            }
        }

        #endregion

        #region Métodos de Pull (Recebimento de cadastros e estoques da nuvem)

        /// <summary>
        /// Atualiza os cadastros sem reescrever o saldo local durante o ciclo normal.
        /// A foto da nuvem so vira saldo quando a maquina e vinculada pela primeira vez
        /// ou troca de loja explicitamente.
        /// </summary>
        public async Task<bool> PullUpdatesAsync(
            string tenantId, string storeId, bool semearEstoqueDaNuvem = false)
        {
            _estoqueLido = null;
            LastError = string.Empty;
            if (string.IsNullOrWhiteSpace(storeId) || storeId != Sessao.LojaId || tenantId != Sessao.RedeId)
            {
                LastError = "A loja dos cadastros não corresponde à sessão atual.";
                return false;
            }
            if (string.IsNullOrEmpty(_supabaseUrl) || string.IsNullOrEmpty(_supabaseAnonKey))
            {
                LastError = "Credenciais do Supabase ausentes.";
                return false;
            }

            try
            {
                // Uma chamada só, recortada pelo servidor. Antes eram cinco consultas às
                // tabelas, cada uma levando o recorte de rede como parâmetro na URL — ou
                // seja, o recorte era escolha do cliente, e qualquer portador da chave
                // pública lia todas as redes. Aqui a loja vem do TOKEN, igual à escrita.
                var anterior = semearEstoqueDaNuvem ? null : Sessao.CadastrosAplicados;
                var revisao = anterior?.Revisao;
                // Uma leitura incompleta deve pedir o catálogo completo na próxima tentativa.
                Sessao.ExecutarSeAtiva(() =>
                {
                    if (Sessao.CadastrosAplicados != null) Sessao.CadastrosAplicados.Revisao = null;
                });
                var cadastros = await ObterCadastrosAsync(storeId, revisao, semearEstoqueDaNuvem);
                if (cadastros == null) return false;
                if (cadastros.TenantId != tenantId)
                {
                    LastError = "A rede retornada não corresponde à sessão atual.";
                    return false;
                }
                if (cadastros.SemAlteracao)
                {
                    if (anterior?.StoreProducts == null || string.IsNullOrEmpty(revisao)
                        || cadastros.Revisao != revisao)
                    {
                        LastError = "A nuvem não confirmou a revisão dos cadastros.";
                        return false;
                    }
                    Sessao.ExecutarSeAtiva(() =>
                    {
                        _estoqueLido = anterior.StoreProducts.ToDictionary(sp => sp.ProductId);
                        anterior.Revisao = revisao;
                    });
                    return true;
                }

                var categories = cadastros.Categories;
                var products = cadastros.Products;
                var storeProducts = cadastros.StoreProducts;
                var breadConfigs = cadastros.BreadConfigs;

                if (products == null || storeProducts == null || breadConfigs == null ||
                    categories == null || cadastros.OwnerAdjustments == null ||
                    storeProducts.Any(p => p.StoreId != storeId) || products.Any(p => p.TenantId != tenantId) ||
                    categories.Any(c => c.TenantId != tenantId) || breadConfigs.Any(b => b.StoreId != storeId) ||
                    cadastros.OwnerAdjustments.Any(a => (a.IsWaste == true && !a.QuantityRemoved.HasValue) || a.TemDelta &&
                        (string.IsNullOrWhiteSpace(a.Id) || string.IsNullOrWhiteSpace(a.ProductId) ||
                         a.QuantityAdded is double extra && (extra < 0 || double.IsNaN(extra) || double.IsInfinity(extra)) ||
                         a.QuantityRemoved is double saida && (a.QuantityAdded.HasValue || !(saida > 0) || double.IsInfinity(saida)))))
                {
                    // So preenche se ninguem mais explicou: ObterCadastrosAsync ja pode ter
                    // posto aqui o motivo real (token vencido, por exemplo), que e acionavel.
                    if (string.IsNullOrEmpty(LastError))
                        LastError = "Falha ao carregar cadastro ou estoque da loja.";
                    return false;
                }

                var stockMap = storeProducts.ToDictionary(sp => sp.ProductId);
                if (cadastros.OwnerAdjustments.Any(a => a.QuantityRemoved.HasValue && !stockMap.ContainsKey(a.ProductId)))
                    throw new InvalidOperationException("Saída sem saldo da loja no catálogo. Confira o estoque antes de continuar.");
                // Uma aplicação parcial não pode validar o cache anterior no próximo ciclo.
                Sessao.ExecutarSeAtiva(() => { Sessao.CadastrosAplicados = null; });

                Sessao.ExecutarSeAtiva(() => _dbConnection.RunInTransaction(() =>
                {
                    var deltasPendentes = semearEstoqueDaNuvem
                        ? _dbConnection.Query<StockMovement>(
                                "SELECT * FROM StockMovement WHERE IsSynced = 0 AND StoreId = ?",
                                storeId)
                            .GroupBy(m => m.ProductId)
                            .ToDictionary(g => g.Key, g => g.Sum(DeltaDoMovimento))
                        : new Dictionary<string, decimal>();

                    if (categories != null)
                    {
                        foreach (var cat in categories)
                            _dbConnection.InsertOrReplace(cat);
                    }

                    var saldosBaixados = new HashSet<string>();
                    foreach (var prod in products)
                    {
                        double quantidade = stockMap.TryGetValue(prod.Id, out var saldo)
                            ? saldo.Quantity
                            : 0;
                        double minimo = saldo?.MinStock ?? 0;
                        if (deltasPendentes.TryGetValue(prod.Id, out var deltaPendente))
                            quantidade = (double)((decimal)quantidade + deltaPendente);

                        var existing = _dbConnection.Find<Product>(prod.Id);
                        if (semearEstoqueDaNuvem || existing == null)
                        {
                            if (quantidade < 0)
                                throw new InvalidOperationException($"Estoque insuficiente de {prod.Name} após as operações pendentes. Confira a contagem da loja.");
                            if (saldo != null) saldosBaixados.Add(prod.Id);
                        }
                        if (existing != null)
                        {
                            _dbConnection.Execute(
                                "UPDATE Product SET Name=?, Barcode=?, PriceSale=?, PriceCost=?, Type=?, " +
                                "UnitMeasure=?, Active=?, ImageUrl=?, CategoryId=?, TenantId=?, UpdatedAt=? WHERE Id=?",
                                prod.Name, prod.Barcode, prod.PriceSale, prod.PriceCost, prod.Type,
                                prod.UnitMeasure, prod.Active, prod.ImageUrl, prod.CategoryId, prod.TenantId,
                                DateTime.Now, prod.Id);

                            if (semearEstoqueDaNuvem)
                            {
                                _dbConnection.Execute(
                                    "UPDATE Product SET LocalStockQuantity=?, MinStock=? WHERE Id=?",
                                    quantidade, minimo, prod.Id);
                            }
                        }
                        else if (prod.Active)
                        {
                            prod.LocalStockQuantity = quantidade;
                            prod.MinStock = minimo;
                            _dbConnection.Insert(prod);
                        }
                    }

                    // O saldo baixado já inclui as entradas e expedições. Grave os IDs junto dele.
                    foreach (var aj in cadastros.OwnerAdjustments)
                    {
                        if (saldosBaixados.Contains(aj.ProductId) &&
                            (aj.TemDelta || stockMap[aj.ProductId].UpdatedAt >= aj.CreatedAt))
                            _dbConnection.Execute("INSERT OR IGNORE INTO AppliedOwnerAdjustment (Id) VALUES (?)", aj.Id);
                    }

                    // Uma lista vazia confirmada pelo servidor desativa a tabela anterior desta loja.
                    _dbConnection.Execute("DELETE FROM BreadConfig WHERE StoreId = ?", storeId);
                    if (breadConfigs.Count > 0)
                        _dbConnection.InsertOrReplace(breadConfigs[0]);
                }));

                if (!ApplyOwnerAdjustments(
                        tenantId, storeId, cadastros.OwnerAdjustments,
                        snapshotDaSemeadura: semearEstoqueDaNuvem ? stockMap : null))
                    return false;
                Sessao.ExecutarSeAtiva(() =>
                {
                    _estoqueLido = stockMap;
                    Sessao.CadastrosAplicados = cadastros;
                });
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[Pull Error]: {ex.Message}");
                return false;
            }
        }

        private bool ApplyOwnerAdjustments(
            string tenantId, string storeId,
            List<OwnerStockAdjustmentDto>? ajustes,
            IReadOnlyDictionary<string, StoreProductDto>? snapshotDaSemeadura)
        {
            try
            {
                // Os ajustes vêm no mesmo pacote do catálogo, já recortados pelo servidor.
                if (ajustes == null)
                {
                    LastError = "Falha ao carregar os ajustes de estoque da loja.";
                    return false;
                }
                if (ajustes.Count == 0) return true;

                var movimentados = new HashSet<string>();
                Sessao.ExecutarSeAtiva(() => _dbConnection.RunInTransaction(() =>
                {
                    foreach (var aj in ajustes)
                    {
                        if (string.IsNullOrEmpty(aj.Id)
                            || _dbConnection.Find<AppliedOwnerAdjustment>(aj.Id) != null)
                            continue;

                        bool incorporadoNoSnapshot = snapshotDaSemeadura != null
                            && snapshotDaSemeadura.TryGetValue(aj.ProductId, out var snapshot)
                            && snapshot.UpdatedAt >= aj.CreatedAt;

                        var prod = _dbConnection.Find<Product>(aj.ProductId);
                        // Ajuste posterior a foto baixada ainda precisa ser aplicado; ajuste
                        // anterior ja esta incorporado e e apenas marcado como visto.
                        if (!incorporadoNoSnapshot && prod != null)
                        {
                            DateTime ajusteEm = aj.CreatedAt.Kind == DateTimeKind.Utc
                                ? aj.CreatedAt.ToLocalTime() : aj.CreatedAt;
                            // A baixa por desperdício, como a expedição, preserva as vendas locais.
                            double saldoAnterior = prod.LocalStockQuantity;
                            double saldoFinal = aj.TemDelta
                                ? (double)((decimal)saldoAnterior + (decimal)(aj.QuantityAdded ?? 0) - (decimal)(aj.QuantityRemoved ?? 0))
                                : SaldoAposContagem(aj, storeId, ajusteEm);
                            if (saldoFinal < 0 && aj.QuantityRemoved.HasValue)
                            {
                                // Uma nova contagem física do dono pode resolver a divergência na origem.
                                if (ajustes.Any(a => a.ProductId == aj.ProductId && !a.TemDelta && a.CreatedAt > aj.CreatedAt
                                    && !string.IsNullOrWhiteSpace(a.Id) && _dbConnection.Find<AppliedOwnerAdjustment>(a.Id) == null))
                                {
                                    _dbConnection.Insert(new AppliedOwnerAdjustment { Id = aj.Id });
                                    continue;
                                }
                                var acao = aj.IsWaste == true ? "registrar o desperdício" : "a expedição";
                                throw new InvalidOperationException($"Estoque insuficiente para {acao} de {prod.Name}. " +
                                    $"Saldo local de {saldoAnterior} e saída de {aj.QuantityRemoved}. Confira as vendas e registre a contagem física da loja.");
                            }
                            if (double.IsInfinity(saldoFinal) || double.IsNaN(saldoFinal))
                                throw new InvalidOperationException("Saldo inválido na reposição.");
                            if (aj.MinStock.HasValue)
                                _dbConnection.Execute(
                                    "UPDATE Product SET LocalStockQuantity=?, MinStock=? WHERE Id=?",
                                    saldoFinal, aj.MinStock.Value, aj.ProductId);
                            else
                                _dbConnection.Execute(
                                    "UPDATE Product SET LocalStockQuantity=? WHERE Id=?",
                                    saldoFinal, aj.ProductId);

                            if (Math.Abs(saldoFinal - saldoAnterior) > 0.0001)
                            {
                                if (aj.TemDelta) movimentados.Add(aj.ProductId);
                                _dbConnection.Insert(new StockMovement
                                {
                                    Id = Guid.NewGuid().ToString(),
                                    ProductId = aj.ProductId,
                                    StoreId = storeId,
                                    UserId = aj.CreatedBy ?? string.Empty,
                                    TenantId = tenantId,
                                    Type = saldoFinal >= saldoAnterior ? "ENTRADA" : "SAIDA",
                                    Quantity = Math.Abs(saldoFinal - saldoAnterior),
                                    Reason = aj.IsWaste == true ? "PERDA" : aj.QuantityRemoved.HasValue ? "EXPEDICAO" : "AJUSTE_DONO",
                                    CreatedAt = ajusteEm,
                                    IsSynced = true,
                                    SyncedAt = DateTime.Now,
                                    BalanceBefore = saldoAnterior,
                                    BalanceAfter = saldoFinal
                                });
                            }
                        }

                        _dbConnection.Insert(new AppliedOwnerAdjustment { Id = aj.Id });
                    }
                }));
                // Uma reposição de 10 pode compensar exatamente 10 unidades vendidas offline.
                // O saldo voltou ao anterior, mas o caixa não estava ocioso.
                Sessao.ExecutarSeAtiva(() =>
                {
                    foreach (var id in movimentados) Sessao.SaldosConfirmados?.Remove(id);
                });
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[ApplyOwnerAdjustments Error]: {ex.Message}");
                return false;
            }
        }

        private double SaldoAposContagem(OwnerStockAdjustmentDto aj, string storeId, DateTime ajusteEm)
        {
            decimal deltaDepois = _dbConnection.Query<StockMovement>(
                    "SELECT * FROM StockMovement WHERE ProductId = ? AND StoreId = ? " +
                    "AND CreatedAt > ? AND (Reason IS NULL OR Reason NOT IN ('AJUSTE_DONO','EXPEDICAO','PERDA'))",
                    aj.ProductId, storeId, ajusteEm)
                .Sum(DeltaDoMovimento);

            // Vendas legadas sem movimento ainda precisam reduzir o saldo uma unica vez.
            double vendidoSemMovimento = _dbConnection.ExecuteScalar<double>(
                @"SELECT COALESCE(SUM(si.Quantity), 0)
                    FROM SaleItem si
                    JOIN Sale s ON s.Id = si.SaleId
                   WHERE si.ProductId = ?
                     AND s.StoreId = ?
                     AND s.PaymentStatus = 'APROVADO'
                     AND s.SaleDate > ?
                     AND NOT EXISTS (
                         SELECT 1 FROM StockMovement m
                          WHERE m.SaleId = s.Id AND m.ProductId = si.ProductId
                            AND m.StoreId = s.StoreId AND UPPER(m.Type) = 'SAIDA')",
                aj.ProductId, storeId, ajusteEm);

            return (double)Math.Max(0m, (decimal)aj.Quantity + deltaDepois - (decimal)vendidoSemMovimento);
        }

        private static decimal DeltaDoMovimento(StockMovement movimento)
        {
            // Somar em decimal evita acusar falta em 0,300 kg menos 0,100 e 0,200 kg.
            decimal quantidade = Math.Abs((decimal)movimento.Quantity);
            if (string.Equals(movimento.Type, "ENTRADA", StringComparison.OrdinalIgnoreCase))
                return quantidade;
            if (string.Equals(movimento.Type, "SAIDA", StringComparison.OrdinalIgnoreCase))
                return -quantidade;
            return 0;
        }

        /// <summary>
        /// Baixa catálogo, estoque, tabela do pão e ajustes do dono numa chamada só,
        /// recortados no servidor a partir do token desta máquina.
        ///
        /// Substitui cinco consultas diretas às tabelas. Aquelas dependiam de o cliente
        /// mandar o filtro certo na URL — e quem esquecesse (ou trocasse) o filtro recebia
        /// as linhas de todas as redes, porque a política de leitura era liberada para
        /// qualquer portador da chave pública. Aqui, esquecer não é possível: a loja é
        /// derivada da credencial, do mesmo jeito que já acontece na escrita.
        /// </summary>
        private async Task<CadastrosDto?> ObterCadastrosAsync(string storeIdEsperado, string? revisao, bool semear)
        {
            try
            {
                var rpc = semear ? "pull_cadastros" : "pull_cadastros_condicional";
                var dados = semear ? JsonConvert.SerializeObject(new { p_token = _storeToken })
                    : JsonConvert.SerializeObject(new { p_token = _storeToken, p_revisao = revisao });
                var corpoReq = new StringContent(dados, Encoding.UTF8, "application/json");

                using (var request = new HttpRequestMessage(
                    HttpMethod.Post, $"{_supabaseUrl.TrimEnd('/')}/rest/v1/rpc/{rpc}"))
                {
                    request.Content = corpoReq;
                    request.Headers.Add("X-PDV-Estoque", "2");
                    request.Headers.Add("apikey", _supabaseAnonKey);
                    request.Headers.Add("Authorization", $"Bearer {_supabaseAnonKey}");

                    using var response = await Sessao.ExecutarSeAtiva(
                        () => _httpClient.SendAsync(request, Sessao.Cancelamento));
                    string corpo = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        LastError = $"Erro HTTP {response.StatusCode} no pull_cadastros: {corpo}";
                        return null;
                    }

                    // Mesma armadilha das outras RPCs: recusa vem no corpo, com HTTP 200.
                    string? erro = ErroDaResposta(corpo);
                    if (erro != null)
                    {
                        LastError = erro;
                        return null;
                    }

                    var settings = new JsonSerializerSettings
                    {
                        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
                    };
                    var cadastros = JsonConvert.DeserializeObject<CadastrosDto>(corpo, settings);
                    if (cadastros == null) return null;

                    // O servidor devolve a loja que ELE derivou do token. Se nao for a loja
                    // que este caixa acha que e, os dados sao de outra loja: gravar isso aqui
                    // escreveria o catalogo e o estoque de uma loja sob o nome de outra --
                    // exatamente o incidente de 20/08. A resposta ja trazia o dado; faltava
                    // olhar para ele.
                    if (!string.Equals(cadastros.StoreId, storeIdEsperado, StringComparison.OrdinalIgnoreCase))
                    {
                        LastError = $"A nuvem respondeu pela loja {cadastros.StoreId}, mas este caixa " +
                                    $"opera como {storeIdEsperado}. Nada foi gravado. Saia e entre de novo.";
                        return null;
                    }

                    return cadastros;
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                System.Diagnostics.Debug.WriteLine($"[pull_cadastros]: {ex.Message}");
                return null;
            }
        }

        #endregion
    }

    #region Classes Auxiliares de Transferência de Dados (DTO)

    public class StoreProductDto
    {
        public string ProductId { get; set; } = string.Empty;
        public string StoreId { get; set; } = string.Empty;
        public double Quantity { get; set; }
        public double MinStock { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    // Pacote devolvido por pull_cadastros: tudo que o caixa precisa ler, já recortado
    // pela loja do token. Os nomes batem com as colunas do Postgres via camelCase.
    public class CadastrosDto
    {
        public string? StoreName { get; set; }
        public string? Revisao { get; set; }
        public bool SemAlteracao { get; set; }
        // Sem valor inicial DE PROPOSITO. Lista que ja nasce vazia faz chave ausente ou
        // renomeada no JSON virar "esta loja nao tem nada" em vez de erro: o pull segue
        // adiante, o mapa de estoque fica vazio e a semeadura da troca de loja zera o
        // saldo inteiro achando que confirmou. Nulo aqui e o que deixa a guarda funcionar.
        public string StoreId { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public List<Category>? Categories { get; set; }
        public List<Product>? Products { get; set; }
        public List<StoreProductDto>? StoreProducts { get; set; }
        public List<BreadConfig>? BreadConfigs { get; set; }
        public List<OwnerStockAdjustmentDto>? OwnerAdjustments { get; set; }
    }

    public class OwnerStockAdjustmentDto
    {
        // Ambos nulos identificam contagem absoluta ou ajuste legado.
        public double? QuantityAdded { get; set; }
        public double? QuantityRemoved { get; set; }
        public bool? IsWaste { get; set; }
        internal bool TemDelta => QuantityAdded.HasValue || QuantityRemoved.HasValue;
        public string Id { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public double Quantity { get; set; }
        public double? MinStock { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
    }

    #endregion
}
