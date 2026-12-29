-- Somente no PostgreSQL em memória de testes_monitor_caixas.cjs, após testes_conferencia.sql.
DO $$ BEGIN
  IF version() NOT LIKE '%PGlite%' THEN RAISE EXCEPTION 'Use testes_monitor_caixas.cjs'; END IF;
END $$;
SET plpgsql.check_asserts = on;
ALTER TABLE "Product" ADD COLUMN "priceSale" integer DEFAULT 75, ADD COLUMN "priceCost" integer DEFAULT 0;
ALTER TABLE "Sale" ADD COLUMN subtotal integer, ADD COLUMN discount integer DEFAULT 0;
ALTER TABLE "SaleItem" ADD COLUMN "priceUnit" integer, ADD COLUMN subtotal integer, ADD COLUMN type text;

-- A suíte anterior simulou uma troca de categoria e unidade no fim do dia.
UPDATE "Product" SET type='PAO_FRANCES' WHERE id='p';
UPDATE "Product" SET "unitMeasure"='KG',"priceSale"=1500 WHERE id='kg';
UPDATE "Product" SET "priceSale"=600,"priceCost"=350 WHERE id='un';
INSERT INTO "Product" (id,"tenantId",name,type,"unitMeasure","priceSale") VALUES
  ('rosca','r1','Rosca','PRODUCAO','UN',100), ('torta','r1','Torta','BOLO','KG',1200);
UPDATE "Sale" SET subtotal=total;
UPDATE "SaleItem" i SET type=p.type,"priceUnit"=p."priceSale",subtotal=round(i.quantity*p."priceSale")
FROM "Product" p WHERE p.id=i."productId";
UPDATE "SaleItem" SET subtotal=100,"priceUnit"=round(100/quantity) WHERE "productId"='antigo';

-- Centro vendeu 10 pães e 300 g de massa em quatro linhas com desconto de 10%.
UPDATE "Sale" SET discount=120,total=1080 WHERE id='ok';
-- Três pães por R$ 2,27. O caixa arredonda o preço unitário, mas mantém o subtotal exato.
UPDATE "Sale" SET subtotal=227,total=227 WHERE id='j-hoje';
UPDATE "SaleItem" SET "priceUnit"=76,subtotal=227 WHERE "saleId"='j-hoje';

-- APLICAR CUSTOS
DO $privilegios$
BEGIN
  ASSERT (SELECT relrowsecurity FROM pg_class WHERE oid='public.custo_versao'::regclass);
  ASSERT NOT has_table_privilege('anon','public.custo_versao','SELECT,INSERT,UPDATE,DELETE')
     AND NOT has_table_privilege('authenticated','public.custo_versao','SELECT,INSERT,UPDATE,DELETE');
  ASSERT NOT has_function_privilege('anon','public.custo_lote(jsonb,jsonb)','EXECUTE')
     AND NOT has_function_privilege('anon','public.encerrar_ficha_unidade()','EXECUTE');
  ASSERT NOT has_function_privilege('anon','public.custo_lote(jsonb,jsonb)','EXECUTE')
     AND NOT has_function_privilege('authenticated','public.custo_lote(jsonb,jsonb)','EXECUTE');
  ASSERT (SELECT count(*)=2 AND bool_and(has_function_privilege('anon',oid,'EXECUTE')
    AND NOT has_function_privilege('authenticated',oid,'EXECUTE'))
    FROM pg_proc WHERE proname IN ('get_custos_producao','salvar_custo_producao'));
END;
$privilegios$;
SET ROLE anon;
CREATE FUNCTION pg_temp.salvar(acao text,dados jsonb,op text DEFAULT gen_random_uuid()::text)
RETURNS jsonb LANGUAGE sql AS $$
  SELECT salvar_custo_producao('dono','teste',op,acao,dados);
$$;
CREATE FUNCTION pg_temp.custos() RETURNS jsonb LANGUAGE sql AS $$
  SELECT get_custos_producao('dono','teste',hoje,hoje)
  FROM (SELECT (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date AS hoje) d;
$$;

DO $inicial$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
  painel jsonb; usuario text; op text := gen_random_uuid()::text;
  farinha jsonb := '{"id":null,"versao":0,"nome":"Farinha","unidade":"KG","embalagem":2,"preco":300}';
BEGIN
  ASSERT get_custos_producao('dono','errada') @> '{"error":"invalid_credentials"}';
  FOREACH usuario IN ARRAY ARRAY['caixa','gerente','desativado','rede-inativa'] LOOP
    ASSERT get_custos_producao(usuario,'teste') ? 'error';
    ASSERT salvar_custo_producao(usuario,'teste',op,'INGREDIENTE',farinha) ? 'error';
  END LOOP;
  ASSERT get_custos_producao('ana@forno.test','forno-teste-01') @> '{"error":"forbidden"}';
  ASSERT salvar_custo_producao('ana@forno.test','forno-teste-01',op,'INGREDIENTE',farinha) @> '{"error":"forbidden"}';
  ASSERT get_custos_producao('dono','teste',hoje,hoje+1) @> '{"error":"invalid_period"}';
  ASSERT get_custos_producao('dono','teste',hoje,hoje-1) @> '{"error":"invalid_period"}';
  ASSERT get_custos_producao('dono','teste',hoje-93,hoje) @> '{"error":"invalid_period"}';
  ASSERT get_custos_producao('dono','teste',hoje-92,hoje)->>'inicio'=(hoje-92)::text;
  painel := get_custos_producao('dono','teste');
  ASSERT painel->>'fim'=hoje::text AND painel->>'inicio'=date_trunc('month',hoje)::date::text;
  painel := pg_temp.custos();
  ASSERT painel @> '{"perfil":"DONO","redeId":"r1","usuarioId":"dono","origem":{"id":"a"},
    "lojas":[{"id":"a"},{"id":"b"},{"id":"j"}],"ingredientes":[],"consumo":[],
    "produtos":[{"id":"rosca","unidade":"UN","precoVenda":100,"ficha":null},{"id":"torta","unidade":"KG"}]}'
    AND jsonb_array_length(painel->'lojas')=3 AND painel::text !~ 'Outra rede|password|segredo'
    AND NOT EXISTS (SELECT FROM jsonb_array_elements(painel->'produtos') p WHERE p->>'id' IN ('p2','un','n'));
  ASSERT jsonb_array_length(painel->'resultados')=5 AND painel->'resultados' @> '[
    {"lojaId":"a","produtoId":"p","produzido":30,"producaoSemFicha":30,"custoProducao":null,"lucro":0},
    {"lojaId":"b","produtoId":"p","vendido":10,"perdido":3,"receita":675,"vendaSemFicha":10,
     "perdaSemFicha":3,"custoVendido":null,"custoPerda":null,"lucro":null},
    {"lojaId":"b","produtoId":"kg","vendido":0.3,"perdido":0.101,"receita":405,"lucro":null},
    {"lojaId":"j","produtoId":"p","vendido":3,"receita":227,"custoPerda":0,"lucro":null}]',
    'Venda cancelada, pendente, expedição ou contagem alterou o resultado sem ficha';
  painel := get_custos_producao('dono','teste',hoje-1,hoje-1);
  ASSERT jsonb_array_length(painel->'resultados')=2 AND painel->'resultados' @> '[
    {"lojaId":"j","produtoId":"p","vendido":4,"receita":300},
    {"lojaId":"b","produtoId":"antigo","vendido":49,"receita":300}]', 'Data da venda antes da meia-noite local';
END;
$inicial$;

DO $cadastros$
DECLARE op text := gen_random_uuid()::text; r jsonb; invalido jsonb;
  farinha jsonb := '{"id":null,"versao":0,"nome":"Farinha","unidade":"KG","embalagem":2,"preco":300}';
  ovos jsonb := '{"id":null,"versao":0,"nome":"Ovos","unidade":"UN","embalagem":12,"preco":600}';
  ficha jsonb := '{"produtoId":"rosca","versao":0,"unidade":"UN","rendimento":3,"extras":4}';
  item jsonb; externo text;
BEGIN
  ASSERT pg_temp.salvar('INGREDIENTE',farinha,'invalida') ? 'error';
  FOREACH invalido IN ARRAY ARRAY['{"nome":"x"}'::jsonb,'{"unidade":"G"}','{"embalagem":0}','{"embalagem":0.0001}',
    '{"embalagem":1000001}','{"preco":0}','{"preco":1.1}','{"preco":100000001}','{"preco":"300"}'] LOOP
    ASSERT pg_temp.salvar('INGREDIENTE',farinha||invalido) ? 'error', 'Ingrediente inválido aceito '||invalido;
  END LOOP;
  r := pg_temp.salvar('INGREDIENTE',farinha,op);
  ASSERT r @> '{"success":true,"acao":"INGREDIENTE","versao":1}' AND length(r->>'id')>0;
  ASSERT pg_temp.salvar('INGREDIENTE',farinha,op) @> r, 'Reenvio duplicou o ingrediente';
  ASSERT pg_temp.salvar('INGREDIENTE',ovos,op) @> '{"error":"operation_conflict"}';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||'{"nome":"  FARINHA "}') @> '{"error":"duplicate_name"}';
  externo := salvar_custo_producao('outro','teste',gen_random_uuid()::text,'INGREDIENTE',farinha)->>'id';
  ASSERT externo<>r->>'id', 'Nome único deve respeitar a rede';
  farinha := farinha||jsonb_build_object('id',r->>'id','versao',1);
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||'{"nome":"Farofa"}') ? 'error';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||'{"unidade":"L"}') ? 'error';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||jsonb_build_object('id',externo)) ? 'error';
  PERFORM set_config('teste.farinha',farinha::text,false);
  r := pg_temp.salvar('INGREDIENTE',ovos);
  ASSERT r @> '{"success":true,"versao":1}';
  item := jsonb_build_object('ingredienteId',farinha->>'id','quantidade',0.6);
  ficha := ficha||jsonb_build_object('itens',jsonb_build_array(item,
    jsonb_build_object('ingredienteId',r->>'id','quantidade',0.5)));
  FOREACH invalido IN ARRAY ARRAY['{"itens":[]}'::jsonb,'{"extras":-1}','{"extras":0.1}','{"rendimento":0}',
    '{"rendimento":1.5}','{"unidade":"KG"}',jsonb_build_object('itens',jsonb_build_array(item,item)),
    jsonb_build_object('itens',jsonb_build_array(item||'{"quantidade":0.0001}')),
    jsonb_build_object('itens',jsonb_build_array(item||'{"quantidade":0}'))] LOOP
    ASSERT pg_temp.salvar('FICHA',ficha||invalido) ? 'error', 'Ficha inválida aceita '||invalido;
  END LOOP;
  ASSERT pg_temp.salvar('FICHA',ficha||jsonb_build_object('itens',jsonb_build_array(
    jsonb_build_object('ingredienteId',externo,'quantidade',1)))) @> '{"error":"ingredient_not_found"}';
  ASSERT pg_temp.salvar('FICHA',ficha||'{"produtoId":"p2"}') @> '{"error":"product_not_found"}';
  ASSERT pg_temp.salvar('FICHA',ficha||'{"produtoId":"un"}') @> '{"error":"product_not_found"}';
  ASSERT pg_temp.salvar('FICHA',ficha||'{"extras":100000000}') @> '{"error":"invalid_cost"}';
  ASSERT pg_temp.salvar('FICHA',jsonb_set(ficha,'{itens,0,versaoIngrediente}','2')) @> '{"error":"stale_version"}';
  op := gen_random_uuid()::text;
  r := pg_temp.salvar('FICHA',jsonb_set(ficha,'{itens,0,versaoIngrediente}','1'),op);
  ASSERT r @> '{"success":true,"acao":"FICHA","id":"rosca","versao":1}';
  ASSERT pg_temp.salvar('FICHA',jsonb_set(ficha,'{itens,0,versaoIngrediente}','1'),op) @> r;
  ASSERT pg_temp.salvar('FICHA',ficha) @> '{"error":"stale_version"}';
  PERFORM set_config('teste.rosca',ficha::text,false);
  ASSERT pg_temp.salvar('FICHA',ficha||'{"produtoId":"p"}') @> '{"success":true}';
  ASSERT pg_temp.salvar('FICHA',jsonb_build_object('produtoId','torta','versao',0,'unidade','KG',
    'rendimento',0.5,'extras',0,'itens',jsonb_build_array(item||'{"quantidade":0.5}'))) @> '{"success":true}';
  ASSERT pg_temp.custos() @> '{"produtos":[
    {"id":"rosca","ficha":{"versao":1,"custoLote":119,"custoUnitario":40}},
    {"id":"torta","ficha":{"versao":1,"custoLote":75,"custoUnitario":150}}],"consumo":[]}',
    'Preço do pacote, fração de ovo, extras ou aplicação retroativa da ficha';
END;
$cadastros$;

CREATE FUNCTION pg_temp.fornada(produto text,qtd numeric,destino text,perda numeric)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE hoje date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date;
BEGIN
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,produto,'FORNADA',
    jsonb_build_array(jsonb_build_object('quantidade',qtd))) @> '{"success":true}';
  ASSERT registrar_producao('dono','teste',gen_random_uuid()::text,produto,'EXPEDICAO',
    jsonb_build_array(jsonb_build_object('lojaId',destino,'quantidade',qtd))) @> '{"success":true}';
  IF perda>0 THEN
    ASSERT registrar_conferencia('dono','teste',hoje,destino,produto,'PERDA',perda,'Quebrou',
      gen_random_uuid()::text,pg_temp.linha(destino,produto)->>'revisao') @> '{"success":true}';
  END IF;
END $$;
SELECT pg_temp.fornada('rosca',6,'b',1),pg_temp.fornada('torta',1.234,'j',0.1);
RESET ROLE;

-- O desconto de 2 centavos do cupom de 800 é rateado em ordem de id sobre o acumulado.
-- Item de revenda recebe 599, as duas roscas recebem 99 e 100, totalizando 798.
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,discount,total,"paymentStatus")
SELECT id,loja,'r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',bruto,abate,bruto-abate,'APROVADO'
FROM (VALUES ('mista','b',800,2),('peso1','j',480,0),('pao-novo','b',75,0)) v(id,loja,bruto,abate);
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type) VALUES
  ('m1','mista','un',1,600,600,'NORMAL'),('m2','mista','rosca',1,100,100,'PRODUCAO'),
  ('m3','mista','rosca',1,100,100,'PRODUCAO'),('t1','peso1','torta',0.4,1200,480,'BOLO'),
  ('pnovo','pao-novo','p',1,75,75,'PAO_FRANCES');
SET ROLE anon;
DO $preco$
DECLARE farinha jsonb := current_setting('teste.farinha')::jsonb; r jsonb;
BEGIN
  r := pg_temp.custos();
  ASSERT r->'resultados' @> '[
    {"lojaId":"b","produtoId":"rosca","vendido":2,"receita":199,"custoVendido":79,"custoPerda":40,"lucro":80},
    {"lojaId":"b","produtoId":"p","vendido":11,"vendaSemFicha":10,"receita":750,"custoVendido":null,"lucro":null}]',
    'Arredondamento do custo antes da soma, rateio do desconto ou cobertura incompleta';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||'{"embalagem":0.001,"preco":100000000}') @> '{"error":"invalid_cost"}',
    'Alteração de preço permitiu superar o limite de custo da ficha';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha||'{"embalagem":1,"preco":200}') @> '{"success":true,"versao":2}';
  ASSERT pg_temp.salvar('INGREDIENTE',farinha) @> '{"error":"stale_version"}';
  r := pg_temp.custos();
  ASSERT r @> '{"ingredientes":[{"nome":"Farinha","versao":2,"embalagem":1,"preco":200}],
    "produtos":[{"id":"rosca","ficha":{"versao":1,"custoLote":149,"custoUnitario":50}},
                {"id":"torta","ficha":{"versao":1,"custoLote":100,"custoUnitario":200}}],
    "resultados":[{"lojaId":"a","produtoId":"rosca","produzido":6,"custoProducao":238},
                  {"lojaId":"j","produtoId":"torta","custoVendido":60,"custoPerda":15,"lucro":405}]}',
    'Preço novo deve atualizar todas as fichas e conservar o custo dos eventos anteriores';
END;
$preco$;
SELECT pg_temp.fornada('rosca',6,'b',1),pg_temp.fornada('torta',0.3,'j',0.1);
RESET ROLE;
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,total,"paymentStatus") VALUES
  ('roscas2','b','r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',400,400,'APROVADO'),
  ('peso2','j','r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',240,240,'APROVADO');
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type) VALUES
  ('r2','roscas2','rosca',4,100,400,'PRODUCAO'),('t2','peso2','torta',0.2,1200,240,'BOLO');
SET ROLE anon;
DO $nova_ficha$
DECLARE ficha jsonb := current_setting('teste.rosca')::jsonb;
BEGIN
  ficha := jsonb_set(ficha,'{itens,0,quantidade}','0.66')||'{"versao":1,"rendimento":4,"extras":7}';
  ASSERT pg_temp.salvar('FICHA',ficha) @> '{"success":true,"versao":2}';
  ASSERT pg_temp.salvar('FICHA',ficha) @> '{"error":"stale_version"}';
END;
$nova_ficha$;
SELECT pg_temp.fornada('rosca',4,'j',0);
RESET ROLE;
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,total,"paymentStatus")
VALUES ('abaixo-custo','j','r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',60,60,'APROVADO');
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type)
VALUES ('r3','abaixo-custo','rosca',2,30,60,'PRODUCAO');

SET ROLE anon;
DO $resultado$
DECLARE painel jsonb := pg_temp.custos(); ontem date := (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date-1;
BEGIN
  ASSERT painel->'produtos' @> '[{"id":"rosca","ficha":{"versao":2,"rendimento":4,"extras":7,
    "custoLote":164,"custoUnitario":41}}]';
  -- Custos dos lotes de rosca em centavos. 2 × 119 + 2 × 149 + 164 = 700.
  ASSERT jsonb_array_length(painel->'resultados')=10 AND painel->'resultados' @> '[
    {"lojaId":"a","produtoId":"rosca","produzido":16,"custoProducao":700,"receita":0,"lucro":0,"producaoSemFicha":0},
    {"lojaId":"b","produtoId":"rosca","vendido":6,"perdido":2,"receita":599,
     "custoVendido":278,"custoPerda":89,"lucro":232,"vendaSemFicha":0,"perdaSemFicha":0},
    {"lojaId":"j","produtoId":"rosca","vendido":2,"receita":60,"custoVendido":82,"lucro":-22},
    {"lojaId":"a","produtoId":"torta","produzido":1.534,"custoProducao":245},
    {"lojaId":"j","produtoId":"torta","vendido":0.6,"perdido":0.2,"receita":720,"custoVendido":100,"custoPerda":35,"lucro":585}]',
    'Rentabilidade por loja, versão da ficha ou preço do ingrediente incorreto';
  ASSERT jsonb_array_length(painel->'consumo')=3 AND painel->'consumo' @> '[
    {"lojaId":"a","produtoId":"rosca","nome":"Farinha","unidade":"KG","quantidade":3.06,"custo":552},
    {"lojaId":"a","produtoId":"rosca","nome":"Ovos","unidade":"UN","quantidade":2.5,"custo":125},
    {"lojaId":"a","produtoId":"torta","nome":"Farinha","unidade":"KG","quantidade":1.534,"custo":245}]',
    'Consumo deve considerar apenas fornadas, na origem e por ingrediente';
  painel := get_custos_producao('dono','teste',ontem,ontem);
  ASSERT painel @> '{"consumo":[],"produtos":[{"id":"rosca","ficha":{"versao":2,"custoLote":164}}],
    "resultados":[{"lojaId":"j","produtoId":"p","vendaSemFicha":4,"custoVendido":null,"lucro":null}]}';
  painel := get_custos_producao('outro','teste',ontem,ontem+1);
  ASSERT jsonb_array_length(painel->'ingredientes')=1 AND painel @> '{"redeId":"r2","consumo":[],
    "ingredientes":[{"nome":"Farinha","preco":300,"versao":1}],"resultados":[{"lojaId":"c","produtoId":"p2","receita":3000}]}'
    AND painel::text !~ 'Rosca|Torta|Ovos|Centro', 'Exposição de custos de outra rede';
  PERFORM set_config('request.headers','{"x-pdv-estoque":"2"}',true);
  ASSERT pull_cadastros('id-a.segredo')::text !~ 'Farinha|Ovos|custoLote|rendimento', 'Ficha exposta ao caixa';
END;
$resultado$;
RESET ROLE;
DO $$ BEGIN
  ASSERT (SELECT count(*)=7 AND bool_and(autor='dono') FROM custo_versao WHERE rede='r1');
  ASSERT (SELECT count(*)=1 FROM custo_versao WHERE rede='r2');
  ASSERT (SELECT quantity=10 FROM "StoreProduct" WHERE "storeId"='b' AND "productId"='rosca'),
    'Consumo teórico alterou o saldo da loja';
  ASSERT (SELECT bool_and("priceCost"=0) FROM "Product" WHERE id IN ('rosca','p','torta')),
    'Custos do dono foram copiados para o catálogo';
END $$;

-- A primeira venda em UN deve permanecer sem custo entre o fim da ficha KG e a nova ficha.
UPDATE "Product" SET type='NORMAL' WHERE id='rosca';
UPDATE "Product" SET "unitMeasure"='UN' WHERE id='torta';
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,total,"paymentStatus")
VALUES ('sem-ficha','j','r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',500,500,'APROVADO');
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type)
VALUES ('un1','sem-ficha','torta',1,500,500,'BOLO');
SET ROLE anon;
DO $troca$
DECLARE painel jsonb := pg_temp.custos(); nova jsonb;
BEGIN
  ASSERT NOT painel->'produtos' @> '[{"id":"rosca"}]' AND painel->'resultados' @>
    '[{"lojaId":"b","produtoId":"rosca","vendido":6,"lucro":232}]', 'Mudança de categoria apagou a venda';
  ASSERT painel->'produtos' @> '[{"id":"torta","unidade":"UN","versaoFicha":1,"ficha":null}]';
  ASSERT painel->'resultados' @> '[
    {"lojaId":"j","produtoId":"torta","unidade":"KG","vendido":0.6,"receita":720,"custoVendido":100,"lucro":585},
    {"lojaId":"j","produtoId":"torta","unidade":"UN","vendido":1,"receita":500,"vendaSemFicha":1,"lucro":null}]',
    'Misturou unidades ou aplicou a ficha de quilogramas à venda por unidade';
  nova := current_setting('teste.rosca')::jsonb || '{"produtoId":"torta","versao":0}';
  ASSERT pg_temp.salvar('FICHA',nova) @> '{"error":"stale_version"}';
  ASSERT pg_temp.salvar('FICHA',nova||'{"versao":1}') @> '{"success":true,"id":"torta","versao":2}';
  PERFORM pg_temp.fornada('torta',3,'b',0);
END;
$troca$;
RESET ROLE;
INSERT INTO "Sale" (id,"storeId","tenantId","saleDate",subtotal,total,"paymentStatus")
VALUES ('com-ficha','b','r1',clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',500,500,'APROVADO');
INSERT INTO "SaleItem" (id,"saleId","productId",quantity,"priceUnit",subtotal,type)
VALUES ('un2','com-ficha','torta',1,500,500,'BOLO');
SET ROLE anon;
DO $reabertura$
DECLARE painel jsonb := pg_temp.custos();
BEGIN
  ASSERT painel->'produtos' @> '[{"id":"torta","unidade":"UN","versaoFicha":2,"ficha":{"versao":2,"custoLote":149}}]';
  ASSERT painel->'resultados' @> '[
    {"lojaId":"a","produtoId":"torta","unidade":"KG","produzido":1.534,"custoProducao":245},
    {"lojaId":"a","produtoId":"torta","unidade":"UN","produzido":3,"custoProducao":149},
    {"lojaId":"j","produtoId":"torta","unidade":"KG","vendido":0.6,"lucro":585},
    {"lojaId":"j","produtoId":"torta","unidade":"UN","vendaSemFicha":1,"custoVendido":null,"lucro":null},
    {"lojaId":"b","produtoId":"torta","unidade":"UN","vendido":1,"custoVendido":50,"lucro":450}]',
    'A segunda ficha precisa valer somente após a gravação, mantendo a lacuna anterior';
END;
$reabertura$;
RESET ROLE;
