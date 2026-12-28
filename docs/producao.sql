-- 1.1.22. Aplicar após reposicao-caixas.sql. A única origem é configurada na rede.
-- Todos os lançamentos são online. Não requer ação da equipe da loja de destino.
CREATE TABLE IF NOT EXISTS public.producao_config (
  rede text PRIMARY KEY REFERENCES public."Tenant"(id),
  origem text NOT NULL REFERENCES public."Store"(id),
  mestre text REFERENCES public."User"(id)
);
CREATE TABLE IF NOT EXISTS public.producao_permissao (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  rede text NOT NULL REFERENCES public.producao_config(rede),
  autor text NOT NULL, usuario text NOT NULL, anterior text,
  acao text NOT NULL CHECK (acao IN ('CRIAR','MESTRE','REMOVER')),
  criado_em timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE INDEX IF NOT EXISTS producao_permissao_usuario ON public.producao_permissao(rede, usuario, acao);

CREATE TABLE IF NOT EXISTS public.producao_operacao (
  rede text NOT NULL REFERENCES public.producao_config(rede),
  operacao uuid NOT NULL,
  origem text NOT NULL, autor text NOT NULL, autor_nome text NOT NULL,
  produto text NOT NULL, produto_nome text NOT NULL, unidade text NOT NULL,
  acao text NOT NULL CHECK (acao IN ('FORNADA','EXPEDICAO')),
  pedido jsonb NOT NULL, itens jsonb NOT NULL, saldo double precision NOT NULL,
  criado_em timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (rede,operacao)
);
CREATE INDEX IF NOT EXISTS producao_operacao_data ON public.producao_operacao(rede,criado_em);
ALTER TABLE public.producao_config ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.producao_permissao ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.producao_operacao ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.producao_config, public.producao_permissao, public.producao_operacao
  FROM PUBLIC, anon, authenticated;

ALTER TABLE public."OwnerStockAdjustment"
  ADD COLUMN IF NOT EXISTS "quantityRemoved" double precision,
  ADD COLUMN IF NOT EXISTS "productionOperation" uuid;
CREATE INDEX IF NOT EXISTS ajuste_producao_loja ON public."OwnerStockAdjustment" ("storeId","productId")
  WHERE "productionOperation" IS NOT NULL;

-- Nunca trocar a origem ou o mestre por reaplicação ou mudança do nome das lojas.
INSERT INTO public.producao_config (rede,origem)
SELECT "tenantId", min(id) FILTER (WHERE name='Padaria Produção')
FROM public."Store" WHERE active GROUP BY "tenantId"
HAVING count(*) FILTER (WHERE name='Padaria Produção')=1
   AND bool_or(name='Padaria Centro') AND bool_or(name='Padaria Japão')
ON CONFLICT (rede) DO NOTHING;

-- Função interna. As gravações tomam a mesma trava antes de verificar o mestre,
-- inclusive se houver uma revogação ou a repetição de um envio em andamento.
CREATE OR REPLACE FUNCTION public.producao_acesso(p_email text, p_password text, escrita boolean)
RETURNS jsonb LANGUAGE plpgsql SET search_path = '' AS $$
DECLARE
  pessoa record; conf public.producao_config%ROWTYPE; nome_origem text; perfil text;
BEGIN
  SELECT u.id,u.name,u.role,u."tenantId",u."storeId" INTO pessoa
    FROM public."User" u JOIN public."Tenant" t ON t.id=u."tenantId" AND t.active
   WHERE u.email=btrim(p_email) AND u.active AND length(p_password)>0
     AND CASE WHEN left(u.password,4) IN ('$2a$','$2b$','$2y$')
       THEN u.password=extensions.crypt(p_password,u.password) ELSE u.password=p_password END;
  IF NOT FOUND THEN RETURN '{"error":"invalid_credentials"}'; END IF;
  IF escrita THEN
    SELECT * INTO conf FROM public.producao_config WHERE rede=pessoa."tenantId" FOR UPDATE;
  ELSE
    SELECT * INTO conf FROM public.producao_config WHERE rede=pessoa."tenantId";
  END IF;
  IF pessoa.role='DONO' THEN
    perfil := 'DONO';
  ELSIF pessoa.role='ATENDENTE' AND pessoa.id=conf.mestre
    AND EXISTS (SELECT FROM public."Store" WHERE id=pessoa."storeId" AND "tenantId"=conf.rede AND active)
    AND EXISTS (SELECT FROM public.producao_permissao WHERE rede=conf.rede AND usuario=pessoa.id AND acao='CRIAR') THEN
    perfil := 'MESTRE';
  ELSE RETURN '{"error":"forbidden"}'; END IF;
  SELECT name INTO nome_origem FROM public."Store" WHERE id=conf.origem AND "tenantId"=conf.rede AND active;
  IF NOT FOUND THEN RETURN '{"error":"origin_not_found"}'; END IF;
  RETURN jsonb_build_object('perfil',perfil,'usuarioId',pessoa.id,'usuarioNome',pessoa.name,
    'redeId',conf.rede,'origem',jsonb_build_object('id',conf.origem,'nome',nome_origem));
END;
$$;
REVOKE ALL ON FUNCTION public.producao_acesso(text,text,boolean) FROM PUBLIC, anon, authenticated;

CREATE OR REPLACE FUNCTION public.get_producao(p_email text,p_password text,p_dia date DEFAULT NULL)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  contexto jsonb := public.producao_acesso(p_email,p_password,false);
  rede_id text := contexto->>'redeId'; fonte text := contexto#>>'{origem,id}';
  dia date := coalesce(p_dia,(now() AT TIME ZONE 'America/Sao_Paulo')::date);
BEGIN
  IF contexto ? 'error' THEN RETURN contexto; END IF;
  IF NOT isfinite(dia) THEN RETURN '{"error":"invalid_payload"}'; END IF;
  RETURN contexto || jsonb_build_object('dia',dia,
    'lojas',coalesce((
      SELECT jsonb_agg(jsonb_build_object('id',s.id,'nome',s.name) ORDER BY s.name,s.id)
      FROM public."Store" s WHERE s."tenantId"=rede_id AND s.active AND s.id<>fonte
    ),'[]'),
    'produtos',coalesce((
      SELECT jsonb_agg(jsonb_build_object('id',p.id,'nome',p.name,'unidade',p."unitMeasure",
        'saldo',coalesce(sp.quantity,0)) ORDER BY p.name,p.id)
      FROM public."Product" p LEFT JOIN public."StoreProduct" sp ON sp."productId"=p.id AND sp."storeId"=fonte
      WHERE p."tenantId"=rede_id AND p.active AND p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO')
    ),'[]'),
    'registros',coalesce((
      SELECT jsonb_agg(jsonb_build_object('id',o.operacao::text||'-'||i.pos,'acao',o.acao,
        'produtoId',o.produto,'produto',o.produto_nome,'unidade',o.unidade,'quantidade',i.item->'quantidade',
        'destinoId',i.item->>'lojaId','destino',i.item->>'destino','autor',o.autor_nome,'criadoEm',o.criado_em)
        ORDER BY o.criado_em DESC,o.operacao,i.pos)
      FROM public.producao_operacao o CROSS JOIN LATERAL jsonb_array_elements(o.itens) WITH ORDINALITY i(item,pos)
      WHERE o.rede=rede_id AND o.criado_em >= (dia::timestamp AT TIME ZONE 'America/Sao_Paulo')
        AND o.criado_em < ((dia+1)::timestamp AT TIME ZONE 'America/Sao_Paulo')
    ),'[]'),
    'funcionarios',CASE WHEN contexto->>'perfil'='DONO' THEN coalesce((
      SELECT jsonb_agg(jsonb_build_object('id',u.id,'nome',u.name,'email',u.email,'loja',s.name,
        'individual',EXISTS (SELECT FROM public.producao_permissao WHERE rede=rede_id AND usuario=u.id AND acao='CRIAR'),
        'mestre',coalesce(u.id=c.mestre,false)) ORDER BY u.name,u.id)
      FROM public."User" u JOIN public."Store" s ON s.id=u."storeId" AND s."tenantId"=u."tenantId" AND s.active
      JOIN public.producao_config c ON c.rede=u."tenantId"
      WHERE u."tenantId"=rede_id AND u.active AND u.role='ATENDENTE'
    ),'[]') ELSE '[]'::jsonb END);
END;
$$;

CREATE OR REPLACE FUNCTION public.gerir_equipe_producao(p_email text,p_password text,p_acao text,p_dados jsonb)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,true);
  rede_id text := acesso->>'redeId'; alvo text := p_dados->>'usuarioId'; atual text;
  nome text := btrim(p_dados->>'nome'); email_novo text := lower(btrim(p_dados->>'email'));
  senha text := p_dados->>'senha'; loja text := p_dados->>'lojaId';
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF jsonb_typeof(p_dados) IS DISTINCT FROM 'object' THEN RETURN '{"error":"invalid_payload"}'; END IF;
  SELECT mestre INTO atual FROM public.producao_config WHERE rede=rede_id;
  IF p_acao='CRIAR' THEN
    IF jsonb_typeof(p_dados->'nome') IS DISTINCT FROM 'string' OR length(nome) NOT BETWEEN 2 AND 100
      OR jsonb_typeof(p_dados->'email') IS DISTINCT FROM 'string' OR length(email_novo)>254
      OR email_novo !~ '^[^[:space:]@]+@[^[:space:]@]+[.][^[:space:]@]+$' THEN
      RETURN '{"error":"invalid_payload"}';
    END IF;
    IF jsonb_typeof(p_dados->'senha') IS DISTINCT FROM 'string' OR length(btrim(senha))<10 OR octet_length(senha)>72 THEN
      RETURN '{"error":"invalid_password"}';
    END IF;
    IF NOT EXISTS (SELECT FROM public."Store" WHERE id=loja AND "tenantId"=rede_id AND active) THEN
      RETURN '{"error":"store_not_found"}';
    END IF;
    IF EXISTS (SELECT FROM public."User" WHERE lower(email)=email_novo) THEN RETURN '{"error":"email_unavailable"}'; END IF;
    alvo := gen_random_uuid()::text;
    INSERT INTO public."User"(id,name,email,password,role,active,"tenantId","storeId","createdAt","updatedAt")
    VALUES (alvo,nome,email_novo,extensions.crypt(senha,extensions.gen_salt('bf',10)),
      'ATENDENTE',true,rede_id,loja,now(),now());
  ELSIF p_acao='MESTRE' THEN
    IF p_dados ? 'mestreAnteriorId' AND (p_dados->>'mestreAnteriorId') IS DISTINCT FROM atual THEN
      RETURN '{"error":"master_changed"}';
    END IF;
    IF NOT EXISTS (SELECT FROM public."User" u JOIN public."Store" s
        ON s.id=u."storeId" AND s.active AND s."tenantId"=u."tenantId"
      JOIN public.producao_permissao a ON a.rede=u."tenantId" AND a.usuario=u.id AND a.acao='CRIAR'
      WHERE u.id=alvo AND u.active AND u."tenantId"=rede_id AND u.role='ATENDENTE') THEN
      RETURN '{"error":"user_not_found"}';
    END IF;
    UPDATE public.producao_config SET mestre=alvo WHERE rede=rede_id;
  ELSIF p_acao='REMOVER' THEN
    IF atual IS NULL OR atual IS DISTINCT FROM alvo THEN RETURN '{"error":"master_changed"}'; END IF;
    UPDATE public.producao_config SET mestre=NULL WHERE rede=rede_id;
  ELSE RETURN '{"error":"invalid_payload"}'; END IF;
  INSERT INTO public.producao_permissao(rede,autor,usuario,anterior,acao)
  VALUES(rede_id,acesso->>'usuarioId',alvo,atual,p_acao);
  RETURN jsonb_build_object('success',true,'usuarioId',alvo);
EXCEPTION WHEN unique_violation THEN RETURN '{"error":"email_unavailable"}';
END;
$$;

CREATE OR REPLACE FUNCTION public.registrar_producao(
  p_email text,p_password text,p_operacao text,p_produto_id text,p_acao text,p_itens jsonb
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,true);
  rede_id text := acesso->>'redeId'; autor_id text := acesso->>'usuarioId';
  fonte text := acesso#>>'{origem,id}'; chave uuid; anterior public.producao_operacao%ROWTYPE;
  produto_nome text; unidade text; item jsonb; loja text; destino text; lote jsonb := '[]';
  qtd numeric; total numeric := 0; delta numeric; saldo float8; final_origem float8;
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF p_operacao IS NULL OR p_operacao !~* '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$'
    OR p_acao IS NULL OR p_acao NOT IN ('FORNADA','EXPEDICAO')
    OR jsonb_typeof(p_itens) IS DISTINCT FROM 'array' THEN RETURN '{"error":"invalid_payload"}'; END IF;
  chave := p_operacao::uuid;
  SELECT * INTO anterior FROM public.producao_operacao WHERE rede=rede_id AND operacao=chave;
  IF FOUND THEN
    IF anterior.autor<>autor_id OR anterior.produto IS DISTINCT FROM p_produto_id
      OR anterior.acao<>p_acao OR anterior.pedido<>p_itens THEN RETURN '{"error":"operation_conflict"}'; END IF;
    RETURN jsonb_build_object('success',true,'operacao',p_operacao,'saldo',anterior.saldo,'repetida',true);
  END IF;
  IF jsonb_array_length(p_itens)=0 OR (p_acao='FORNADA' AND jsonb_array_length(p_itens)<>1)
    OR EXISTS (SELECT FROM jsonb_array_elements(p_itens) x GROUP BY x->>'lojaId' HAVING count(*)>1) THEN
    RETURN '{"error":"invalid_payload"}';
  END IF;
  SELECT p.name,p."unitMeasure" INTO produto_nome,unidade FROM public."Product" p
   WHERE p.id=p_produto_id AND p."tenantId"=rede_id AND p.active
     AND p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO') FOR SHARE;
  IF NOT FOUND THEN RETURN '{"error":"product_not_found"}'; END IF;

  -- Sem escrita antes de validar todos os destinos. Os nomes ficam preservados para o histórico.
  FOR item IN SELECT value FROM jsonb_array_elements(p_itens) ORDER BY value->>'lojaId' LOOP
    IF jsonb_typeof(item->'quantidade') IS DISTINCT FROM 'number' THEN RETURN '{"error":"invalid_payload"}'; END IF;
    qtd := (item->>'quantidade')::numeric;
    IF qtd<=0 OR qtd>1000000 OR qtd<>round(qtd,CASE WHEN unidade='KG' THEN 3 ELSE 0 END) THEN
      RETURN '{"error":"invalid_payload"}';
    END IF;
    loja := item->>'lojaId';
    IF p_acao='EXPEDICAO' THEN
      SELECT s.name INTO destino FROM public."Store" s
       WHERE s.id=loja AND s.id<>fonte AND s."tenantId"=rede_id AND s.active FOR SHARE;
      IF NOT FOUND THEN RETURN '{"error":"store_not_found"}'; END IF;
    ELSIF item ? 'lojaId' THEN RETURN '{"error":"invalid_payload"}'; END IF;
    lote := lote || jsonb_build_array(jsonb_build_object('quantidade',qtd,'lojaId',loja,'destino',destino));
    total := total+qtd;
  END LOOP;
  IF p_acao='EXPEDICAO' THEN
    SELECT sp.quantity INTO saldo FROM public."StoreProduct" sp
      WHERE sp."storeId"=fonte AND sp."productId"=p_produto_id FOR UPDATE;
    IF saldo IS NULL OR saldo::numeric<total THEN RETURN '{"error":"insufficient_stock"}'; END IF;
  END IF;

  -- Uma única baixa consolidada na origem e um crédito em cada destino, na mesma transação.
  FOR loja,delta IN
    SELECT fonte, CASE WHEN p_acao='FORNADA' THEN total ELSE -total END
    UNION ALL
    SELECT x->>'lojaId',(x->>'quantidade')::numeric FROM jsonb_array_elements(lote) x WHERE p_acao='EXPEDICAO'
  LOOP
    INSERT INTO public."StoreProduct" AS sp (id,"productId","storeId",quantity,"minStock","updatedAt")
    VALUES (gen_random_uuid()::text,p_produto_id,loja,delta,0,clock_timestamp())
    ON CONFLICT ("storeId","productId") DO UPDATE
      SET quantity=(sp.quantity::numeric+delta)::float8,"updatedAt"=clock_timestamp()
    RETURNING quantity INTO saldo;
    IF loja=fonte THEN final_origem := saldo; END IF;
    INSERT INTO public."StockMovement" (id,"productId","storeId","userId","tenantId",type,quantity,reason,
      "createdAt","isSynced","balanceBefore","balanceAfter")
    VALUES (gen_random_uuid()::text,p_produto_id,loja,autor_id,rede_id,
      CASE WHEN delta>0 THEN 'ENTRADA' ELSE 'SAIDA' END,abs(delta),p_acao,
      clock_timestamp() AT TIME ZONE 'America/Sao_Paulo',true,saldo::numeric-delta,saldo);
    INSERT INTO public."OwnerStockAdjustment"(id,"tenantId","storeId","productId",quantity,"minStock","createdBy",
      "createdAt","quantityAdded","quantityRemoved","productionOperation")
    VALUES (gen_random_uuid()::text,rede_id,loja,p_produto_id,saldo,NULL,autor_id,clock_timestamp(),
      CASE WHEN delta>0 THEN delta END,CASE WHEN delta<0 THEN -delta END,chave);
  END LOOP;

  INSERT INTO public.producao_operacao(rede,operacao,origem,autor,autor_nome,produto,produto_nome,unidade,acao,pedido,itens,saldo)
  VALUES(rede_id,chave,fonte,autor_id,acesso->>'usuarioNome',p_produto_id,produto_nome,unidade,p_acao,p_itens,lote,final_origem);
  RETURN jsonb_build_object('success',true,'operacao',p_operacao,'saldo',final_origem,'repetida',false);
END;
$$;

CREATE OR REPLACE FUNCTION public.pull_cadastros(p_token TEXT)
RETURNS JSONB
LANGUAGE plpgsql
STABLE
SECURITY DEFINER
SET search_path = pg_catalog, public, pg_temp
AS $$
DECLARE
  v_store  TEXT;
  v_tenant TEXT;
  v_nome   TEXT;
BEGIN
  v_store := public.loja_do_token(p_token);
  IF v_store IS NULL THEN
    RETURN jsonb_build_object('error', 'invalid_token');
  END IF;

  SELECT "tenantId", name INTO v_tenant, v_nome
    FROM public."Store"
   WHERE id = v_store AND active = true;

  IF v_tenant IS NULL THEN
    RETURN jsonb_build_object('error', 'invalid_store');
  END IF;

  -- Compatibilidade de protocolo, sem efeito na autenticação pelo token.
  -- Um cliente antigo leria uma saída como contagem e perderia baixas offline.
  IF (nullif(current_setting('request.headers',true),'')::jsonb->>'x-pdv-estoque') IS DISTINCT FROM '2'
    AND EXISTS (SELECT FROM public."OwnerStockAdjustment" a
      WHERE a."storeId"=v_store AND a."productionOperation" IS NOT NULL) THEN
    RETURN '{"error":"update_required"}';
  END IF;

  RETURN jsonb_build_object(
    'storeId',  v_store,
    'storeName', v_nome,
    'tenantId', v_tenant,
    'categories', coalesce((
      SELECT jsonb_agg(to_jsonb(c)) FROM public."Category" c WHERE c."tenantId" = v_tenant
    ), '[]'::jsonb),
    'products', coalesce((
      SELECT jsonb_agg(to_jsonb(p)) FROM public."Product" p WHERE p."tenantId" = v_tenant
    ), '[]'::jsonb),
    'storeProducts', coalesce((
      SELECT jsonb_agg(to_jsonb(sp)) FROM public."StoreProduct" sp WHERE sp."storeId" = v_store
    ), '[]'::jsonb),
    'breadConfigs', coalesce((
      SELECT jsonb_agg(to_jsonb(b)) FROM public."BreadConfig" b
       WHERE b."storeId" = v_store AND b.active = true
    ), '[]'::jsonb),
    'ownerAdjustments', coalesce((
      SELECT jsonb_agg(to_jsonb(o) ORDER BY o."createdAt", o.id) FROM public."OwnerStockAdjustment" o
       WHERE o."storeId" = v_store
    ), '[]'::jsonb)
  );
END;
$$;

-- O caixa ainda envia saldos absolutos. A partir de 1.1.22 envia também o saldo que leu.
-- Uma alteração concorrente desfaz TODO o lote. Pelo protocolo legado, nunca sobrescrever
-- um produto movimentado pelo novo módulo (o terminal precisa ser atualizado).
CREATE OR REPLACE FUNCTION public.push_estoque(p_payload jsonb,p_token text)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  loja text := public.loja_do_token(p_token); rede text; dados jsonb := p_payload->'stock';
  item jsonb; produto text; qtd float8; esperado float8; gravados int := 0;
BEGIN
  SELECT "tenantId" INTO rede FROM public."Store" WHERE id=loja AND active;
  IF NOT FOUND THEN RETURN '{"error":"invalid_token","stock":0}'; END IF;
  IF jsonb_typeof(dados) IS DISTINCT FROM 'array' THEN RETURN '{"error":"invalid_payload","stock":0}'; END IF;
  IF EXISTS (SELECT FROM jsonb_array_elements(dados) x GROUP BY x->>'productId' HAVING count(*)>1)
    OR EXISTS (SELECT FROM jsonb_array_elements(dados) x
      WHERE jsonb_typeof(x->'quantity') IS DISTINCT FROM 'number'
         OR jsonb_typeof(x->'expectedQuantity') NOT IN ('number','null')
         OR NOT EXISTS (SELECT FROM public."Product" p WHERE p.id=x->>'productId' AND p."tenantId"=rede)) THEN
    RETURN '{"error":"invalid_payload","stock":0}';
  END IF;
  FOR item IN SELECT value FROM jsonb_array_elements(dados) ORDER BY value->>'productId' LOOP
    produto := item->>'productId'; qtd := (item->>'quantity')::float8;
    esperado := (item->>'expectedQuantity')::float8;
    IF qtd<0 THEN RAISE SQLSTATE '22003'; END IF;
    IF NOT (item ? 'expectedQuantity') THEN
      INSERT INTO public."StoreProduct" (id,"storeId","productId",quantity,"minStock","updatedAt")
        VALUES (gen_random_uuid()::text,loja,produto,qtd,0,clock_timestamp())
      ON CONFLICT ("storeId","productId") DO UPDATE SET quantity=excluded.quantity,"updatedAt"=clock_timestamp();
      -- Verificar depois de obter a trava também cobre uma expedição que acabou de ser confirmada.
      IF EXISTS (SELECT FROM public."OwnerStockAdjustment" a WHERE a."storeId"=loja
        AND a."productId"=produto AND a."productionOperation" IS NOT NULL) THEN
        RAISE SQLSTATE 'P0022';
      END IF;
    ELSIF esperado IS NULL THEN
      INSERT INTO public."StoreProduct" (id,"storeId","productId",quantity,"minStock","updatedAt")
        VALUES (gen_random_uuid()::text,loja,produto,qtd,0,clock_timestamp())
      ON CONFLICT ("storeId","productId") DO NOTHING;
      IF NOT FOUND THEN RAISE SQLSTATE 'P0022'; END IF;
    ELSE
      UPDATE public."StoreProduct" SET quantity=qtd,"updatedAt"=clock_timestamp()
        WHERE "storeId"=loja AND "productId"=produto AND quantity::numeric=esperado::numeric;
      IF NOT FOUND THEN RAISE SQLSTATE 'P0022'; END IF;
    END IF;
    gravados := gravados+1;
  END LOOP;
  RETURN jsonb_build_object('stock',gravados);
EXCEPTION
  WHEN SQLSTATE 'P0022' THEN RETURN '{"error":"stock_conflict","stock":0}';
  WHEN numeric_value_out_of_range THEN RETURN '{"error":"invalid_payload","stock":0}';
END;
$$;

REVOKE ALL ON FUNCTION public.get_producao(text,text,date),
  public.pull_cadastros(text),
  public.gerir_equipe_producao(text,text,text,jsonb),
  public.registrar_producao(text,text,text,text,text,jsonb),
  public.push_estoque(jsonb,text) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.get_producao(text,text,date),
  public.pull_cadastros(text),
  public.gerir_equipe_producao(text,text,text,jsonb),
  public.registrar_producao(text,text,text,text,text,jsonb),
  public.push_estoque(jsonb,text) TO anon;
NOTIFY pgrst,'reload schema';
