-- Somente no PostgreSQL em memória de testes_monitor_caixas.cjs.
DO $$ BEGIN
  IF version() NOT LIKE '%PGlite%' THEN RAISE EXCEPTION 'Use testes_monitor_caixas.cjs'; END IF;
END $$;
ALTER TABLE "User" ADD PRIMARY KEY (id), ADD UNIQUE (email), ADD COLUMN name text,
  ADD COLUMN "storeId" text, ADD COLUMN "createdAt" timestamp, ADD COLUMN "updatedAt" timestamp;
UPDATE "User" SET name=email,"storeId"=CASE WHEN role='ATENDENTE' THEN 'a' END;
ALTER TABLE "Product" ADD COLUMN "unitMeasure" text DEFAULT 'UN';
UPDATE "Store" SET name='Padaria Produção' WHERE id='a';
UPDATE "Store" SET name='Padaria Centro' WHERE id='b';
INSERT INTO "Store" VALUES ('j','r1','Padaria Japão',true);
INSERT INTO "Product" (id,"tenantId",name,type,"unitMeasure") VALUES
  ('kg','r1','Massa','PRODUCAO','KG'),('un','r1','Leite','NORMAL','UN');
-- APLICAR PRODUCAO
DO $$ BEGIN
  ASSERT (SELECT count(*)=1 AND bool_and(mestre IS NULL AND origem='a') FROM producao_config);
  ASSERT NOT has_table_privilege('anon','producao_config','SELECT,INSERT,UPDATE,DELETE');
  ASSERT NOT has_table_privilege('authenticated','producao_operacao','SELECT,INSERT,UPDATE,DELETE');
  ASSERT NOT has_table_privilege('anon','producao_permissao','SELECT,INSERT,UPDATE,DELETE');
  ASSERT NOT has_function_privilege('anon','public.producao_acesso(text,text,boolean)','EXECUTE');
END $$;

SET ROLE anon;
DO $equipe$
DECLARE r jsonb; escolha jsonb; antigo jsonb;
  cadastro jsonb := '{"nome":"Ana Luz","email":"ANA@forno.test","senha":"forno-teste-01","lojaId":"a"}';
  lote jsonb := '[{"quantidade":20}]';
  op text := gen_random_uuid()::text;
BEGIN
  ASSERT get_producao('dono','incorreta') @> '{"error":"invalid_credentials"}';
  ASSERT get_producao('desativado','teste') ? 'error';
  ASSERT get_producao('outro','teste') @> '{"error":"origin_not_found"}';
  ASSERT get_producao('caixa','teste') @> '{"error":"forbidden"}';
  ASSERT get_producao('gerente','teste') @> '{"error":"forbidden"}';
  ASSERT registrar_producao('caixa','teste',op,'p','FORNADA',lote) @> '{"error":"forbidden"}';
  r := get_producao('dono','teste');
  ASSERT r @> '{"perfil":"DONO","usuarioId":"dono","redeId":"r1","origem":{"id":"a"},
    "produtos":[{"id":"p","saldo":120}],"lojas":[{"id":"b"},{"id":"j"}],"registros":[],
    "funcionarios":[{"id":"caixa","mestre":false,"individual":false}]}' AND jsonb_array_length(r->'lojas')=2
    AND jsonb_array_length(r->'produtos')=2 AND NOT r::text LIKE '%password%', 'Escopo da visão inicial';
  ASSERT gerir_equipe_producao('dono','teste','MESTRE','{"usuarioId":"caixa"}') ? 'error', 'Promoveu conta da loja';
  ASSERT gerir_equipe_producao('caixa','teste','CRIAR',cadastro) ? 'error';
  ASSERT gerir_equipe_producao('dono','teste','CRIAR',cadastro||'{"lojaId":"c"}') ? 'error';
  ASSERT gerir_equipe_producao('dono','teste','CRIAR',cadastro||'{"senha":"1234"}') ? 'error';
  ASSERT gerir_equipe_producao('dono','teste','CRIAR',cadastro||jsonb_build_object('senha',repeat('ã',37))) ? 'error';
  r := gerir_equipe_producao('dono','teste','CRIAR',cadastro);
  ASSERT r @> '{"success":true}';
  escolha := r - 'success';
  ASSERT gerir_equipe_producao('dono','teste','CRIAR',cadastro) @> '{"error":"email_unavailable"}';
  ASSERT get_producao('ana@forno.test','forno-teste-01') @> '{"error":"forbidden"}';
  ASSERT gerir_equipe_producao('dono','teste','MESTRE',escolha) @> '{"success":true}';
  ASSERT get_producao('ana@forno.test','forno-teste-01') @> '{"perfil":"MESTRE","funcionarios":[]}';
  ASSERT gerir_equipe_producao('ana@forno.test','forno-teste-01','REMOVER',escolha) @> '{"error":"forbidden"}';
  ASSERT registrar_producao('ana@forno.test','forno-teste-01',op,'p','FORNADA',lote) @> '{"success":true,"saldo":140}';
  antigo := escolha;
  escolha := gerir_equipe_producao('dono','teste','CRIAR',cadastro||'{"nome":"Beto","email":"b@forno.test"}') - 'success';
  ASSERT gerir_equipe_producao('dono','teste','MESTRE',escolha||'{"mestreAnteriorId":null}') @> '{"error":"master_changed"}';
  ASSERT gerir_equipe_producao('dono','teste','MESTRE',escolha) @> '{"success":true}';
  ASSERT get_producao('ana@forno.test','forno-teste-01') ? 'error';
  ASSERT gerir_equipe_producao('dono','teste','REMOVER',antigo) @> '{"error":"master_changed"}';
  ASSERT get_producao('b@forno.test','forno-teste-01') @> '{"perfil":"MESTRE"}';
  ASSERT gerir_equipe_producao('dono','teste','REMOVER',escolha) @> '{"success":true}';
  ASSERT registrar_producao('b@forno.test','forno-teste-01',op,'p','FORNADA',lote) @> '{"error":"forbidden"}';
END;
$equipe$;

DO $distribuicao$
DECLARE op text := gen_random_uuid()::text; r jsonb; x jsonb;
  lote jsonb := '[{"lojaId":"b","quantidade":39},{"lojaId":"j","quantidade":11}]';
BEGIN
  FOREACH x IN ARRAY ARRAY['[]'::jsonb,'[{}]','[{"lojaId":"a","quantidade":1}]',
    '[{"lojaId":"b","quantidade":1.1}]','[{"lojaId":"b","quantidade":-1}]','[{"lojaId":"b","quantidade":0}]',
    '[{"lojaId":"b","quantidade":1},{"lojaId":"b","quantidade":1}]',
    '[{"lojaId":"b","quantidade":5},{"lojaId":"c","quantidade":1}]',
    '[{"lojaId":"d","quantidade":5}]','[{"lojaId":"b","quantidade":"9"}]'] LOOP
    ASSERT registrar_producao('dono','teste',op,'p','EXPEDICAO',x) ? 'error', 'Lote inválido '||x;
  END LOOP;
  ASSERT registrar_producao('dono','teste',op,'p','EXPEDICAO','[{"lojaId":"b","quantidade":141}]')
    @> '{"error":"insufficient_stock"}';
  ASSERT registrar_producao('dono','teste',op,'p2','EXPEDICAO',lote) ? 'error';
  ASSERT registrar_producao('dono','teste',op,'un','EXPEDICAO',lote) ? 'error';
  ASSERT registrar_producao('dono','teste',op,'p','FORNADA',lote) ? 'error';
  ASSERT registrar_producao('dono','teste',op,'p','EXPEDICAO',lote) @> '{"success":true,"saldo":90,"repetida":false}';
  ASSERT registrar_producao('dono','teste',op,'p','EXPEDICAO',lote) @> '{"success":true,"saldo":90,"repetida":true}';
  ASSERT registrar_producao('dono','teste',op,'p','FORNADA','[{"quantidade":2}]') @> '{"error":"operation_conflict"}';
  r := get_producao('dono','teste');
  ASSERT jsonb_array_length(r->'registros')=3 AND r->'registros' @>
   '[{"acao":"FORNADA","autor":"Ana Luz","quantidade":20},{"destino":"Padaria Japão","quantidade":11},
     {"destino":"Padaria Centro","quantidade":39,"autor":"dono"}]';
  ASSERT get_producao('dono','teste','2001-01-01')->'registros'='[]'::jsonb;
  ASSERT pull_cadastros('id-a.segredo') @> '{"error":"update_required"}';
  ASSERT pull_cadastros_condicional('legado','') @> '{"error":"update_required"}';
  PERFORM set_config('request.headers','{"x-pdv-estoque":"2"}',true);
  ASSERT pull_cadastros('id-a.segredo') @> '{"storeProducts":[{"productId":"p","quantity":90}],
    "ownerAdjustments":[{"quantityRemoved":50,"quantityAdded":null,"quantity":90}]}';
  ASSERT pull_cadastros('legado') @> '{"ownerAdjustments":[{"quantityAdded":39,"quantity":51}]}';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'kg','FORNADA','[{"quantidade":1.2345}]') ? 'error';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,'kg','FORNADA','[{"quantidade":1.234}]')
    @> '{"success":true,"saldo":1.234}';
  ASSERT push_estoque('{"stock":[{"productId":"kg","quantity":1,"expectedQuantity":1.234},
    {"productId":"p","quantity":99,"expectedQuantity":140}]}','id-a.segredo') @> '{"error":"stock_conflict","stock":0}';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":140}]}','id-a.segredo') @> '{"error":"stock_conflict"}';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":-1,"expectedQuantity":90}]}','id-a.segredo') ? 'error';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":9,"expectedQuantity":null}]}','id-a.segredo') ? 'error';
  ASSERT push_estoque('{"stock":[{"productId":"p2","quantity":7}]}','id-a.segredo') ? 'error';
  ASSERT push_estoque('{"stock":[{"productId":"un","quantity":1,"expectedQuantity":null}]}','id-a.segredo') @> '{"stock":1}';
  ASSERT push_estoque('{"stock":[{"productId":"un","quantity":2}]}','id-a.segredo') @> '{"stock":1}';
  ASSERT push_estoque('{"stock":[{"productId":"p","quantity":89,"expectedQuantity":90}]}','id-a.segredo') @> '{"stock":1}';
END;
$distribuicao$;
RESET ROLE;
DO $$ BEGIN
  ASSERT (SELECT quantity=1.234 FROM "StoreProduct" WHERE "productId"='kg' AND "storeId"='a'), 'Lote parcial';
  ASSERT (SELECT quantity=51 FROM "StoreProduct" WHERE "productId"='p' AND "storeId"='b');
  ASSERT (SELECT quantity=11 FROM "StoreProduct" WHERE "productId"='p' AND "storeId"='j');
  ASSERT (SELECT count(*)=3 AND bool_and("isSynced" AND "syncedAt" IS NOT NULL AND "userId"='dono')
    AND sum("balanceAfter"-"balanceBefore")=0 FROM "StockMovement" WHERE reason='EXPEDICAO');
  ASSERT (SELECT count(*)=5 FROM producao_permissao);
  ASSERT (SELECT mestre IS NULL FROM producao_config WHERE rede='r1');
  ASSERT (SELECT count(*)=2 AND bool_and(role='ATENDENTE' AND password LIKE '$2a$%') FROM "User" WHERE email LIKE '%@forno.test');
END $$;
