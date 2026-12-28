using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PdvPadaria.Services
{
    public partial class SyncService
    {
        public sealed class FilaLocal
        {
            public int Vendas { get; set; }
            public int Movimentos { get; set; }
            public DateTime? UltimaVenda { get; set; }
            public bool Vazia => Vendas == 0 && Movimentos == 0;
        }

        // Um único instante de leitura para os três indicadores, sempre da loja desta sessão.
        public FilaLocal LerFila()
        {
            Sessao.GarantirAtiva();
            return _dbConnection.Query<FilaLocal>(
                "SELECT (SELECT COUNT(*) FROM Sale WHERE StoreId=? AND IsSynced=0) AS Vendas," +
                " (SELECT COUNT(*) FROM StockMovement WHERE StoreId=? AND IsSynced=0) AS Movimentos," +
                " (SELECT MAX(SaleDate) FROM Sale WHERE StoreId=? AND PaymentStatus='APROVADO') AS UltimaVenda",
                Sessao.LojaId, Sessao.LojaId, Sessao.LojaId)[0];
        }

        // Uma falha do monitor não altera as confirmações de vendas e estoque.
        public async Task<bool> InformarCaixaAsync(FilaLocal? fila, string? etapaComErro)
        {
            if (string.IsNullOrWhiteSpace(_storeToken)) return false;
            try
            {
                var terminal = EnvService.Get("TERMINAL_NAME", Environment.MachineName);
                // Várias instalações podem ter o mesmo nome padrão e até compartilhar um token legado.
                if (terminal != Environment.MachineName)
                    terminal = $"{terminal} ({Environment.MachineName})";
                var dados = new
                {
                    terminal,
                    versao = typeof(SyncService).Assembly.GetName().Version!.ToString(3),
                    vendas = fila?.Vendas,
                    movimentos = fila?.Movimentos,
                    ultimaVendaLocal = fila?.UltimaVenda?.ToString("s"),
                    erro = fila == null ? "local" : etapaComErro
                };
                using var prazo = CancellationTokenSource.CreateLinkedTokenSource(Sessao.Cancelamento);
                prazo.CancelAfter(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Post,
                    $"{_supabaseUrl.TrimEnd('/')}/rest/v1/rpc/informar_caixa");
                req.Headers.Add("apikey", _supabaseAnonKey);
                req.Headers.Add("Authorization", $"Bearer {_supabaseAnonKey}");
                req.Content = new StringContent(
                    JsonConvert.SerializeObject(new { p_token = _storeToken, p_dados = dados }),
                    Encoding.UTF8, "application/json");
                using var resposta = await Sessao.ExecutarSeAtiva(() => _httpClient.SendAsync(req, prazo.Token));
                if (!resposta.IsSuccessStatusCode) return false;
                var json = JObject.Parse(await resposta.Content.ReadAsStringAsync());
                return json["error"] == null && json["ok"]?.Type == JTokenType.Boolean && (bool)json["ok"]!;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Monitor de caixas indisponível: {ex.GetType().Name}");
                return false;
            }
        }
    }
}
