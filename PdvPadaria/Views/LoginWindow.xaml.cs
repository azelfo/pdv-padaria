using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Net.Http;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PdvPadaria.Models;
using PdvPadaria.Services;

namespace PdvPadaria.Views
{
    public partial class LoginWindow : Window
    {
        // HttpClient ÚNICO para todos os logins. Reusar evita esgotar sockets (TIME_WAIT 240s no Windows).
        private static readonly System.Net.Http.HttpClient _httpClient = new System.Net.Http.HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        public LoginWindow()
        {
            InitializeComponent();
            
            // Garante foco inicial no campo de e-mail
            EmailInput.Focus();
        }

        // Permite arrastar a janela sem borda clicando em qualquer lugar do fundo
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                DragMove();
            }
        }

        // Fecha a aplicação
        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        // Acesso central, sem registrar caixa, gravar a senha ou trocar a identidade desta máquina.
        private async void EntrarProducao_Click(object sender, RoutedEventArgs e)
        {
            var email = EmailInput.Text.Trim();
            var password = PasswordInput.Password;
            if (email.Length == 0 || password.Length == 0)
            {
                ShowError("Informe o e-mail e a senha.");
                return;
            }
            LoginButton.IsEnabled = ProducaoLoginButton.IsEnabled = false;
            ErrorText.Visibility = Visibility.Collapsed;
            ProducaoLoginButton.Content = "Verificando acesso…";
            try
            {
                var url = EnvService.Get("SUPABASE_URL").TrimEnd('/') + "/rest/v1/rpc/get_producao";
                var key = EnvService.Get("SUPABASE_ANON_KEY");
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Add("apikey", key);
                request.Headers.Add("Authorization", "Bearer " + key);
                request.Content = new StringContent(JsonConvert.SerializeObject(new
                {
                    p_email = email, p_password = password
                }), System.Text.Encoding.UTF8, "application/json");
                using var response = await _httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var dados = JObject.Parse(await response.Content.ReadAsStringAsync());
                if (dados["error"] != null)
                {
                    ShowError((string?)dados["error"] switch
                    {
                        "invalid_credentials" => "E-mail ou senha inválidos.",
                        "forbidden" => "Acesso exclusivo do dono e do padeiro mestre.",
                        _ => "Produção indisponível. Verifique a configuração da loja de origem."
                    });
                    return;
                }
                var perfil = (string?)dados["perfil"];
                var id = (string?)dados["usuarioId"];
                var rede = (string?)dados["redeId"];
                var nome = (string?)dados["usuarioNome"];
                if ((perfil != "DONO" && perfil != "MESTRE") || string.IsNullOrWhiteSpace(id) ||
                    string.IsNullOrWhiteSpace(rede) || string.IsNullOrWhiteSpace(nome))
                {
                    ShowError("O servidor não confirmou o acesso à produção.");
                    return;
                }
                var user = new User { Id = id!, Name = nome!, Email = email, Role = "MESTRE", TenantId = rede! };
                var sessao = new Sessao(user.Id, user.Role, "", user.TenantId);
                new MainWindow(user, new EscopoDeSessao(sessao), email, password).Show();
                Close();
            }
            catch (Exception)
            {
                ShowError("Não foi possível abrir a produção. Confira a internet e tente novamente.");
            }
            finally
            {
                LoginButton.IsEnabled = ProducaoLoginButton.IsEnabled = true;
                ProducaoLoginButton.Content = "Entrar na Produção";
            }
        }

        // Trata o botão de login com fluxo híbrido online-first e fallback offline
        private async void LoginButton_Click(object sender, RoutedEventArgs e)
        {
            var email = EmailInput.Text.Trim();
            var password = PasswordInput.Password;

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            {
                ShowError("Preencha todos os campos obrigatórios.");
                return;
            }

            LoginButton.IsEnabled = ProducaoLoginButton.IsEnabled = false;
            LoginButton.Content = "Entrando...";
            ErrorText.Visibility = Visibility.Collapsed;

            try
            {
                User? user = null;
                bool isOnlineSuccess = false;
                Sessao? sessao = null;   // preenchida no caminho online; o offline monta abaixo

                // 1. Tenta fazer validação Online contra o Supabase (se as chaves estiverem no .env)
                string supabaseUrl = EnvService.Get("SUPABASE_URL");
                string supabaseAnonKey = EnvService.Get("SUPABASE_ANON_KEY");

                if (!string.IsNullOrEmpty(supabaseUrl) && !string.IsNullOrEmpty(supabaseAnonKey))
                {
                    try
                    {
                        // Login server-side: a função RPC verifica a senha no banco
                        // (pgcrypto) e devolve o usuário SEM o hash. A senha nunca é
                        // exposta para a anon key, e o hash não trafega pela rede.
                        var url = $"{supabaseUrl.TrimEnd('/')}/rest/v1/rpc/login_caixa";
                        var rpcBody = new StringContent(
                            JsonConvert.SerializeObject(new { p_email = email, p_senha = password }),
                            System.Text.Encoding.UTF8,
                            "application/json");

                        using var request = new HttpRequestMessage(HttpMethod.Post, url);
                        request.Content = rpcBody;
                        request.Headers.Add("apikey", supabaseAnonKey);
                        request.Headers.Add("Authorization", "Bearer " + supabaseAnonKey);

                        var response = await _httpClient.SendAsync(request);

                        if (response.IsSuccessStatusCode)
                        {
                            var responseText = await response.Content.ReadAsStringAsync();
                            var users = JsonConvert.DeserializeObject<List<User>>(responseText);

                            if (users != null && users.Count > 0)
                            {
                                var onlineUser = users[0];

                                if (string.IsNullOrWhiteSpace(onlineUser.TenantId))
                                {
                                    ShowError("Este usuário não está vinculado a uma rede. Corrija o cadastro antes de usar este caixa.");
                                    return;
                                }

                                // RPC já validou a senha no servidor. Grava localmente
                                // como hash BCrypt (derivado da senha digitada) para
                                // permitir login offline futuro deste operador.
                                onlineUser.Password = PasswordHasher.Hash(password);

                                var connection = App.Database.GetConnection();
                                int produtosDeOutraRede = await connection.ExecuteScalarAsync<int>(
                                    "SELECT COUNT(*) FROM Product WHERE TenantId IS NOT NULL " +
                                    "AND TenantId <> '' AND LOWER(TenantId) <> 'tenant-test' " +
                                    "AND Id NOT IN ('prod-pao-carioca', 'prod-pao-massa-fina') " +
                                    "AND LOWER(TenantId) <> LOWER(?)", onlineUser.TenantId);
                                if (produtosDeOutraRede > 0)
                                {
                                    ShowError("Este computador já pertence a outra rede. Por segurança, use uma instalação separada; nenhum dado local foi alterado.");
                                    return;
                                }
                                await connection.InsertOrReplaceAsync(onlineUser);

                                user = onlineUser;
                                isOnlineSuccess = true;
                            }
                            else
                            {
                                // RPC retorna vazio tanto para senha errada quanto para
                                // e-mail inexistente/inativo (não revela qual dos dois).
                                ShowError("Credenciais inválidas. Verifique sua senha.");
                                return;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Online Auth Network Failure]: {ex.Message}");
                        // Falha de rede/DNS/Timeout: continuará para a autenticação offline local do SQLite
                    }
                }

                // 2. Se a validação online não ocorreu ou falhou por rede, faz fallback para offline (local SQLite)
                if (!isOnlineSuccess)
                {
                    var connection = App.Database.GetConnection();
                    user = await connection.Table<User>()
                                            .Where(u => u.Email == email && u.Active)
                                            .FirstOrDefaultAsync();

                    if (user == null)
                    {
                        ShowError("Usuário não encontrado localmente e sem conexão online.");
                        return;
                    }

                    if (!PasswordHasher.Verify(password, user.Password))
                    {
                        ShowError("Credenciais inválidas. Verifique sua senha.");
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(user.TenantId))
                    {
                        ShowError("Este usuário local não está vinculado a uma rede. Conecte a internet e entre novamente.");
                        return;
                    }

                    // Migracao transparente: se a senha local ainda estava em texto
                    // puro (base antiga), re-grava como hash BCrypt agora.
                    if (PasswordHasher.NeedsUpgrade(user.Password))
                    {
                        user.Password = PasswordHasher.Hash(password);
                        await connection.UpdateAsync(user);
                    }

                    // DONO enxerga todas as lojas da SUA rede, não de outro tenant. O
                    // catálogo local identifica a rede desta instalação mesmo offline.
                    int produtosDeOutraRede = await connection.ExecuteScalarAsync<int>(
                        "SELECT COUNT(*) FROM Product WHERE TenantId IS NOT NULL " +
                        "AND TenantId <> '' AND LOWER(TenantId) <> 'tenant-test' " +
                        "AND Id NOT IN ('prod-pao-carioca', 'prod-pao-massa-fina') " +
                        "AND LOWER(TenantId) <> LOWER(?)", user.TenantId);
                    if (produtosDeOutraRede > 0)
                    {
                        ShowError("Este usuário pertence a outra rede e não pode operar esta instalação offline.");
                        return;
                    }

                    // Um usuário já usado neste PC fica disponível offline, mas isso não
                    // autoriza uma loja a operar o caixa de outra. DONO é global; operador
                    // de loja precisa combinar com a identidade já confirmada da máquina.
                    string lojaDoToken = StoreIdentityService.LojaDoTokenConhecida();
                    string lojaDoEstoque = StoreIdentityService.LojaDoEstoque();
                    if (string.IsNullOrWhiteSpace(lojaDoEstoque))
                    {
                        ShowError("Após esta atualização, a origem do estoque precisa ser confirmada uma vez. Conecte a internet e entre novamente; nenhum dado local será apagado.");
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(lojaDoToken)
                        && !string.IsNullOrWhiteSpace(lojaDoEstoque)
                        && !string.Equals(lojaDoToken, lojaDoEstoque, StringComparison.OrdinalIgnoreCase))
                    {
                        ShowError("Esta máquina está no meio de uma troca de loja. Conecte a internet e entre novamente para concluir sem misturar os estoques.");
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(user.StoreId))
                    {
                        string lojaConhecida = !string.IsNullOrWhiteSpace(lojaDoToken) ? lojaDoToken : lojaDoEstoque;
                        if (!string.IsNullOrWhiteSpace(lojaConhecida)
                            && !string.Equals(lojaConhecida, user.StoreId, StringComparison.OrdinalIgnoreCase))
                        {
                            ShowError("Este usuário pertence a outra loja. Para trocar esta máquina de loja, faça o primeiro acesso com internet.");
                            return;
                        }
                    }
                }

                // 3. Sucesso online: renova a credencial e conclui uma eventual troca de loja.
                if (isOnlineSuccess && user != null)
                {
                    // O login é o momento em que a máquina descobre de que loja ela é: o
                    // usuário do caixa já traz o storeId do cadastro. Se ela ainda não tem
                    // credencial de sincronização — ou tem uma que venceu, ou que responde
                    // por outra loja — ela pede a sua agora e guarda. É isto que dispensa
                    // alguém ir de PC em PC colar token em arquivo, que foi como duas lojas
                    // acabaram dias sem sincronizar.
                    string lojaDoUsuario = user.StoreId ?? string.Empty;
                    await StoreIdentityService.ResolverAsync(lojaDoUsuario);

                    // Usuário de loja vincula a máquina à sua loja. DONO mantém a loja da
                    // própria máquina e pode renovar o token dela sem ganhar uma loja fixa.
                    string lojaAlvo = lojaDoUsuario;
                    if (string.IsNullOrWhiteSpace(lojaAlvo))
                    {
                        lojaAlvo = !StoreIdentityService.TokenAusente && !StoreIdentityService.TokenInvalido
                            ? StoreIdentityService.StoreId
                            : StoreIdentityService.LojaDoTokenConhecida();
                    }

                    if (string.IsNullOrWhiteSpace(lojaAlvo))
                    {
                        ShowError("Esta máquina ainda não está ligada a uma loja. Entre uma vez, com internet, usando o usuário da loja que funcionará neste caixa.");
                        return;
                    }

                    // A sessão nasce aqui: é o primeiro ponto em que a loja está decidida.
                    // Tudo que sincroniza daqui em diante carrega esta sessão, e ela é a
                    // mesma que a janela principal vai receber — nao ha duas versoes.
                    sessao = new Sessao(user.Id, user.Role, lojaAlvo, user.TenantId);

                    bool semearEstoque = StoreIdentityService.PrecisaSemearEstoque(lojaAlvo);
                    if (semearEstoque)
                    {
                        using var prep = new SyncService(App.Database.GetSyncConnection(), sessao);
                        var (ok, motivo) = prep.PodeTrocarDeLoja(lojaAlvo);
                        if (!ok)
                        {
                            MessageBox.Show(motivo, "Troca de loja adiada",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                    }

                    if (StoreIdentityService.PrecisaRegistrar(lojaAlvo))
                    {
                        bool registrou = await StoreIdentityService.RegistrarPeloLoginAsync(email, password, lojaAlvo);
                        System.Diagnostics.Debug.WriteLine($"[Registro do caixa]: {(registrou ? "ok" : "falhou")}");
                        if (!registrou)
                        {
                            ShowError("Não foi possível renovar o acesso desta máquina agora. Confira a internet e tente novamente; nenhum dado local foi apagado.");
                            return;
                        }
                    }

                    string tenantId = user.TenantId;
                    string storeId = StoreIdentityService.StoreId;
                    semearEstoque = StoreIdentityService.PrecisaSemearEstoque(storeId);

                    if (semearEstoque)
                    {
                        // Awaited de propósito: o caixa não pode abrir mostrando o estoque da
                        // loja anterior enquanto o da nova ainda está a caminho.
                        try
                        {
                            using var troca = new SyncService(App.Database.GetSyncConnection(), sessao);
                            // Reconstroi a loja da nuvem + deltas locais ainda pendentes,
                            // envia a fila e publica a foto resultante.
                            bool carregou = await troca.PullUpdatesAsync(
                                tenantId, storeId, semearEstoqueDaNuvem: true);
                            // A partir daqui o SQLite ja pertence com seguranca a loja alvo.
                            // Persistir isso antes do ACK evita perder o delta se a venda subir
                            // e a foto falhar: o proximo login preserva o saldo local e repete.
                            bool confirmou = carregou
                                && StoreIdentityService.ConfirmarEstoqueDaLoja(storeId);
                            bool enviou = confirmou
                                && await troca.PushSalesAsync(tenantId, storeId);
                            bool publicou = enviou
                                && await troca.PushStockSnapshotAsync(tenantId, storeId);
                            if (!publicou)
                            {
                                ShowError("A loja foi identificada, mas o estoque não terminou de carregar. Tente entrar novamente com a internet funcionando; nenhum histórico foi apagado.");
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[Pull da troca de loja]: {ex.Message}");
                            ShowError("Não foi possível carregar o estoque da loja. Tente entrar novamente; nenhum histórico foi apagado.");
                            return;
                        }
                    }
                    // O primeiro ciclo da MainWindow já faz o pull. Disparar outro aqui
                    // concorria com login/logout e podia aplicar dados da loja anterior.
                }

                // Sucesso completo: Abre a janela principal do PDV
                // Passa as credenciais digitadas (memória) para o painel da rede do DONO.
                // Login offline não passa pela resolução de identidade acima, então a sessão
                // é montada aqui com a loja que a máquina já conhece.
                sessao ??= new Sessao(user!.Id, user!.Role,
                    StoreIdentityService.Atual(user!.StoreId ?? string.Empty), user!.TenantId);

                var pdvWindow = new MainWindow(user!, new EscopoDeSessao(sessao), email, password);
                pdvWindow.Show();
                
                // Fecha a tela de login
                Close();
            }
            catch (Exception ex)
            {
                ShowError($"Erro inesperado: {ex.Message}");
            }
            finally
            {
                LoginButton.IsEnabled = ProducaoLoginButton.IsEnabled = true;
                LoginButton.Content = "Entrar no Caixa";
            }
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }

        private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
        {
            // O campo de senha continua ATIVO enquanto o botão diz "Entrando..." (só o botão
            // é desabilitado). Internet lenta = alguns segundos sem nada acontecer na tela, e
            // é comum apertar Enter de novo — o que iniciava um SEGUNDO login por baixo: duas
            // chamadas de registro da máquina (a segunda revoga o token que a primeira acabou
            // de criar) e duas janelas de caixa abertas, cada uma com seu próprio carrinho.
            if (e.Key == Key.Enter && LoginButton.IsEnabled)
            {
                LoginButton_Click(this, new RoutedEventArgs());
            }
        }

    }
}
