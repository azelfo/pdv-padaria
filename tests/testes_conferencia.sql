-- Somente no PostgreSQL em memória de testes_monitor_caixas.cjs, após testes_producao.sql.
DO $$ BEGIN
  IF version() NOT LIKE '%PGlite%' THEN RAISE EXCEPTION 'Use testes_monitor_caixas.cjs'; END IF;
END $$;
SET plpgsql.check_asserts = on;
ALTER TABLE "StockMovement" ADD COLUMN "saleId" text;
CREATE TABLE "SaleItem" (
  id text PRIMARY KEY, "saleId" text REFERENCES "Sale"(id), "productId" text REFERENCES "Product"(id),
  quantity float8
);
INSERT INTO producao_config (rede,origem) VALUES ('r2','c');
UPDATE "Product" SET type='SALGADO' WHERE id IN ('n','p2');
UPDATE producao_config SET mestre=(SELECT id FROM "User" WHERE email='ana@forno.test') WHERE rede='r1';
INSERT INTO caixa_token (id,"storeId","tenantId",token_hash,terminal)
VALUES ('id-j','j','r1',extensions.crypt('segredo',extensions.gen_salt('bf',4)),'Caixa J');

-- A fixture de produção enviou 39 pães ao Centro, que já tinha 12, e 11 ao Japão.
-- Massa em kg para conferir 100 g + 200 g e a menor diferença permitida de 1 g.
SET ROLE anon;
DO $$ BEGIN
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'kg','EXPEDICAO',
      '[{"lojaId":"b","quantidade":0.700}]') @> '{"success":true}';
END $$;
RESET ROLE;

-- APLICAR CONFERENCIA
DO $privilegios$
DECLARE tabela text;
BEGIN
  FOREACH tabela IN ARRAY ARRAY['conferencia_base','conferencia_registro'] LOOP
    ASSERT (SELECT relrowsecurity FROM pg_class WHERE oid=tabela::regclass), 'RLS ausente em '||tabela;
    ASSERT NOT has_table_privilege('anon',tabela,'SELECT,INSERT,UPDATE,DELETE')
       AND NOT has_table_privilege('authenticated',tabela,'SELECT,INSERT,UPDATE,DELETE'), 'Acesso direto a '||tabela;
  END LOOP;
  ASSERT NOT has_function_privilege('anon','conferencia_linhas(text,date,text,text)','EXECUTE')
     AND NOT has_function_privilege('authenticated','conferencia_linhas(text,date,text,text)','EXECUTE');
  ASSERT (SELECT count(*)=2 AND bool_and(has_function_privilege('anon',oid,'EXECUTE')
          AND NOT has_function_privilege('authenticated',oid,'EXECUTE'))
          FROM pg_proc WHERE proname IN ('registrar_conferencia','get_conferencia_lojas'));
END;
$privilegios$;

SET ROLE anon;
-- A subconsulta escalar também detecta duplicidade de linhas na resposta da API.
CREATE FUNCTION pg_temp.linha(loja text,produto text,dia date DEFAULT (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date)
RETURNS jsonb LANGUAGE sql AS $$
  SELECT (SELECT x FROM jsonb_array_elements(get_conferencia_lojas('dono','teste',dia)->'linhas') x
          WHERE x->>'lojaId'=loja AND x->>'produtoId'=produto);
$$;
DO $inicio$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  painel jsonb; linha jsonb; usuario text; id text := gen_random_uuid()::text;
BEGIN
  painel := get_conferencia_lojas('dono','teste',hoje);
  ASSERT painel @> '{"perfil":"DONO","usuarioId":"dono","redeId":"r1","registros":[],
    "lojas":[{"id":"a","origem":true,"sincronizacao":"EM_DIA"},
             {"id":"b","nome":"Padaria Centro","origem":false,"sincronizacao":"EM_DIA"},
             {"id":"j","origem":false,"sincronizacao":"SEM_MONITORAMENTO"}]}'
    AND jsonb_array_length(painel->'lojas')=3 AND painel->>'dia'=hoje::text AND painel->>'hoje'=hoje::text
    AND painel::text !~ 'password|segredo|Outra rede', 'Lojas ativas, identidade e dia local';
  linha := pg_temp.linha('b','p');
  ASSERT linha @> '{"inicial":51,"enviado":39,"saldoAtual":51,"esperado":51,"vendido":0,"ativo":true,
    "sobra":null,"diferenca":null,"desatualizada":false,"produto":"Pão","unidade":"UN"}'
    AND linha->>'baseEm' IS NOT NULL AND length(linha->>'revisao')>0, 'A expedição anterior à instalação já está na base';
  ASSERT get_conferencia_lojas('dono','errada',hoje) ? 'error';
  ASSERT get_conferencia_lojas('dono','teste',hoje+1) @> '{"error":"invalid_day"}';
  ASSERT get_producao('ana@forno.test','forno-teste-01') @> '{"perfil":"MESTRE"}';
  ASSERT get_conferencia_lojas('ana@forno.test','forno-teste-01',hoje) @> '{"error":"forbidden"}';
  ASSERT registrar_conferencia('ana@forno.test','forno-teste-01',hoje,'b','p','PERDA',1,'queimado',id,linha->>'revisao')
    @> '{"error":"forbidden"}';
  FOREACH usuario IN ARRAY ARRAY['caixa','gerente','rede-inativa','desativado'] LOOP
    painel := get_conferencia_lojas(usuario,'teste',hoje);
    ASSERT painel ? 'error' AND NOT painel ? 'linhas', 'Leitura indevida por '||usuario;
    ASSERT registrar_conferencia(usuario,'teste',hoje,'b','p','PERDA',1,'queimado',id,linha->>'revisao') ? 'error';
  END LOOP;
  ASSERT registrar_conferencia('outro','teste',hoje,'b','p','PERDA',1,'queimado',id,linha->>'revisao') ? 'error';
  ASSERT registrar_conferencia('dono','teste',hoje,'c','p2','PERDA',1,'queimado',id,linha->>'revisao') ? 'error';
  ASSERT registrar_conferencia('dono','teste',hoje,'d','p','SOBRA',0,NULL,id,linha->>'revisao') ? 'error';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','n','SOBRA',0,NULL,id,linha->>'revisao') ? 'error';
  ASSERT registrar_conferencia('dono','teste',hoje-1,'b','p','PERDA',1,'queimado',id,linha->>'revisao') @> '{"error":"invalid_day"}';
  ASSERT registrar_conferencia('dono','teste',hoje+1,'b','p','SOBRA',1,NULL,id,linha->>'revisao') @> '{"error":"invalid_day"}';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'p','FORNADA','[{"quantidade":10}]')
    @> '{"success":true,"saldo":99}';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'p','EXPEDICAO',
    '[{"lojaId":"b","quantidade":9},{"lojaId":"j","quantidade":3}]') @> '{"success":true,"saldo":87}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',51,NULL,id,linha->>'revisao') @> '{"error":"stale_balance"}';
END;
$inicio$;
RESET ROLE;

-- No PDV a data da venda é local e pode anteceder a sincronização.
DO $vendas$
DECLARE agora timestamp := clock_timestamp() AT TIME ZONE 'America/Sao_Paulo';
BEGIN
  INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",total,"paymentStatus") VALUES
    ('ok','b','r1',agora,1200,'APROVADO'),('cancelada','b','r1',agora,600,'CANCELADO'),
    ('pendente','b','r1',agora,450,'PENDENTE'),('j-hoje','j','r1',agora,225,'APROVADO'),
    ('j-ontem','j','r1',agora::date-interval '1 second',300,'APROVADO'),('externa','c','r2',agora,3000,'APROVADO');
  INSERT INTO "SaleItem" (id,"saleId","productId",quantity) VALUES
    ('i1','ok','p',8),('i2','ok','p',2),('i3','ok','kg',0.1),('i4','ok','kg',0.2),
    ('i5','cancelada','p',8),('i6','pendente','p',6),('i7','j-hoje','p',3),
    ('i8','j-ontem','p',4),('i9','externa','p2',40);
  INSERT INTO "StockMovement" (id,"storeId","tenantId","userId","productId","saleId",type,reason,quantity,"createdAt")
    VALUES ('mv','b','r1','caixa','p','ok','SAIDA','VENDA',10,agora);
END;
$vendas$;
SET ROLE anon;
DO $calculo$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date; painel jsonb;
BEGIN
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":50,"expectedQuantity":60},
    {"productId":"kg","quantity":0.4,"expectedQuantity":0.7}]}','legado') @> '{"stock":2}';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":11,"expectedQuantity":14}]}','id-j.segredo') @> '{"stock":1}';
  ASSERT pg_temp.linha('b','p') @> '{"inicial":51,"enviado":48,"vendido":10,"esperado":50,"saldoAtual":50,
    "produzido":0,"expedido":0,"reposicao":0,"desperdicio":0}', 'Venda ou envio contado em duplicidade';
  ASSERT pg_temp.linha('j','p') @> '{"inicial":11,"enviado":14,"vendido":3,"esperado":11,"saldoAtual":11}';
  ASSERT pg_temp.linha('a','p') @> '{"inicial":89,"produzido":30,"expedido":62,"esperado":87,"saldoAtual":87}';
  ASSERT pg_temp.linha('b','kg') @> '{"inicial":0.7,"enviado":0.7,"vendido":0.3,"esperado":0.4,"saldoAtual":0.4}';
  ASSERT pg_temp.linha('j','p',hoje-1) @> '{"inicial":null,"enviado":0,"vendido":4,"esperado":null,
    "sobra":null,"diferenca":null,"baseEm":null}', 'Inventou saldo de abertura ou usou o dia de sincronização';
  ASSERT pg_temp.linha('c','p2') IS NULL;
  painel := get_conferencia_lojas('outro','teste',hoje);
  ASSERT painel @> '{"redeId":"r2","lojas":[{"id":"c"}],"linhas":[{"lojaId":"c","produtoId":"p2","vendido":40}]}'
    AND jsonb_array_length(painel->'lojas')=1 AND jsonb_array_length(painel->'linhas')=1, 'Misturou redes';
END;
$calculo$;

DO $perdas$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  id text := gen_random_uuid()::text; rev text := pg_temp.linha('b','p')->>'revisao';
  qtd numeric; motivo text; resposta jsonb; catalogo text;
BEGIN
  FOREACH qtd IN ARRAY ARRAY[NULL,-1,0,1.5,1000001] LOOP
    ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',qtd,'queimado',id,rev) @> '{"error":"invalid_payload"}';
  END LOOP;
  FOREACH motivo IN ARRAY ARRAY[NULL,'  ',' a b ',repeat('x',161)] LOOP
    ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',1,motivo,id,rev) @> '{"error":"invalid_reason"}';
  END LOOP;
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',1,repeat('x',161),id,rev) @> '{"error":"invalid_reason"}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',1,NULL,'invalido',rev) @> '{"error":"invalid_payload"}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',51,'queimado',id,rev) @> '{"error":"insufficient_stock"}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',2,'queimado',id,NULL) @> '{"error":"stale_balance"}';

  PERFORM set_config('request.headers','{"x-pdv-estoque":"2"}',true);
  catalogo := pull_cadastros_condicional('legado',NULL)->>'revisao';
  resposta := registrar_conferencia('dono','teste',hoje,'b','p','PERDA',2,'queimado',id,rev);
  ASSERT resposta @> '{"success":true,"repetida":false}' AND resposta->>'operacao'=id;
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',2,'queimado',id,rev) @> '{"success":true,"repetida":true}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',1,'queimado',id,rev) @> '{"error":"operation_conflict"}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',1,'vencido',gen_random_uuid()::text,rev)
    @> '{"error":"stale_balance"}';
  rev := pg_temp.linha('b','p')->>'revisao';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',1,'vencido',gen_random_uuid()::text,rev) @> '{"success":true}';
  ASSERT pg_temp.linha('b','p') @> '{"desperdicio":3,"esperado":47,"saldoAtual":47,"expedido":0,"vendido":10}';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":49,"expectedQuantity":50}]}','legado')
    @> '{"error":"stock_conflict","stock":0}', 'Foto anterior à perda sobrescreveu o saldo';
  resposta := pull_cadastros_condicional('legado',catalogo);
  ASSERT resposta->>'revisao'<>catalogo AND resposta @> '{"storeProducts":[{"productId":"p","quantity":47}],
    "ownerAdjustments":[{"productId":"p","quantityRemoved":2,"quantityAdded":null,"quantity":48,"isWaste":true},
                        {"productId":"p","quantityRemoved":1,"quantityAdded":null,"quantity":47,"isWaste":true}]}'
    AND resposta::text !~ 'queimado|vencido', 'O caixa precisa de cada baixa e só o dono pode ver o motivo';
  ASSERT NOT pull_cadastros('id-j.segredo')->'ownerAdjustments' @> '[{"isWaste":true}]';
  ASSERT get_conferencia_lojas('outro','teste',hoje)->'registros'='[]'::jsonb;
  ASSERT get_conferencia_lojas('dono','teste',hoje-1)->'registros'='[]'::jsonb;
END;
$perdas$;

DO $contagem$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  id text := gen_random_uuid()::text; rev text := pg_temp.linha('b','p')->>'revisao';
  registros jsonb; catalogo text;
BEGIN
  PERFORM set_config('request.headers','{"x-pdv-estoque":"2"}',true);
  catalogo := pull_cadastros_condicional('legado',NULL)->>'revisao';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',46,NULL,id,rev) @> '{"success":true,"repetida":false}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',46,NULL,id,rev) @> '{"success":true,"repetida":true}';
  ASSERT pg_temp.linha('b','p') @> '{"sobra":46,"esperado":47,"diferenca":-1,"saldoAtual":47,"desatualizada":false}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',48,NULL,gen_random_uuid()::text,rev)
     @> '{"error":"stale_balance"}', 'Uma contagem concorrente passou despercebida';
  rev := pg_temp.linha('b','p')->>'revisao';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',48,'recontado',gen_random_uuid()::text,rev)
    @> '{"success":true}';
  ASSERT pg_temp.linha('b','p') @> '{"sobra":48,"esperado":47,"diferenca":1,"saldoAtual":47}';
  ASSERT pull_cadastros_condicional('legado',catalogo) @> '{"semAlteracao":true}', 'Contagem gerou baixa no caixa';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'p','EXPEDICAO','[{"lojaId":"b","quantidade":1}]')
    @> '{"success":true,"saldo":86}';
  ASSERT pg_temp.linha('b','p') @> '{"sobra":48,"esperado":48,"diferenca":null,"saldoAtual":48,"desatualizada":true}';
  rev := pg_temp.linha('b','p')->>'revisao';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','SOBRA',0,NULL,gen_random_uuid()::text,rev) @> '{"success":true}';
  ASSERT pg_temp.linha('b','p') @> '{"sobra":0,"esperado":48,"diferenca":-48,"saldoAtual":48,"desatualizada":false}';
  registros := get_conferencia_lojas('dono','teste',hoje)->'registros';
  ASSERT jsonb_array_length(registros)=5 AND registros @>
    '[{"lojaId":"b","produtoId":"p","acao":"PERDA","autor":"dono","quantidade":2,"motivo":"queimado"},
      {"acao":"SOBRA","quantidade":48,"motivo":"recontado"}]' AND registros->0->>'criadoEm' IS NOT NULL,
    'Histórico sem autor, incompleto ou duplicado';
END;
$contagem$;

DO $massa$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  id text := gen_random_uuid()::text; rev text := pg_temp.linha('b','kg')->>'revisao';
BEGIN
  ASSERT registrar_conferencia('dono','teste',hoje,'b','kg','PERDA',0.1001,'vencido',id,rev) @> '{"error":"invalid_payload"}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','kg','PERDA',0.101,'vencido',id,rev) @> '{"success":true}';
  rev := pg_temp.linha('b','kg')->>'revisao';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','kg','SOBRA',0.298,NULL,gen_random_uuid()::text,rev) @> '{"success":true}';
  ASSERT pg_temp.linha('b','kg') @> '{"desperdicio":0.101,"sobra":0.298,"esperado":0.299,"diferenca":-0.001,"saldoAtual":0.299}';
END;
$massa$;
RESET ROLE;

DO $baixas$
BEGIN
  ASSERT (SELECT count(*)=3 AND sum(quantity::numeric)=3.101 AND bool_and("storeId"='b' AND "tenantId"='r1'
    AND "userId"='dono' AND type='SAIDA' AND "isSynced" AND "syncedAt" IS NOT NULL
    AND "balanceBefore"::numeric-quantity::numeric="balanceAfter"::numeric) FROM "StockMovement" WHERE reason='PERDA'),
    'Movimentos de perda incorretos';
  ASSERT (SELECT count(*)=3 AND count(DISTINCT a."productionOperation")=3 AND bool_and(r.acao='PERDA'
    AND a."quantityRemoved"::numeric=r.quantidade AND a."storeId"=r.loja AND a."productId"=r.produto)
    FROM "OwnerStockAdjustment" a JOIN conferencia_registro r ON r.rede=a."tenantId" AND r.operacao=a."productionOperation"
    WHERE a."isWaste"), 'Ajustes de perda ausentes ou duplicados';
END;
$baixas$;

-- O saldo de abertura considera só a última contagem de ontem e o que ocorreu depois dela.
DO $virada$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
BEGIN
  INSERT INTO "Product" (id,"tenantId",name,type,"unitMeasure") VALUES ('bolo','r1','Bolo','BOLO','UN');
  INSERT INTO "StoreProduct" (id,"productId","storeId",quantity) VALUES ('sj','bolo','j',15);
  INSERT INTO conferencia_registro (rede,operacao,loja,produto,unidade,acao,quantidade,motivo,autor,autor_nome,criado_em)
  SELECT 'r1',gen_random_uuid(),'j','bolo','UN','SOBRA',qtd,'','dono','dono',
    (hoje-1+hora) AT TIME ZONE 'America/Sao_Paulo'
  FROM (VALUES (8,time '18:00'),(10,time '19:00')) dados(qtd,hora);
  INSERT INTO "StockMovement" (id,"storeId","tenantId","userId","productId",type,reason,quantity,"createdAt") VALUES
    ('antes','j','r1','caixa','bolo','ENTRADA','AJUSTE_MANUAL',9,hoje-1+time '17:30'),
    ('depois','j','r1','caixa','bolo','ENTRADA','AJUSTE_MANUAL',3,hoje-1+time '20:00'),
    ('entrada','j','r1','caixa','bolo','ENTRADA','AJUSTE_MANUAL',4,hoje),
    ('saida','j','r1','caixa','bolo','SAIDA','AJUSTE_MANUAL',2,clock_timestamp() AT TIME ZONE 'America/Sao_Paulo');
  UPDATE monitor_caixa SET contato=now()-interval '11 minutes' WHERE loja='a';
  UPDATE "Product" SET type='NORMAL' WHERE id='p';
  UPDATE "Product" SET "unitMeasure"='UN' WHERE id='kg';
END;
$virada$;
SET ROLE anon;
DO $historico$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date; linha jsonb;
BEGIN
  ASSERT pg_temp.linha('j','bolo',hoje-1) @> '{"sobra":10,"reposicao":12,"desatualizada":true,"diferenca":null}';
  ASSERT pg_temp.linha('j','bolo') @> '{"inicial":13,"baseEm":null,"reposicao":2,"esperado":15,"sobra":null}';
  ASSERT somar_estoque_loja('dono','teste','j','[{"productId":"bolo","quantity":2}]') @> '{"success":true}';
  ASSERT pg_temp.linha('j','bolo') @> '{"inicial":13,"reposicao":4,"esperado":17,"saldoAtual":17}';
  ASSERT informar_caixa('id-j.segredo','{"terminal":"Caixa J","versao":"1.1.22","vendas":1,"movimentos":2}') @> '{"ok":true}';
  ASSERT get_conferencia_lojas('dono','teste',hoje)->'lojas' @>
    '[{"id":"j","sincronizacao":"PENDENTE"},{"id":"a","sincronizacao":"SEM_SINAL"}]';
  linha := pg_temp.linha('b','p');
  ASSERT linha @> '{"ativo":false,"sobra":0,"desperdicio":3,"enviado":49,"vendido":10,"esperado":48,"diferenca":-48}',
    'Troca de categoria apagou o histórico ou permitiu novas alterações';
  ASSERT pg_temp.linha('a','p') @> '{"ativo":false,"produzido":30,"expedido":63}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','p','PERDA',1,'quebrado',gen_random_uuid()::text,linha->>'revisao')
    @> '{"error":"product_not_found"}';
  linha := pg_temp.linha('b','kg');
  ASSERT linha @> '{"ativo":false,"unidade":"KG","sobra":0.298,"diferenca":-0.001}';
  ASSERT registrar_conferencia('dono','teste',hoje,'b','kg','SOBRA',1,NULL,gen_random_uuid()::text,linha->>'revisao')
    ? 'error', 'Recontagem em unidade incompatível com a de origem';
END;
$historico$;
RESET ROLE;

-- A foto de implantação é futura em relação às vendas históricas. O painel antigo
-- não conhecia a entrada de pão entre o primeiro e o segundo atendimento.
DO $legado$
DECLARE ontem date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date-1;
BEGIN
  INSERT INTO "Product"(id,"tenantId",name,type,"unitMeasure")
    VALUES ('antigo','r1','Pão antigo','PAO_FRANCES','UN');
  INSERT INTO conferencia_base(rede,loja,produto,quantidade,criado_em)
    VALUES ('r1','b','antigo',300,clock_timestamp());
  INSERT INTO "Sale"(id,"storeId","tenantId","saleDate","paymentStatus",total)
    SELECT id,'b','r1',ontem+hora,estado,100
    FROM (VALUES ('l1',time '08:00','APROVADO'),('l2',time '10:00','APROVADO'),
      ('l3',time '11:00','APROVADO'),('l4',time '12:00','CANCELADO')) v(id,hora,estado);
  INSERT INTO "SaleItem"(id,"saleId","productId",quantity)
    SELECT id,id,'antigo',q FROM (VALUES ('l1',10),('l2',30),('l3',9),('l4',1)) i(id,q);
  INSERT INTO "StockMovement"(id,"saleId","storeId","tenantId","productId",reason,type,quantity,"balanceBefore","balanceAfter")
    SELECT id,id,'b','r1','antigo','VENDA','SAIDA',q,antes,antes-q
    FROM (VALUES ('l1',10,15),('l2',30,200),('l3',9,170),('l4',1,999)) i(id,q,antes);
  ASSERT pg_temp.linha('b','antigo',ontem) @>
    '{"inicial":200,"vendido":49,"esperado":161,"sobra":null,"diferenca":null,"saldoAtual":null,"enviado":0}',
    'Reconstrução anterior à implantação perdeu a mudança de saldo ou somou a venda duas vezes';
  ASSERT pg_temp.linha('b','antigo') @> '{"inicial":300,"esperado":300,"vendido":0}',
    'A consulta histórica interferiu na base da implantação';
END;
$legado$;
