-- Somente no banco em memória de testes_monitor_caixas.cjs.
DO $$ BEGIN
  IF version() NOT LIKE '%PGlite%' THEN RAISE EXCEPTION 'Use testes_monitor_caixas.cjs'; END IF;
END $$;
CREATE ROLE anon;
CREATE ROLE authenticated;
CREATE SCHEMA extensions;
CREATE EXTENSION pgcrypto WITH SCHEMA extensions;
CREATE TABLE "Tenant" (id text PRIMARY KEY, active boolean DEFAULT true);
CREATE TABLE "Store" (id text PRIMARY KEY, "tenantId" text, name text, active boolean DEFAULT true);
CREATE TABLE "User" (email text, password text, role text, "tenantId" text, active boolean);
CREATE TABLE caixa_token (id text PRIMARY KEY, "storeId" text, "tenantId" text, token_hash text,
  terminal text, "createdAt" timestamptz DEFAULT now(), "revokedAt" timestamptz);
CREATE TABLE store_sync_secret ("storeId" text, token_hash text, token_hash_prev text, "updatedAt" timestamptz);
CREATE TABLE "Sale" (id text PRIMARY KEY, "storeId" text, "tenantId" text, "saleDate" timestamp,
  total int, "paymentStatus" text, "isSynced" boolean DEFAULT false, "syncedAt" timestamp);
CREATE TABLE "StockMovement" (id text PRIMARY KEY, "isSynced" boolean DEFAULT false, "syncedAt" timestamp);
CREATE TABLE "Category" ("tenantId" text, name text);
INSERT INTO "Category" VALUES ('r1','Antiga');
CREATE FUNCTION public.pull_cadastros(p_token text)
RETURNS jsonb LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = '' AS $$
DECLARE loja text := public.loja_do_token(p_token);
BEGIN
  IF loja IS NULL THEN RETURN jsonb_build_object('error','invalid_token'); END IF;
  RETURN (SELECT jsonb_build_object('storeId',s.id,'tenantId',s."tenantId",'products','[]'::jsonb,
    'categories',(SELECT jsonb_agg(c.name) FROM public."Category" c WHERE c."tenantId"=s."tenantId"))
    FROM public."Store" s WHERE s.id=loja);
END;
$$;

INSERT INTO "Tenant" VALUES ('r1',true),('r2',true),('r3',false);
INSERT INTO "Store" VALUES ('a','r1','A',true),('b','r1','B',true),
  ('c','r2','C',true),('d','r1','D',false);
INSERT INTO "User"
SELECT email,extensions.crypt('teste',extensions.gen_salt('bf',4)),papel,rede,ativo
FROM (VALUES ('dono','DONO','r1',true),('outro','DONO','r2',true),
  ('gerente','GERENTE','r1',true),('caixa','ATENDENTE','r1',true),
  ('desativado','DONO','r1',false),('rede-inativa','DONO','r3',true)) u(email,papel,rede,ativo);
INSERT INTO caixa_token (id,"storeId","tenantId",token_hash,terminal,"revokedAt")
SELECT id,loja,rede,extensions.crypt('segredo',extensions.gen_salt('bf',4)),nome,revogacao
FROM (VALUES ('id-a','a','r1','Caixa A',NULL),('id-c','c','r2','Caixa C',NULL),
  ('id-revogado','a','r1','Revogado',now())) c(id,loja,rede,nome,revogacao);
INSERT INTO store_sync_secret VALUES ('b',extensions.crypt('legado',extensions.gen_salt('bf',4)),NULL,now());
INSERT INTO "Sale" VALUES ('antiga','a','r1','2026-10-01 12:00',1200,'APROVADO',false,NULL);

-- APLICAR MIGRACAO
SET plpgsql.check_asserts = on;
DO $recebimento$
DECLARE carimbo timestamp;
BEGIN
  ASSERT (SELECT "syncedAt" IS NULL FROM "Sale" WHERE id='antiga'), 'Inventou data anterior à migração';
  INSERT INTO "Sale" VALUES ('nova','a','r1','2026-10-01 13:00',1750,'APROVADO',false,'1999-01-01');
  INSERT INTO "Sale" VALUES ('estorno','a','r1','2026-10-01 14:00',1900,'CANCELADO',false,NULL);
  INSERT INTO "StockMovement" VALUES ('m',false,NULL);
  SELECT "syncedAt" INTO carimbo FROM "Sale" WHERE id='nova' AND "isSynced";
  ASSERT abs(extract(epoch FROM (carimbo - (now() AT TIME ZONE 'UTC')))) < 10, 'Data de recebimento da venda';
  ASSERT (SELECT "syncedAt" IS NOT NULL AND "isSynced" FROM "StockMovement" WHERE id='m'), 'Movimento sem confirmação';
  UPDATE "Sale" SET "syncedAt"=NULL,"isSynced"=false WHERE id='nova';
  ASSERT (SELECT "syncedAt"=carimbo AND "isSynced" FROM "Sale" WHERE id='nova'), 'Reenvio perdeu carimbo';
  ASSERT (SELECT relrowsecurity FROM pg_class WHERE oid='public.monitor_caixa'::regclass), 'RLS ausente';
  ASSERT NOT has_table_privilege('anon','public.monitor_caixa','SELECT,INSERT,UPDATE,DELETE')
     AND NOT has_table_privilege('authenticated','public.monitor_caixa','SELECT,INSERT,UPDATE,DELETE'), 'Acesso direto ao monitor';
END;
$recebimento$;

SET ROLE anon;
DO $monitor$
DECLARE
  dados jsonb := '{"terminal":"Caixa A","versao":"1.1.19","vendas":0,"movimentos":0,"erro":null,
                   "ultimaVendaLocal":"2026-10-01T13:00:00"}';
  painel jsonb;
  caixa jsonb;
  sucesso text;
  valor text;
BEGIN
  FOREACH valor IN ARRAY ARRAY['caixa','gerente','desativado','rede-inativa','inexistente'] LOOP
    painel := public.get_monitor_caixas(valor,'teste');
    ASSERT painel ? 'error' AND NOT painel ? 'lojas', 'Papel ou conta inválida acessou o painel';
  END LOOP;
  ASSERT public.get_monitor_caixas('dono','errada') ? 'error', 'Senha incorreta aceita';
  painel := public.get_monitor_caixas('dono','teste');
  ASSERT painel->>'agora' IS NOT NULL AND jsonb_array_length(painel->'lojas')=2, 'Lojas ativas da rede';
  ASSERT painel->'lojas' @> '[{"nome":"A","totalCentavos":1750},{"nome":"B","ultimaVenda":null}]', 'Última venda por loja';
  ASSERT NOT jsonb_path_exists(painel,'$.lojas[*].caixas[*] ? (@.contato != null)'), 'Inventou contato anterior';
  FOREACH valor IN ARRAY ARRAY['id-a.errado','id-revogado.segredo','invalido',NULL] LOOP
    ASSERT public.informar_caixa(valor,dados) ? 'error', 'Aceitou token inválido';
  END LOOP;
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"vendas":-1}') ? 'error', 'Fila negativa';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"movimentos":"inválido"}') ? 'error', 'Fila inválida';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"ultimaVendaLocal":"inválida"}') ? 'error', 'Data inválida';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"erro":"mensagem sensível"}') ? 'error', 'Erro sem validação';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"storeId":"c","movimentos":1}') @> '{"ok":true}', 'Primeiro contato';
  painel := public.get_monitor_caixas('dono','teste');
  ASSERT painel->'lojas' @> '[{"nome":"A","caixas":[{"movimentos":1,"sucesso":null}]}]', 'Fila aberta marcada como concluída ou loja forjada';
  ASSERT public.informar_caixa('id-a.segredo',dados) @> '{"ok":true}', 'Confirmação da fila vazia';
  painel := public.get_monitor_caixas('dono','teste');
  SELECT x->'caixas'->0 INTO caixa FROM jsonb_array_elements(painel->'lojas') x WHERE x->>'nome'='A';
  sucesso := caixa->>'sucesso';
  ASSERT sucesso IS NOT NULL AND caixa->>'contato' IS NOT NULL AND caixa->>'ultimaVendaLocal' IS NOT NULL
    AND caixa @> '{"terminal":"Caixa A","vendas":0,"movimentos":0,"versao":"1.1.19","erro":null}', 'Ciclo completo';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"erro":"estoque","vendas":1,"movimentos":2}') @> '{"ok":true}', 'Falha de estoque';
  ASSERT public.informar_caixa('legado',dados || '{"terminal":"Caixa B"}') @> '{"ok":true}', 'Token legado';
  ASSERT public.informar_caixa('id-c.segredo',dados || '{"terminal":"Caixa C"}') @> '{"ok":true}', 'Outra rede';
  painel := public.get_monitor_caixas('dono','teste');
  ASSERT painel->'lojas' @> '[{"nome":"B","caixas":[{"terminal":"Caixa B"}]}]', 'StoreId do legado';
  ASSERT painel::text !~ 'Caixa C|segredo|token_hash|id-revogado|Revogado', 'Exposição de outra rede, credencial ou terminal revogado';
  SELECT x->'caixas'->0 INTO caixa FROM jsonb_array_elements(painel->'lojas') x WHERE x->>'nome'='A';
  ASSERT caixa->>'sucesso'=sucesso AND caixa @> '{"erro":"estoque","vendas":1,"movimentos":2}', 'Falha apagou sucesso ou pendências';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"erro":"local","vendas":null,"movimentos":null,"ultimaVendaLocal":null}') @> '{"ok":true}', 'Sem leitura local';
  painel := public.get_monitor_caixas('dono','teste');
  ASSERT painel->'lojas' @> '[{"nome":"A","caixas":[{"erro":"local","movimentos":null,"vendas":null,"ultimaVendaLocal":"2026-10-01T13:00:00"}]}]', 'Falha local apagou histórico ou zerou filas';
  ASSERT public.informar_caixa('id-a.segredo',dados - 'ultimaVendaLocal') @> '{"ok":true}', 'Cliente sem data';
  ASSERT public.get_monitor_caixas('dono','teste')->'lojas' @> '[{"nome":"A","caixas":[{"ultimaVendaLocal":"2026-10-01T13:00:00"}]}]',
    'Omissão da data apagou o último registro';
  ASSERT public.informar_caixa('id-a.segredo',dados || '{"ultimaVendaLocal":null}') @> '{"ok":true}', 'Leitura válida sem vendas';
  painel := public.get_monitor_caixas('dono','teste');
  ASSERT painel->'lojas' @> '[{"nome":"A","caixas":[{"erro":null,"vendas":0,"movimentos":0,"ultimaVendaLocal":null}]}]',
    'Leitura válida com última venda nula manteve a data antiga';
  painel := public.get_monitor_caixas('outro','teste');
  ASSERT jsonb_array_length(painel->'lojas')=1 AND painel->'lojas' @> '[{"nome":"C","caixas":[{"terminal":"Caixa C"}]}]', 'Isolamento da segunda rede';
END;
$monitor$;

DO $pull$
DECLARE r jsonb; revisao text;
BEGIN
  r := public.pull_cadastros_condicional('id-a.segredo',NULL);
  revisao := r->>'revisao';
  ASSERT length(revisao)>0 AND r @> '{"storeId":"a","tenantId":"r1","categories":["Antiga"],"products":[]}', 'Carga inicial';
  ASSERT public.pull_cadastros_condicional('id-revogado.segredo',revisao) ? 'error', 'Revisão não substitui autenticação';
  r := public.pull_cadastros_condicional('id-a.segredo',revisao);
  ASSERT r @> '{"storeId":"a","tenantId":"r1","semAlteracao":true}'
    AND r->>'revisao'=revisao AND NOT r ?| ARRAY['products','categories'], 'Resposta sem alteração';
  r := public.pull_cadastros_condicional('legado',revisao);
  ASSERT r->>'storeId'='b' AND r ? 'products', 'Revisão reaproveitada em outra loja';
  PERFORM set_config('teste.revisao',revisao,false);
END;
$pull$;
RESET ROLE;
UPDATE "Category" SET name='Nova';
SET ROLE anon;
DO $alteracao$
DECLARE revisao text := current_setting('teste.revisao'); r jsonb;
BEGIN
  r := public.pull_cadastros_condicional('id-a.segredo',revisao);
  ASSERT r->>'revisao'<>revisao AND r @> '{"categories":["Nova"]}', 'Alteração não invalidou revisão';
END;
$alteracao$;
RESET ROLE;

-- Banco já em operação, com um ajuste anterior à coluna de reposição.
ALTER TABLE "User" ADD COLUMN id text;
UPDATE "User" SET id=email;
ALTER TABLE "Category" ADD COLUMN id text;
UPDATE "Category" SET id='cat1';
INSERT INTO "Category" VALUES ('r2','Outra','cat2');
ALTER TABLE "StockMovement" ADD COLUMN "productId" text, ADD COLUMN "storeId" text,
  ADD COLUMN "userId" text, ADD COLUMN "tenantId" text, ADD COLUMN type text,
  ADD COLUMN quantity float8, ADD COLUMN reason text, ADD COLUMN "createdAt" timestamp,
  ADD COLUMN "balanceBefore" float8, ADD COLUMN "balanceAfter" float8;
CREATE TABLE "Product" (id text PRIMARY KEY, "tenantId" text, name text,
  type text, active boolean DEFAULT true, "updatedAt" timestamp DEFAULT now());
CREATE TABLE "StoreProduct" (id text PRIMARY KEY, "productId" text, "storeId" text,
  quantity float8, "minStock" float8 DEFAULT 0, "updatedAt" timestamp DEFAULT now(), UNIQUE("storeId","productId"));
CREATE TABLE "OwnerStockAdjustment" (id text PRIMARY KEY, "tenantId" text, "storeId" text,
  "productId" text, quantity float8, "minStock" float8, "createdBy" text, "createdAt" timestamptz);
CREATE TABLE "BreadConfig" (id text PRIMARY KEY, "storeId" text, active boolean);
INSERT INTO "Product" (id,"tenantId",name,type) VALUES
  ('p','r1','Pão','PAO_FRANCES'),('n','r1','Outro','NORMAL'),('p2','r2','Outra rede','NORMAL');
INSERT INTO "StoreProduct" (id,"productId","storeId",quantity) VALUES
  ('sa','p','a',100),('sb','p','b',12),('sc','p2','c',7);
INSERT INTO "OwnerStockAdjustment" VALUES
  ('anterior','r1','a','p',100,NULL,'dono',now()-interval '1 day'),
  ('outra-loja','r1','b','p',12,NULL,'dono',now()),
  ('outra-rede','r2','c','p2',7,NULL,'outro',now());
INSERT INTO "BreadConfig" VALUES ('ativo','a',true),('inativo','a',false),('outra','b',true);

-- APLICAR REPOSICAO
DO $permissoes$
DECLARE assinatura text;
BEGIN
  FOREACH assinatura IN ARRAY ARRAY['public.somar_estoque_loja(text,text,text,jsonb)',
    'public.pull_cadastros(text)','public.excluir_produto(text,text,text)'] LOOP
    ASSERT has_function_privilege('anon',assinatura,'EXECUTE')
       AND NOT has_function_privilege('authenticated',assinatura,'EXECUTE'), 'Permissões incorretas em ' || assinatura;
  END LOOP;
  ASSERT NOT has_table_privilege('anon','public."OwnerStockAdjustment"','SELECT,INSERT,UPDATE,DELETE'),
    'Acesso direto aos ajustes';
  ASSERT (SELECT atttypid='float8'::regtype AND NOT attnotnull FROM pg_attribute
     WHERE attrelid='public."OwnerStockAdjustment"'::regclass AND attname='quantityAdded'),
    'Quantidade somada precisa aceitar números fracionários e nulo';
  ASSERT (SELECT "quantityAdded" IS NULL FROM "OwnerStockAdjustment" WHERE id='anterior'),
    'Ajuste antigo ganhou quantidade somada';
END;
$permissoes$;

SET ROLE anon;
DO $reposicao$
DECLARE
  itens jsonb := '[{"productId":"p","quantity":20}]';
  dados jsonb;
  revisao text;
BEGIN
  ASSERT public.pull_cadastros('id-revogado.segredo') ? 'error', 'Token revogado recebeu catálogo';
  dados := public.pull_cadastros_condicional('id-a.segredo',NULL);
  revisao := dados->>'revisao';
  ASSERT length(revisao)>0 AND dados @> '{"storeId":"a","tenantId":"r1","storeName":"A",
    "storeProducts":[{"productId":"p","quantity":100}],"categories":[{"id":"cat1"}],
    "ownerAdjustments":[{"id":"anterior","quantity":100,"quantityAdded":null}],"breadConfigs":[{"id":"ativo"}]}',
    'Carga inicial perdeu loja, saldo ou ajuste legado';
  ASSERT jsonb_array_length(dados->'products')=2 AND jsonb_array_length(dados->'storeProducts')=1
     AND jsonb_array_length(dados->'ownerAdjustments')=1 AND jsonb_array_length(dados->'categories')=1
     AND jsonb_array_length(dados->'breadConfigs')=1 AND NOT dados->'products' @> '[{"id":"p2"}]',
     'Cadastro de outra loja, rede ou tabela de pão inativa';
  ASSERT public.pull_cadastros_condicional('id-a.segredo',revisao) @> '{"semAlteracao":true}',
    'Revisão estável ignorada';
  ASSERT public.somar_estoque_loja('caixa','teste','a',itens) ? 'error', 'Atendente repôs estoque remoto';
  ASSERT public.somar_estoque_loja('outro','teste','a',itens) ? 'error', 'Dono de outra rede repôs estoque';
  ASSERT public.somar_estoque_loja('dono','teste','d',itens) ? 'error', 'Loja desativada recebeu reposição';
  ASSERT public.somar_estoque_loja('dono','teste','a',itens || '[{"productId":"p2","quantity":1}]') ? 'error',
    'Lote com produto de outra rede aceito';
  ASSERT public.somar_estoque_loja('dono','teste','a',itens) @> '{"success":true,"items":[{"productId":"p","quantity":120}]}',
    'Reposição de 20 sobre 100 não confirmou 120';
  dados := public.pull_cadastros_condicional('id-a.segredo',revisao);
  ASSERT dados->>'revisao'<>revisao AND dados @> '{"storeName":"A","storeProducts":[{"quantity":120}]}'
    AND jsonb_array_length(dados->'ownerAdjustments')=2
    AND dados#>>'{ownerAdjustments,0,id}'='anterior'
    AND dados#>'{ownerAdjustments,1}' @> '{"quantity":120,"quantityAdded":20,"createdBy":"dono"}',
    'Reposição não invalidou revisão, perdeu ordem, saldo ou quantidade somada';
  ASSERT public.pull_cadastros('legado') @> '{"storeId":"b","storeName":"B","storeProducts":[{"quantity":12}]}',
    'Reposição afetou outra loja ou perdeu token legado';
  ASSERT public.excluir_produto('dono','teste','p')::jsonb @> '{"error":"protected_product"}',
    'Exclusão de pão aceita';
  ASSERT public.excluir_produto('dono','teste','p2')::jsonb ? 'error', 'Exclusão em outra rede';
  ASSERT public.excluir_produto('gerente','teste','n')::jsonb ? 'error', 'Exclusão por usuário sem permissão';
  ASSERT public.excluir_produto('dono','teste','n')::jsonb @> '{"success":true}', 'Exclusão comum recusada';
  ASSERT public.pull_cadastros('id-a.segredo')->'products' @> '[{"id":"p","active":true},{"id":"n","active":false}]',
    'Catálogo não preservou pão e histórico do item desativado';
END;
$reposicao$;
RESET ROLE;

DO $movimento$
BEGIN
  ASSERT (SELECT count(*)=1 AND bool_and("storeId"='a' AND "tenantId"='r1' AND "userId"='dono' AND type='ENTRADA'
      AND reason='REPOSICAO' AND quantity=20 AND "balanceBefore"=100 AND "balanceAfter"=120
      AND "isSynced" AND "syncedAt" IS NOT NULL) FROM "StockMovement" WHERE "productId"='p'),
      'Movimento de reposição ausente, incorreto ou duplicado';
  ASSERT (SELECT active FROM "Product" WHERE id='p2'), 'Produto de outra rede alterado';
END;
$movimento$;
