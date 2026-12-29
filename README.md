# PDV Padaria

Sistema de **PDV (frente de caixa) e gestão** para padaria — aplicativo desktop **WPF** (C#, .NET Framework 4.8, Windows), offline-first.

## Visão geral

- **Caixa local:** app WPF em [`PdvPadaria/`](PdvPadaria/). Funciona offline; banco local SQLite em `%AppData%/pdv-padaria/dev.db`.
- **Nuvem:** banco central no **Supabase** (Postgres), acessado direto pela API REST. O app sincroniza vendas (push) e cadastros/estoque (pull).
- **Pagamento:** registro manual de dinheiro, PIX e cartão. O operador confirma o recebimento no banco ou na maquininha; o PDV não gera cobrança, QR Code, nem consulta pagamentos.
- **Usuários:** cadastrados/editados no painel do **Supabase**. O proprietário acompanha a rede pelo painel publicado em `docs/`.

> O app web Next.js original foi aposentado em 2026-06-23. O código segue recuperável no histórico do git.

## Build

`dotnet` em `C:\Program Files\dotnet\dotnet.exe`.

```
dotnet build PdvPadaria/PdvPadaria.csproj -c Debug
```

Executável gerado em `PdvPadaria/bin/Debug/net48/PdvPadaria.exe` (x86).

### Gerar os dois instaladores

Na raiz do repositório, execute o script de empacotamento em PowerShell:

```powershell
& .\PdvPadaria\gerar-instaladores.ps1
```

O script prepara a publicação e gera os dois pacotes em `PdvPadaria/Output/`:

- `Setup_PadariaVenancio.exe`: instalador padrão, usado pelo atualizador. Inclui a atualização gráfica KB4019990 para 32 e 64 bits; baixa SSU/SHA-2 e .NET Framework 4.8 da Microsoft quando necessários.
- `Setup_PadariaVenancio_Completo.exe`: inclui os sete arquivos oficiais (KB4490628, KB4474419 v3 e KB4019990 em ambas as arquiteturas, mais .NET Framework 4.8), sem downloads durante a instalação. É o pacote recomendado para o Windows 7 SP1 com falha ao abrir o PDV.

O instalador escolhe os componentes pela arquitetura do Windows, avisa quando há necessidade de reinício e prepara a retomada após o próximo acesso com uma conta de administrador. Se a retomada não ocorrer, abra o mesmo instalador novamente. Windows 7 sem SP1 e Windows 8.0 não são aceitos. A versão do aplicativo, `setup.iss` e `docs/version.json` devem coincidir; nunca empacote o `.env` da máquina de desenvolvimento.

Os CABs são aplicados pelo DISM local, sem fazer busca no Windows Update. O script verifica origem, assinatura Microsoft, tamanho e SHA-256 dos redistribuíveis antes de compilar; o instalador confere o hash novamente. O pacote prepara apenas os requisitos do PDV, não todas as atualizações do Windows. Não abra o PDV antes de concluir os reinícios solicitados. O diagnóstico do aplicativo fica em `%AppData%\pdv-padaria\erro.log` (com alternativa na pasta temporária se não houver acesso), e o instalador gera `Setup Log ...txt` na pasta temporária.

### Ordem de publicação

1. Gere e confira os dois instaladores, suas versões e hashes SHA-256.
2. **Envie primeiro o instalador completo para a GitHub Release `v1.1.25`**, como o arquivo `Setup_PadariaVenancio_Completo.exe`. Confirme o download público e o hash em `https://github.com/azelfo/pdv-padaria/releases/download/v1.1.25/Setup_PadariaVenancio_Completo.exe`.
3. Só depois publique em `main` o instalador padrão rastreado, a página `docs/baixar.html` e o manifesto `docs/version.json`. O campo `url` mantém o pacote padrão para o atualizador; `fullUrl` aponta para o pacote completo da Release. A página lê a versão e os endereços desse manifesto.
4. Aguarde a publicação do GitHub Pages e confira os dois botões da página pública. Preparar os arquivos localmente não os publica.

Não publique o novo manifesto enquanto o completo ainda não estiver acessível: ele é o caminho de instalação para as máquinas que não conseguem abrir o PDV.

## Configuração

O instalador cria o `.env` a partir de `PdvPadaria/.env.exemplo`, sem credenciais de loja. Endereço e chave pública da nuvem já têm valores padrão no aplicativo; o primeiro login online registra a máquina na loja do usuário. Não é necessário configurar uma integração de pagamentos.

As únicas chaves reconhecidas são:

```
SUPABASE_URL=
SUPABASE_ANON_KEY=
TENANT_ID=
STORE_SYNC_TOKEN=
STORE_ID=
TERMINAL_NAME=Caixa 01
```

Deixe os campos opcionais vazios para usar os padrões. `STORE_SYNC_TOKEN` e `STORE_ID` existem por compatibilidade com instalações antigas; a identidade confirmada pelo token tem prioridade. Nunca inclua um token de loja no instalador.

## Estrutura do banco

`prisma/schema.prisma` documenta as tabelas do Supabase (referência; sem tooling Node no repo).

## Despesas, DRE gerencial e preço do pão na versão 1.1.25

Atualize [custos.sql](docs/custos.sql) e depois aplique [financeiro.sql](docs/financeiro.sql). A implantação inicia o histórico do custo de revenda. Reaplicar os scripts preserva os lançamentos.

Somente o dono acessa **Início → Despesas e DRE** no painel web e **Painel da Rede → Financeiro** no Windows. Escolha uma loja ou a rede e até 93 dias completos de Brasília.

- Em **Despesas**, informe a loja ou a rede, a categoria, a descrição, o valor e a data de competência. Use a data a que o gasto se refere. Uma despesa central entra só no consolidado. Se lançar errado, cancele com motivo e registre a correção. O original fica no histórico. Em caso de falha de comunicação, repita pela opção de verificar a operação.
- Em **DRE gerencial**, a receita líquida desconta os descontos e os tributos sobre vendas lançados. O resultado bruto desconta o custo dos itens vendidos e dos desperdícios. O resultado operacional considera as despesas operacionais e o lucro líquido estimado também desconta as despesas financeiras. A margem usa a receita líquida positiva. A apuração não infere tributos, despesas, pró-labore ou taxas que não foram cadastrados. Evite lançar novamente gastos já incluídos nas fichas técnicas.
- Confira os custos pendentes e a sincronização dos caixas antes de fechar o período. A produção usa a ficha vigente. Itens de revenda usam o preço de custo cadastrado em **Estoque** no Windows a partir de sua vigência. Um custo desconhecido deixa os resultados afetados em aberto. O lançamento de uma despesa não movimenta o caixa nem o estoque.

O pão usa a configuração sincronizada por loja. Com preço unitário de 50 centavos e faixas vazias, o PDV oferece venda por valor ou por quantidade. R$ 1,00 corresponde a dois pães e R$ 1,50 a três. O preço passa a valer em cada caixa ao receber a configuração atualizada. Uma alteração de preço não muda os cupons históricos.

## Custos e rentabilidade na versão 1.1.24

Aplique [custos.sql](docs/custos.sql) após [conferencia.sql](docs/conferencia.sql). Só o proprietário acessa esses dados, pelo painel web em **Produção → Custos** ou no Windows em **Entrar no Caixa → Painel da Rede → Custos**. Os cadastros exigem conexão com a nuvem. Nenhuma configuração do caixa precisa ser alterada.

1. Em **Ingredientes**, informe quanto vem em cada embalagem e quanto pagou pelo pacote inteiro. Por exemplo, para um saco de 5 kg de farinha a R$ 22,00, escolha KG e informe 5 e 22,00. Use 0,250 KG para 250 gramas e 0,100 L para 100 ml.
2. Na **Ficha técnica**, escolha o produto de fabricação própria, informe o rendimento de um lote e as quantidades de cada ingrediente nesse lote. Inclua custos adicionais por lote, como gás ou embalagem, se quiser considerá-los na margem. O exemplo acima custa R$ 4,40 por kg. Com 1 kg, mais R$ 1,60 de extras e rendimento de 20 unidades, cada unidade custa R$ 0,30.
3. Confira o **consumo teórico** na loja de produção ou em todas as lojas. O cálculo usa a quantidade registrada nas fornadas dividida pelo rendimento, multiplicada pelos insumos da ficha. Expedições não consomem insumos de novo. A estimativa não movimenta o estoque físico de ingredientes.
4. Filtre o **resultado** por loja, produto e período de até 93 dias no horário de Brasília. A receita inclui vendas aprovadas de fabricação própria e o desconto proporcional de cada item. O lucro bruto estimado desconta o custo dos itens vendidos e dos desperdícios registrados. A margem é o lucro dividido pela receita positiva. O custo das fornadas aparece separadamente para evitar contar o mesmo custo duas vezes. Despesas fixas, taxas e tributos só entram se incluídos nos custos informados.

Cada movimento usa a ficha e os preços vigentes no instante em que ocorreu, inclusive se a venda sincronizar depois. Os cálculos guardam frações de centavo até a soma por loja, produto e unidade no período. Cada atualização de preço passa a valer para todas as fichas que usam aquele ingrediente. Trocar a unidade de venda encerra a ficha e exige uma nova. A edição mostra sempre os cadastros atuais, mesmo ao consultar períodos anteriores.

Movimentos sem ficha vigente deixam os totais afetados em aberto. O cadastro antigo de custo do produto não serve como ficha. Confira as filas em **Caixas** antes de interpretar o resultado de uma loja.

## Conferência por loja na versão 1.1.23

Aplique [conferencia.sql](docs/conferencia.sql) depois de [producao.sql](docs/producao.sql). A implantação guarda uma referência dos saldos existentes por loja e produto de produção. Preserve as configurações e o SQLite dos caixas. Antes de lançar perdas, atualize todos os caixas para 1.1.23 e confira as filas de venda e estoque em **Caixas**.

No painel web, o dono abre **Produção → Conferência**. No Windows, entra pelo **Entrar no Caixa** e abre **Painel da Rede → Conferência**. A visão restrita **Entrar na Produção** continua exclusiva para fornadas e expedições. O mestre e os demais funcionários não têm acesso à conferência.

1. Selecione o dia de Brasília, a loja e o produto. **Enviado** é o que a produção destinou à loja. **Expedido** é a saída da origem. Entram no cálculo somente vendas aprovadas, pela data da venda.
2. Registre os **desperdícios** do dia com motivo e quantidade. A perda reduz o estoque do produto na loja escolhida e o caixa recebe a baixa na sincronização. Não lance a mesma perda pelo ajuste de estoque.
3. Depois da última venda e das perdas, conte os itens aproveitáveis e registre a **sobra física**, mesmo que seja zero. A contagem não altera o saldo de venda. Uma nova contagem mantém o histórico. Se houver movimento posterior, confira de novo.
4. Compare a sobra física com o esperado. O esperado parte da abertura, soma envios recebidos, fornadas e outros ajustes com sinal, depois desconta vendas, expedições e desperdícios. Uma diferença negativa indica falta e uma positiva indica excesso. Uma contagem ausente ou desatualizada, ou a falta de uma base de cálculo, deixa a diferença em aberto. Revise as vendas pendentes antes de concluir que há uma perda.

A contagem física anterior serve de referência para o dia seguinte, incorporando movimentos posteriores. Uma definição absoluta de estoque ou a implantação durante o dia inicia uma nova base no horário indicado. Nesse caso, o esperado só considera movimentos posteriores à base, e os totais continuam cobrindo o dia inteiro. Consultas de datas passadas não usam o estoque atual para inventar um saldo histórico.

Para dias anteriores à implantação, o relatório também usa saldos gravados pelo caixa antes das vendas aprovadas. O movimento deve corresponder ao produto, à quantidade vendida e aos saldos antes e depois da venda. Se faltar um acerto entre duas vendas, o cálculo recomeça a partir do saldo documentado na venda seguinte. Isso não cria um envio nem uma contagem física retroativa.

O histórico registra o autor, o horário e o motivo. Só é possível lançar no dia corrente. Se faltar confirmação, tente novamente na mesma tela para reutilizar o identificador. Se já saiu, consulte o histórico antes de repetir. Se o saldo mudou, atualize a consulta.

## Produção e expedição na versão 1.1.22

Depois de atualizar o servidor para a 1.1.21, aplique [producao.sql](docs/producao.sql). A migração identifica a Padaria Produção como origem da rede que inclui Padaria Centro e Padaria Japão. Ela preserva os vínculos existentes ao ser reaplicada. Em outra rede, configure a origem em `producao_config` antes de usar.

1. Atualize todas as lojas para 1.1.22 ou posterior antes do primeiro lançamento. Confira as versões e as filas em **Caixas**. Mantenha um terminal de venda por loja.
2. Entre com a conta do dono em **Produção** no painel web ou em **Painel da Rede → Produção** no PDV. **Entrar na Produção** abre somente esse módulo online, sem trocar a loja da máquina.
3. Registre a fornada uma vez. A expedição pode usar o saldo anterior. Selecione o produto, informe a quantidade de cada destino e confira o total antes de enviar. O sistema baixa a soma na origem e credita os destinos na mesma transação. Cada loja recebe o ajuste na sincronização seguinte, sem confirmação local. O histórico registra autor, data de Brasília, produto, destino e quantidade. O crédito comprova o lançamento da expedição, sem atestar entrega física.
4. Inicialmente só o dono tem acesso. Em **Produção → Equipe**, o dono pode criar uma conta individual de atendente para uma loja e, separadamente, conceder a ela a permissão de mestre. Só pode haver um mestre por rede. Contas compartilhadas das lojas são inelegíveis. Substituir ou remover o mestre revoga o acesso à produção na próxima solicitação e mantém a conta de caixa.

Se a resposta do envio se perder, repita pela mesma tela para manter o identificador da operação. Se já saiu da tela, confira o histórico antes de lançar novamente. Não há alteração de expedições pela loja de destino.

Ao ler o catálogo, o PDV envia `X-PDV-Estoque: 2`. Em lojas com operação de produção, o servidor recusa a leitura por clientes antigos para que não interpretem uma saída como contagem absoluta. A gravação de saldo compara `expectedQuantity` com a leitura do caixa e rejeita todo o lote em caso de divergência. Sincronize outra vez. Se a origem tiver vendas offline e faltar saldo, confira a contagem física antes de ajustar o estoque. Não apague o SQLite.

## Atualização de estoque e monitoramento na versão 1.1.21

Em instalações na 1.1.19 ou 1.1.20, atualize a função `informar_caixa` de [monitor-caixas.sql](docs/monitor-caixas.sql) e aplique [reposicao-caixas.sql](docs/reposicao-caixas.sql) antes de publicar o cliente. Aplique a migração nova por último. As funções homônimas nos scripts históricos representam versões anteriores. Não execute o arquivo de referência `supabase_rpcs.sql` inteiro, pois ele contém um protocolo de estoque futuro.

O botão **Somar** grava o acréscimo e o total na mesma transação. O cliente 1.1.21 aplica o acréscimo uma vez sobre o saldo local, inclusive depois de uma venda offline. A carga inicial, a troca de loja e o primeiro download de um produto já incluem as reposições no saldo da nuvem. **Definir** continua representando uma contagem absoluta. Ajustes anteriores à migração não têm acréscimo registrado e mantêm a interpretação antiga.

Uma confirmação de venda não comprova a publicação do saldo. O SQLite mantém a pendência de estoque até o servidor confirmar o envio ou uma leitura comprovar a igualdade. Se a troca de loja for recusada, entre na loja de origem e sincronize com internet. Preserve o banco local.

## Monitoramento dos caixas a partir da versão 1.1.19

Em uma instalação que já possui as RPCs da versão 1.1.18, aplique [monitor-caixas.sql](docs/monitor-caixas.sql) antes de liberar o cliente. O arquivo preserva as funções antigas e as políticas existentes. O servidor grava em UTC o primeiro recebimento de vendas e movimentos a partir da migração. Os horários anteriores ficam como estavam.

Entre como **DONO** e abra **Caixas** no painel web ou **Painel da Rede → Geral** no aplicativo. Os dados são atualizados a cada minuto com a tela visível. A última venda aprovada na nuvem é da loja inteira. As filas, o nome do terminal e do computador, a versão e a última venda local refletem o último contato de cada caixa. Não são enviados ao monitor os dados do cliente nem as mensagens brutas de erro.

- **Sem monitoramento** indica que ainda não houve um informe dessa credencial. Um caixa antigo pode continuar enviando vendas normalmente.
- **Em dia** exige contato e ciclo completo nos últimos três minutos, sem erro nem pendências. **Atrasado** aparece após três minutos e **Sem sinal** após dez, inclusive se o computador estiver desligado. As filas exibidas podem ter mudado desde o último contato.
- **Falha** identifica a etapa que não foi concluída. Confira a internet e use **Sincronizar Agora**. Se o caixa informar uma credencial inválida, saia e entre novamente com internet e o usuário da loja. Preserve o SQLite e as pendências locais.

Desde a versão 1.1.20, produtos inativos que só existem no histórico local ficam fora do envio de estoque. O histórico é preservado e o servidor continua precisando confirmar todos os saldos enviados.

O envio usa lotes de até 50 vendas e 50 movimentos avulsos. A leitura condicional reutiliza apenas o catálogo já aplicado na mesma sessão. A troca de loja continua exigindo a carga completa. Os saldos enviados ainda são absolutos. Evite dois caixas vendendo ao mesmo tempo na mesma loja. A versão alerta sobre terminais simultâneos e impede que um caixa ocioso sobrescreva um saldo divergente já conferido nessa sessão. A migração para movimentos individuais continua pendente até a retirada dos clientes antigos.

## Verificação das correções

Testes locais, sem usar o banco ou credenciais das lojas:

```powershell
dotnet run --project tests/checagem-p0/checagem-p0.csproj
dotnet run --project tests/regressao-sync/regressao-sync.csproj
dotnet run --project tests/checagem-pagamento-etiquetas/checagem-pagamento-etiquetas.csproj
dotnet run --project tests/checagem-inicializacao/checagem-inicializacao.csproj
node tests/testes_painel.js
node tests/testes_contrato_sql.js
node tests/testes_download.js
& .\tests\instalador\executar.ps1
```

O [teste do monitor](tests/testes_monitor_caixas.cjs) inclui instruções de execução em PostgreSQL descartável na memória. Ele verifica a migração, o controle de acesso, o isolamento das redes, as confirmações e a leitura condicional.

`py tests/testes_api.py` verifica a API real e o instalador publicado. Os cinco testes de leitura de catálogo continuam falhando enquanto a remoção das políticas `anon_read` aguarda a confirmação de atualização dos caixas, conforme `AGENTS.md`.

O patch de banco desta revisão está em `docs/correcoes-auditoria.sql`. Não execute `docs/supabase_rpcs.sql` inteiro: ele também contém uma mudança de protocolo de estoque que ainda não deve ser ativada.

As novas etiquetas de peso usam Code128 e guardam o peso original e o preço total. Atualize os caixas que lerão essas etiquetas e confira o leitor e a impressora antes de usá-las na loja. Etiquetas antigas de peso (EAN com prefixo 21) precisam ser pesadas e reemitidas, pois não guardam o peso original; códigos comuns de produtos continuam válidos.
