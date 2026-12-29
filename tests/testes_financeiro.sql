-- Somente no PostgreSQL em memória de testes_monitor_caixas.cjs, após testes_custos.sql.
DO $$ BEGIN
  IF version() NOT LIKE '%PGlite%' THEN RAISE EXCEPTION 'Use testes_monitor_caixas.cjs'; END IF;
END $$;
SET plpgsql.check_asserts = on;
-- r1 já tem vendas e perdas sem ficha. Uma rede separada permite conferir a DRE completa.
INSERT INTO "Tenant" (id) VALUES ('rf');
INSERT INTO "Store" (id,"tenantId",name,active) VALUES
  ('forno','rf','Produção',true),('fa','rf','Loja A',true),('fb','rf','Loja B',true),('fd','rf','Fechada',false);
INSERT INTO producao_config (rede,origem) VALUES ('rf','forno');
INSERT INTO "User" (id,email,name,password,role,"tenantId",active)
VALUES ('fin','fin','Maria',extensions.crypt('teste',extensions.gen_salt('bf',4)),'DONO','rf',true);
INSERT INTO "Product" (id,"tenantId",name,type,"unitMeasure","priceSale","priceCost") VALUES
  ('cafe','rf','Café','NORMAL','KG',1000,500),('empada','rf','Empada','SALGADO','UN',500,0);

-- APLICAR FINANCEIRO
DO $privilegios$
DECLARE tabela text; funcao text;
BEGIN
  FOREACH tabela IN ARRAY ARRAY['financeiro_movimento','revenda_custo'] LOOP
    ASSERT (SELECT relrowsecurity FROM pg_class WHERE oid=tabela::regclass);
    ASSERT NOT has_table_privilege('anon',tabela,'SELECT,INSERT,UPDATE,DELETE')
       AND NOT has_table_privilege('authenticated',tabela,'SELECT,INSERT,UPDATE,DELETE');
  END LOOP;
  FOREACH funcao IN ARRAY ARRAY['registrar_custo_revenda()','categorias_financeiras()'] LOOP
    ASSERT NOT has_function_privilege('anon',funcao,'EXECUTE') AND NOT has_function_privilege('authenticated',funcao,'EXECUTE');
  END LOOP;
  ASSERT (SELECT count(*)=2 AND bool_and(has_function_privilege('anon',oid,'EXECUTE')
     AND NOT has_function_privilege('authenticated',oid,'EXECUTE')) FROM pg_proc
     WHERE proname IN ('salvar_despesa','get_financeiro'));
  ASSERT (SELECT count(*)=1 AND min(valor)=500 FROM revenda_custo WHERE produto='cafe'),
    'Reaplicação da migração duplicou o custo inicial';
END;
$privilegios$;
SET ROLE anon;
CREATE FUNCTION pg_temp.dre(dias integer DEFAULT 0) RETURNS jsonb LANGUAGE sql AS $$
  SELECT get_financeiro('fin','teste',hoje-dias,hoje-dias)
  FROM (SELECT (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date hoje) d;
$$;
CREATE FUNCTION pg_temp.despesa(loja text,categoria text,valor int,dias int DEFAULT 0)
RETURNS jsonb LANGUAGE sql AS $$
  SELECT jsonb_build_object('lojaId',loja,'categoria',categoria,'descricao','Pagamento '||categoria,
    'valor',valor,'dia',(clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date-dias);
$$;
CREATE FUNCTION pg_temp.gravar(dados jsonb,op text DEFAULT gen_random_uuid()::text,acao text DEFAULT 'LANCAR')
RETURNS jsonb LANGUAGE sql AS $$
  SELECT salvar_despesa('fin','teste',op,acao,dados);
$$;

DO $acesso$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  painel jsonb; usuario text; op text := gen_random_uuid()::text;
  dados jsonb := pg_temp.despesa(NULL,'ALUGUEL',200);
BEGIN
  FOREACH usuario IN ARRAY ARRAY['caixa','gerente','desativado','rede-inativa'] LOOP
    ASSERT get_financeiro(usuario,'teste') ? 'error';
    ASSERT salvar_despesa(usuario,'teste',op,'LANCAR',dados) ? 'error';
  END LOOP;
  ASSERT get_financeiro('fin','errada') @> '{"error":"invalid_credentials"}';
  ASSERT get_financeiro('ana@forno.test','forno-teste-01') @> '{"error":"forbidden"}';
  ASSERT salvar_despesa('ana@forno.test','forno-teste-01',op,'LANCAR',dados) @> '{"error":"forbidden"}';
  ASSERT get_financeiro('fin','teste',hoje-93,hoje) @> '{"error":"invalid_period"}';
  ASSERT get_financeiro('fin','teste',hoje,hoje+1) @> '{"error":"invalid_period"}';
  ASSERT get_financeiro('fin','teste',hoje,hoje-1) @> '{"error":"invalid_period"}';
  ASSERT get_financeiro('fin','teste',hoje-92,hoje)->>'inicio'=(hoje-92)::text;
  painel := get_financeiro('fin','teste');
  ASSERT painel @> '{"perfil":"DONO","redeId":"rf","usuarioId":"fin","despesas":[],"pendencias":[],
    "lojas":[{"id":"forno","ativa":true},{"id":"fa"},{"id":"fb"}],
    "categorias":[{"id":"ENERGIA","grupo":"OPERACIONAL"},{"id":"IMPOSTOS","grupo":"TRIBUTO"},
                  {"id":"JUROS","grupo":"FINANCEIRA"}],
    "rede":{"bruto":0,"lucroLiquido":0,"margem":null}}'
    AND jsonb_array_length(painel->'lojas')=3 AND painel->>'fim'=hoje::text
    AND painel->>'inicio'=date_trunc('month',hoje)::date::text
    AND NOT painel ?| ARRAY['produtos','ingredientes','resultados','consumo'];

  painel := get_financeiro('dono','teste',hoje,hoje);
  ASSERT painel->'rede' @> '{"bruto":4482,"desconto":122,"receitaLiquida":4360,"custoProducao":null,
    "custoRevenda":null,"perdas":null,"lucroBruto":null,"resultadoOperacional":null,"lucroLiquido":null,"margem":null}',
    'Resultado artificial apesar de custos de produção, perdas e revenda incompletos';
  ASSERT jsonb_array_length(painel->'pendencias')=5 AND painel->'pendencias' @> '[
    {"lojaId":"b","produtoId":"p","tipo":"FICHA","quantidade":13,"receita":675},
    {"lojaId":"b","produtoId":"kg","tipo":"FICHA","quantidade":0.401,"receita":405},
    {"lojaId":"j","produtoId":"p","tipo":"FICHA","quantidade":3,"receita":227},
    {"lojaId":"j","produtoId":"torta","unidade":"UN","tipo":"FICHA","quantidade":1},
    {"lojaId":"b","produtoId":"un","tipo":"REVENDA","quantidade":1,"receita":599}]',
    'Custo de implantação retroagiu ou as pendências misturaram produtos e unidades';
END;
$acesso$;

DO $producao$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date; id text; revisao text;
BEGIN
  id := salvar_custo_producao('fin','teste',gen_random_uuid()::text,'INGREDIENTE',
    '{"id":null,"versao":0,"nome":"Frango","unidade":"KG","embalagem":2,"preco":600}')->>'id';
  ASSERT salvar_custo_producao('fin','teste',gen_random_uuid()::text,'FICHA',
    jsonb_build_object('produtoId','empada','versao',0,'unidade','UN','rendimento',2,'extras',20,
      'itens',jsonb_build_array(jsonb_build_object('ingredienteId',id,'quantidade',0.6)))) @> '{"success":true}';
  ASSERT registrar_producao('fin','teste',gen_random_uuid()::text,'empada','FORNADA','[{"quantidade":20}]')
    @> '{"success":true}';
  ASSERT registrar_producao('fin','teste',gen_random_uuid()::text,'empada','EXPEDICAO','[{"lojaId":"fa","quantidade":10}]')
    @> '{"success":true}';
  SELECT x->>'revisao' INTO revisao FROM jsonb_array_elements(get_conferencia_lojas('fin','teste',hoje)->'linhas') x
    WHERE x->>'lojaId'='fa' AND x->>'produtoId'='empada';
  ASSERT registrar_conferencia('fin','teste',hoje,'fa','empada','PERDA',2,'Quebrou',gen_random_uuid()::text,revisao)
    @> '{"success":true}';
END;
$producao$;
RESET ROLE;

INSERT INTO "Product" (id,"tenantId",name,type,"unitMeasure","priceSale","priceCost")
  VALUES ('leite','rf','Leite integral','NORMAL','UN',300,100);
DO $vendas$
DECLARE antiga timestamp; agora timestamp;
BEGIN
  -- Venda offline de 500 g a custo de 500/kg chega depois da mudança para 800/kg.
  SELECT criado_em AT TIME ZONE 'America/Sao_Paulo' INTO antiga
    FROM producao_operacao WHERE rede='rf' AND acao='EXPEDICAO';
  UPDATE "Product" SET "priceCost"=800 WHERE id='cafe';
  agora := clock_timestamp() AT TIME ZONE 'America/Sao_Paulo';
  INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,discount,total,"paymentStatus") VALUES
    ('f1','fa','rf',antiga,3000,150,2850,'APROVADO'),('f2','fa','rf',agora,250,0,250,'APROVADO'),
    ('f3','fb','rf',agora,600,0,600,'APROVADO'),('f4','fa','rf',agora,300,0,300,'CANCELADO'),
    ('f5','fb','rf',agora,300,0,300,'PENDENTE');
  INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type) VALUES
    ('fi1','f1','empada',5,500,2500,'SALGADO'),('fi2','f1','cafe',0.5,1000,500,'NORMAL'),
    ('fi3','f2','cafe',0.25,1000,250,'NORMAL'),('fi4','f3','leite',2,300,600,'NORMAL'),
    ('fi5','f4','leite',1,300,300,'NORMAL'),('fi6','f5','leite',1,300,300,'NORMAL');
END;
$vendas$;

SET ROLE anon;
DO $despesas$
DECLARE op text := gen_random_uuid()::text; canc text := gen_random_uuid()::text;
  dados jsonb := pg_temp.despesa('fa','ENERGIA',909); pedido jsonb; r jsonb; invalido jsonb;
BEGIN
  ASSERT pg_temp.gravar(dados,'sem-uuid') @> '{"error":"invalid_payload"}';
  ASSERT pg_temp.gravar(dados,op,'EDITAR') @> '{"error":"invalid_payload"}';
  ASSERT pg_temp.gravar(dados-'lojaId') @> '{"error":"invalid_payload"}';
  FOREACH invalido IN ARRAY ARRAY['{"valor":0}'::jsonb,'{"valor":-1}','{"valor":"200"}','{"valor":1.5}',
    '{"valor":100000001}','{"descricao":"  ab "}',jsonb_build_object('descricao',repeat('a',141))] LOOP
    ASSERT pg_temp.gravar(dados||invalido) @> '{"error":"invalid_payload"}', 'Despesa inválida aceita '||invalido;
  END LOOP;
  ASSERT pg_temp.gravar(dados||'{"categoria":"VENDA"}') @> '{"error":"invalid_category"}';
  ASSERT pg_temp.gravar(dados||'{"dia":"2025-02-29"}') @> '{"error":"invalid_period"}';
  ASSERT pg_temp.gravar(dados||'{"dia":"1999-12-31"}') @> '{"error":"invalid_period"}';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','ENERGIA',500,-1)) @> '{"error":"invalid_period"}';
  ASSERT pg_temp.gravar(dados||'{"lojaId":"fd"}') @> '{"error":"store_not_found"}';
  ASSERT pg_temp.gravar(dados||'{"lojaId":"b"}') @> '{"error":"store_not_found"}';
  r := pg_temp.gravar(dados,op);
  ASSERT r @> '{"success":true,"acao":"LANCAR"}' AND r->>'operacao'=op AND r->>'id'=op;
  ASSERT pg_temp.gravar(dados,op)=r;
  ASSERT pg_temp.gravar(dados||'{"valor":908}',op) @> '{"error":"operation_conflict"}';
  pedido := jsonb_build_object('id',op,'motivo','Valor incorreto');
  ASSERT salvar_despesa('dono','teste',canc,'CANCELAR',pedido) @> '{"error":"expense_not_found"}';
  ASSERT pg_temp.gravar(pedido||'{"motivo":"  "}',canc,'CANCELAR') @> '{"error":"invalid_payload"}';
  r := pg_temp.gravar(pedido,canc,'CANCELAR');
  ASSERT r @> '{"success":true,"acao":"CANCELAR"}' AND r->>'operacao'=canc AND r->>'id'=op;
  ASSERT pg_temp.gravar(pedido,canc,'CANCELAR')=r;
  ASSERT pg_temp.gravar(pedido||'{"motivo":"Outro valor"}',canc,'CANCELAR') @> '{"error":"operation_conflict"}';
  ASSERT pg_temp.gravar(pedido,gen_random_uuid()::text,'CANCELAR') @> '{"error":"already_cancelled"}';
  ASSERT pg_temp.gravar(pedido||jsonb_build_object('id',canc),gen_random_uuid()::text,'CANCELAR')
    @> '{"error":"expense_not_found"}';
  ASSERT pg_temp.gravar(dados,op) @> '{"success":true}', 'Reenvio após cancelamento';
  ASSERT pg_temp.dre()->'rede' @> '{"despesasTotal":0,"custoProducao":500,"custoRevenda":650,"perdas":200,
    "lucroLiquido":2350}', 'Reativou despesa, deduziu fornada ou aplicou novo custo a venda antiga';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','ENERGIA',400)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','PESSOAL',200)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','IMPOSTOS',100)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','CARTAO',50)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fb','IMPOSTOS',50)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fb','ALUGUEL',600)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fb','JUROS',25)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa(NULL,'ALUGUEL',200)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa(NULL,'JUROS',100)) ? 'success';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','ENERGIA',1234,1)) ? 'success';
END;
$despesas$;

DO $resultado$
DECLARE painel jsonb := pg_temp.dre(); hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
BEGIN
  ASSERT jsonb_array_length(painel->'despesas')=10 AND painel->'despesas' @> '[
    {"lojaId":"fa","valor":909,"cancelada":true,"autor":"Maria","canceladaPor":"Maria","motivo":"Valor incorreto"},
    {"lojaId":null,"loja":"Rede","valor":200,"categoria":"ALUGUEL","cancelada":false,"motivo":null}]'
    AND (SELECT count(*)=1 AND bool_and(d->>'canceladaEm' IS NOT NULL AND d->>'criadoEm' IS NOT NULL)
      FROM jsonb_array_elements(painel->'despesas') d WHERE d->>'cancelada'='true'),
    'Histórico de cancelamento incompleto ou duplicado';
  ASSERT painel @> '{"pendencias":[],"rede":{"lojaId":null,"bruto":3850,"desconto":150,"tributos":150,
    "receitaLiquida":3550,"custoProducao":500,"custoRevenda":650,"perdas":200,"lucroBruto":2200,
    "operacionais":1400,"resultadoOperacional":800,"financeiras":175,"lucroLiquido":625,"margem":17.61,
    "despesasTotal":1725,"despesasRede":300,"porCategoria":[{"categoria":"ALUGUEL","valor":800},
      {"categoria":"ENERGIA","valor":400},{"categoria":"JUROS","valor":125},{"categoria":"IMPOSTOS","valor":150}]}}',
    'DRE consolidada, despesas centrais ou arredondamento da margem incorreto';
  ASSERT jsonb_array_length(painel->'porLoja')=3 AND painel->'porLoja' @> '[
    {"lojaId":"fa","bruto":3250,"desconto":150,"tributos":100,"receitaLiquida":3000,"custoProducao":500,
      "custoRevenda":450,"perdas":200,"lucroBruto":1850,"operacionais":600,"resultadoOperacional":1250,
      "financeiras":50,"lucroLiquido":1200,"margem":40,"despesasTotal":750,"despesasRede":0},
    {"lojaId":"fb","bruto":600,"desconto":0,"tributos":50,"receitaLiquida":550,"custoProducao":0,
      "custoRevenda":200,"perdas":0,"lucroBruto":350,"operacionais":600,"resultadoOperacional":-250,
      "financeiras":25,"lucroLiquido":-275,"margem":-50,"despesasTotal":675,"despesasRede":0},
    {"lojaId":"forno","bruto":0,"custoProducao":0,"perdas":0,"despesasTotal":0,"lucroLiquido":0,"margem":null}]',
    'Incluiu produção não vendida, venda cancelada, despesa de rede ou loja incorreta';
  painel := pg_temp.dre(1);
  ASSERT jsonb_array_length(painel->'despesas')=1 AND painel#>>'{despesas,0,dia}'=(hoje-1)::text
    AND painel->'rede' @> '{"bruto":0,"despesasTotal":1234,"operacionais":1234,"lucroLiquido":-1234,"margem":null}',
    'Despesa de ontem foi contabilizada pela data de criação';
  ASSERT get_financeiro('fin','teste',hoje-1,hoje)->'rede' @> '{"despesasTotal":2959,"lucroLiquido":-609}';
  ASSERT get_financeiro('dono','teste',hoje-1,hoje)->'despesas'='[]'::jsonb, 'Outra rede leu as despesas';
END;
$resultado$;
RESET ROLE;

-- Um intervalo sem preço deve continuar pendente mesmo após a correção no cadastro.
UPDATE "Product" SET "priceCost"=0 WHERE id='leite';
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,discount,total,"paymentStatus")
  VALUES ('sem-preco','fb','rf',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',900,30,870,'APROVADO');
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type)
  VALUES ('sem-preco','sem-preco','leite',3,300,900,'NORMAL');
SET ROLE anon;
DO $$ BEGIN
  ASSERT pg_temp.dre()->'pendencias' @> '[{"lojaId":"fb","produtoId":"leite","tipo":"REVENDA","quantidade":3}]';
END $$;
RESET ROLE;
UPDATE "Product" SET "priceCost"=160 WHERE id='leite';
UPDATE "Store" SET active=false WHERE id='fa';
SET ROLE anon;
DO $incompleto$
DECLARE painel jsonb := pg_temp.dre();
BEGIN
  ASSERT painel @> '{"pendencias":[{"lojaId":"fb","produtoId":"leite","tipo":"REVENDA","quantidade":3,"receita":870}],
    "rede":{"receitaLiquida":4420,"custoProducao":500,"perdas":200,"custoRevenda":null,"lucroBruto":null,
            "resultadoOperacional":null,"lucroLiquido":null,"margem":null},
    "lojas":[{"id":"fa","ativa":false}],
    "porLoja":[{"lojaId":"fa","lucroLiquido":1200},{"lojaId":"fb","custoRevenda":null,"margem":null}]}',
    'Custo ausente contaminou outra loja ou o histórico desapareceu ao desativá-la';
  ASSERT pg_temp.gravar(pg_temp.despesa('fa','GAS',55)) @> '{"error":"store_not_found"}';
END;
$incompleto$;
RESET ROLE;
DO $$ BEGIN
  ASSERT (SELECT count(*)=12 AND count(cancela)=1 FROM financeiro_movimento WHERE rede='rf');
  ASSERT (SELECT count(*)=3 FROM revenda_custo WHERE rede='rf' AND produto='leite');
  ASSERT (SELECT quantity=8 FROM "StoreProduct" WHERE "productId"='empada' AND "storeId"='fa');
  ASSERT (SELECT total=2850 AND discount=150 FROM "Sale" WHERE id='f1');
END $$;
