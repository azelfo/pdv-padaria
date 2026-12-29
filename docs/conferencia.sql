-- 1.1.23. Executar após producao.sql. Estas tabelas são privadas do painel do dono.
-- Um ponto de partida por produto e loja, sem alterar os saldos de venda.
CREATE TABLE IF NOT EXISTS public.conferencia_base (
  rede text NOT NULL REFERENCES public.producao_config(rede),
  loja text NOT NULL, produto text NOT NULL, quantidade numeric NOT NULL,
  criado_em timestamptz NOT NULL, PRIMARY KEY (rede,loja,produto)
);
CREATE TABLE IF NOT EXISTS public.conferencia_registro (
  rede text NOT NULL REFERENCES public.producao_config(rede),
  operacao uuid NOT NULL, loja text NOT NULL, produto text NOT NULL, unidade text NOT NULL,
  acao text NOT NULL CHECK (acao IN ('PERDA','SOBRA')),
  quantidade numeric NOT NULL CHECK (quantidade BETWEEN 0 AND 1000000 AND (acao='SOBRA' OR quantidade>0)),
  motivo text NOT NULL, autor text NOT NULL, autor_nome text NOT NULL,
  criado_em timestamptz NOT NULL, PRIMARY KEY (rede,operacao)
);
CREATE INDEX IF NOT EXISTS conferencia_registro_data ON public.conferencia_registro (rede,criado_em);
CREATE INDEX IF NOT EXISTS conferencia_ultima_contagem
  ON public.conferencia_registro (rede,loja,produto,criado_em DESC) WHERE acao='SOBRA';
ALTER TABLE public.conferencia_base ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.conferencia_registro ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.conferencia_base,public.conferencia_registro FROM PUBLIC,anon,authenticated;
ALTER TABLE public."OwnerStockAdjustment" ADD COLUMN IF NOT EXISTS "isWaste" boolean;

-- Os estoques anteriores podem conter acertos que não eram registrados como movimentos.
-- Só saldos existentes são usados. Reaplicar não troca a base por uma foto mais recente.
WITH corte AS (SELECT clock_timestamp() AS instante)
INSERT INTO public.conferencia_base(rede,loja,produto,quantidade,criado_em)
SELECT c.rede,s.id,p.id,sp.quantity::numeric,corte.instante
FROM public.producao_config c JOIN public."Store" s ON s."tenantId"=c.rede AND s.active
JOIN public."StoreProduct" sp ON sp."storeId"=s.id
JOIN public."Product" p ON p.id=sp."productId" AND p."tenantId"=c.rede AND p.active
CROSS JOIN corte
WHERE p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO')
  AND NOT EXISTS (SELECT FROM public.conferencia_base b WHERE b.rede=c.rede)
ON CONFLICT DO NOTHING;

-- Mesma consulta na leitura e na validação do lançamento. Horário local para Sale e
-- StockMovement do PDV, timestamptz para as operações do servidor.
CREATE OR REPLACE FUNCTION public.conferencia_linhas(
  p_rede text,p_dia date,p_loja text DEFAULT NULL,p_produto text DEFAULT NULL
)
RETURNS SETOF jsonb LANGUAGE sql STABLE SET search_path = '' AS $$
WITH limites AS (
  SELECT p_dia::timestamp AT TIME ZONE 'America/Sao_Paulo' AS inicio,
         (p_dia+1)::timestamp AT TIME ZONE 'America/Sao_Paulo' AS fim
), historico AS (
  -- Uma troca posterior de categoria ou unidade não deve esconder o fechamento.
  SELECT DISTINCT ON (produto) produto,unidade FROM (
    SELECT c.produto,c.unidade,c.criado_em FROM public.conferencia_registro c,limites l
    WHERE c.rede=p_rede AND c.criado_em>=l.inicio AND c.criado_em<l.fim
    UNION ALL
    SELECT o.produto,o.unidade,o.criado_em FROM public.producao_operacao o,limites l
    WHERE o.rede=p_rede AND o.criado_em>=l.inicio AND o.criado_em<l.fim
  ) r ORDER BY produto,criado_em DESC
), pares AS (
  SELECT s.id loja,p.id produto,p.name nome,coalesce(h.unidade,p."unitMeasure") unidade,
    p.active AND p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO')
      AND (h.unidade IS NULL OR h.unidade=p."unitMeasure") ativo,
    CASE WHEN p_dia=(now() AT TIME ZONE 'America/Sao_Paulo')::date THEN sp.quantity::numeric END saldo
  FROM public."Store" s JOIN public."Product" p ON p."tenantId"=s."tenantId"
  LEFT JOIN public."StoreProduct" sp ON sp."storeId"=s.id AND sp."productId"=p.id
  LEFT JOIN historico h ON h.produto=p.id
  WHERE s.active AND s."tenantId"=p_rede
    AND (h.produto IS NOT NULL OR p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO'))
    AND (p_loja IS NULL OR s.id=p_loja) AND (p_produto IS NULL OR p.id=p_produto)
), ajustes AS (
  SELECT a."storeId" loja,a."productId" produto,a."createdAt" em,a.quantity::numeric saldo,
    a."quantityAdded"::numeric entrada,a."quantityRemoved"::numeric saida,
    a."isWaste" perda,o.acao,a.id
  FROM public."OwnerStockAdjustment" a
  JOIN pares p ON p.loja=a."storeId" AND p.produto=a."productId"
  LEFT JOIN public.producao_operacao o ON o.rede=p_rede AND o.operacao=a."productionOperation"
  CROSS JOIN limites l WHERE a."tenantId"=p_rede AND a."createdAt"<l.fim
), vendas_legadas AS (
  -- Antes da implantação nem toda reposição passava pelo painel. O próprio PDV
  -- registrava quanto tinha antes e depois da venda. Use apenas pares verificáveis
  -- de venda e movimento, exclusivamente nos dias anteriores à base de implantação.
  SELECT b.loja,b.produto,v."saleDate" em,m."balanceBefore"::numeric antes,
    lag(m."balanceAfter"::numeric) OVER (
      PARTITION BY b.loja,b.produto,v."saleDate"::date ORDER BY v."saleDate",m.id
    ) anterior
  FROM public.conferencia_base b JOIN pares p USING(loja,produto)
  JOIN public."Sale" v ON v."storeId"=b.loja AND v."tenantId"=b.rede
  JOIN public."StockMovement" m ON m."saleId"=v.id AND m."productId"=b.produto
    AND m."storeId"=b.loja AND m."tenantId"=b.rede
  CROSS JOIN limites l
  WHERE b.rede=p_rede AND l.fim<=b.criado_em AND v."saleDate"<(p_dia+1)::timestamp
    AND v."paymentStatus"='APROVADO' AND m.type='SAIDA' AND m.reason='VENDA'
    AND m.quantity>0 AND m."balanceAfter">=0
    AND m."balanceBefore"::numeric-m.quantity::numeric=m."balanceAfter"::numeric
    AND m.quantity::numeric=(SELECT sum(i.quantity::numeric) FROM public."SaleItem" i
                            WHERE i."saleId"=v.id AND i."productId"=b.produto)
), bases AS (
  -- A última contagem física de um dia anterior inicia o próximo período.
  -- A de hoje é sempre a medida a confrontar, mesmo após uma recontagem.
  SELECT DISTINCT ON (loja,produto) loja,produto,em,quantidade FROM (
    SELECT b.loja,b.produto,b.criado_em em,b.quantidade FROM public.conferencia_base b,limites l
    WHERE b.rede=p_rede AND b.criado_em<l.fim
    UNION ALL
    SELECT c.loja,c.produto,c.criado_em,c.quantidade FROM public.conferencia_registro c,limites l
    WHERE c.rede=p_rede AND c.acao='SOBRA' AND c.criado_em<l.inicio
    UNION ALL
    SELECT a.loja,a.produto,a.em,a.saldo FROM ajustes a WHERE a.entrada IS NULL AND a.saida IS NULL
    UNION ALL
    -- Primeira venda do dia ou início de uma nova sequência após um acerto não
    -- documentado. A base imediatamente anterior inclui a própria venda uma vez.
    SELECT v.loja,v.produto,(v.em AT TIME ZONE 'America/Sao_Paulo')-interval '1 microsecond',v.antes
    FROM vendas_legadas v WHERE v.anterior IS DISTINCT FROM v.antes
  ) b ORDER BY loja,produto,em DESC
), primeira AS (
  -- Produto novo, sem foto de implantação. O primeiro lançamento traz o total já atualizado.
  SELECT DISTINCT ON (loja,produto) loja,produto,em,saldo FROM ajustes ORDER BY loja,produto,em,id
), inicio_produto AS (
  SELECT p.*,coalesce(b.em,f.em) data_base,coalesce(b.quantidade,f.saldo) base,
    c.criado_em contagem,c.quantidade sobra
  FROM pares p CROSS JOIN limites l
  LEFT JOIN bases b USING(loja,produto)
  LEFT JOIN primeira f USING(loja,produto)
  LEFT JOIN LATERAL (
    SELECT r.criado_em,r.quantidade FROM public.conferencia_registro r
    WHERE r.rede=p_rede AND r.loja=p.loja AND r.produto=p.produto AND r.acao='SOBRA'
      AND r.criado_em>=l.inicio AND r.criado_em<l.fim
    ORDER BY r.criado_em DESC,r.operacao DESC LIMIT 1
  ) c ON true
), eventos AS (
  -- Cada entrada ou saída do servidor aparece uma vez no canal de ajustes do caixa.
  -- Não somar novamente StockMovement das vendas, das perdas ou das expedições.
  SELECT loja,produto,em,
    CASE WHEN perda THEN 'PERDA'
         WHEN acao='FORNADA' THEN 'FORNADA'
         WHEN acao='EXPEDICAO' AND saida IS NOT NULL THEN 'EXPEDIDO'
         WHEN acao='EXPEDICAO' THEN 'ENVIADO'
         ELSE 'OUTROS' END tipo,
    coalesce(entrada,0)-coalesce(saida,0) delta
  FROM ajustes WHERE entrada IS NOT NULL OR saida IS NOT NULL
  UNION ALL
  SELECT s."storeId",i."productId",s."saleDate" AT TIME ZONE 'America/Sao_Paulo','VENDA',-i.quantity::numeric
  FROM public."Sale" s JOIN public."SaleItem" i ON i."saleId"=s.id
  JOIN inicio_produto p ON p.loja=s."storeId" AND p.produto=i."productId"
  WHERE s."tenantId"=p_rede AND s."paymentStatus"='APROVADO'
    AND s."saleDate">=least(p_dia::timestamp,p.data_base AT TIME ZONE 'America/Sao_Paulo')
    AND s."saleDate"<(p_dia+1)::timestamp
  UNION ALL
  -- O PDV também permite somar ou retirar produtos localmente.
  SELECT m."storeId",m."productId",m."createdAt" AT TIME ZONE 'America/Sao_Paulo','OUTROS',
    CASE WHEN m.type='ENTRADA' THEN m.quantity::numeric ELSE -m.quantity::numeric END
  FROM public."StockMovement" m JOIN inicio_produto p ON p.loja=m."storeId" AND p.produto=m."productId"
  WHERE m."tenantId"=p_rede AND m.reason='AJUSTE_MANUAL' AND m.type IN ('ENTRADA','SAIDA')
    AND m."createdAt">=least(p_dia::timestamp,p.data_base AT TIME ZONE 'America/Sao_Paulo')
    AND m."createdAt"<(p_dia+1)::timestamp
), totais AS (
  SELECT p.loja,p.produto,
    coalesce(sum(e.delta) FILTER (WHERE e.em>p.data_base AND e.em<l.inicio),0) transporte,
    coalesce(sum(e.delta) FILTER (WHERE e.em>p.data_base),0) variacao,
    coalesce(sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='ENVIADO'),0) enviado,
    coalesce(sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='FORNADA'),0) produzido,
    coalesce(sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='OUTROS'),0) reposicao,
    coalesce(-sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='VENDA'),0) vendido,
    coalesce(-sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='EXPEDIDO'),0) expedido,
    coalesce(-sum(e.delta) FILTER (WHERE e.em>=l.inicio AND e.tipo='PERDA'),0) desperdicio,
    max(e.em) ultima
  FROM inicio_produto p CROSS JOIN limites l LEFT JOIN eventos e USING(loja,produto)
  GROUP BY p.loja,p.produto
), calculo AS (
  SELECT p.*,t.enviado,t.produzido,t.reposicao,t.vendido,t.expedido,t.desperdicio,
    p.base+t.transporte inicial,p.base+t.variacao esperado,
    CASE WHEN p.data_base>=l.inicio THEN p.data_base END base_dia,
    greatest(t.ultima,p.data_base) ultima,
    coalesce(greatest(t.ultima,p.data_base)>p.contagem,false) desatualizada
  FROM inicio_produto p JOIN totais t USING(loja,produto) CROSS JOIN limites l
  WHERE p.ativo OR p.contagem IS NOT NULL OR t.ultima>=l.inicio
), linhas AS (
  SELECT jsonb_build_object(
    'lojaId',loja,'produtoId',produto,'produto',nome,'unidade',unidade,'ativo',ativo,
    'inicial',inicial,'baseEm',base_dia,'enviado',enviado,'produzido',produzido,
    'expedido',expedido,'reposicao',reposicao,'vendido',vendido,'desperdicio',desperdicio,
    'esperado',esperado,'sobra',sobra,'desatualizada',desatualizada,'saldoAtual',saldo,
    'diferenca',CASE WHEN NOT desatualizada THEN sobra-esperado END
  ) dados,contagem,ultima FROM calculo
)
SELECT dados || jsonb_build_object('revisao',encode(sha256(convert_to(
  jsonb_build_array(dados,p_dia,contagem,ultima)::text,'UTF8')),'hex')) FROM linhas;
$$;
REVOKE ALL ON FUNCTION public.conferencia_linhas(text,date,text,text) FROM PUBLIC,anon,authenticated;

CREATE OR REPLACE FUNCTION public.get_conferencia_lojas(p_email text,p_password text,p_dia date)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,false);
  rede_id text := acesso->>'redeId';
  hoje date := (now() AT TIME ZONE 'America/Sao_Paulo')::date;
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF p_dia IS NULL OR NOT isfinite(p_dia) OR p_dia>hoje THEN RETURN '{"error":"invalid_day"}'; END IF;
  RETURN acesso || jsonb_build_object('dia',p_dia,'hoje',hoje,
    'lojas',coalesce((
      SELECT jsonb_agg(jsonb_build_object('id',s.id,'nome',s.name,'origem',s.id=acesso#>>'{origem,id}',
        'sincronizacao',CASE
          WHEN m.contato IS NULL THEN 'SEM_MONITORAMENTO'
          WHEN m.contato<now()-interval '10 minutes' THEN 'SEM_SINAL'
          WHEN m.pendente OR m.contato<now()-interval '3 minutes' THEN 'PENDENTE'
          ELSE 'EM_DIA' END) ORDER BY s.name,s.id)
      FROM public."Store" s
      LEFT JOIN LATERAL (
        SELECT max(mc.contato) contato,
          bool_or(mc.erro IS NOT NULL OR mc.vendas IS DISTINCT FROM 0 OR mc.movimentos IS DISTINCT FROM 0
            OR mc.sucesso IS NULL OR mc.contato<now()-interval '3 minutes') pendente
        FROM public.monitor_caixa mc WHERE mc.loja=s.id AND (
          mc.chave LIKE 'legado:%' OR EXISTS (
            SELECT FROM public.caixa_token ct WHERE ct."storeId"=s.id AND ct."tenantId"=rede_id
              AND ct."revokedAt" IS NULL AND mc.chave='caixa:'||ct.id
          ))
      ) m ON true
      WHERE s."tenantId"=rede_id AND s.active
    ),'[]'),
    'linhas',coalesce((
      SELECT jsonb_agg(linha ORDER BY linha->>'produto',linha->>'lojaId',linha->>'produtoId')
        FROM public.conferencia_linhas(rede_id,p_dia) linha
    ),'[]'),
    'registros',coalesce((
      SELECT jsonb_agg(jsonb_build_object('lojaId',r.loja,'produtoId',r.produto,'acao',r.acao,
        'unidade',r.unidade,'quantidade',r.quantidade,'motivo',r.motivo,'autor',r.autor_nome,
        'criadoEm',r.criado_em) ORDER BY r.criado_em DESC,r.operacao DESC)
      FROM public.conferencia_registro r
      JOIN public."Store" s ON s.id=r.loja AND s."tenantId"=r.rede AND s.active
      WHERE r.rede=rede_id AND r.criado_em>=p_dia::timestamp AT TIME ZONE 'America/Sao_Paulo'
        AND r.criado_em<(p_dia+1)::timestamp AT TIME ZONE 'America/Sao_Paulo'
    ),'[]'));
END;
$$;

CREATE OR REPLACE FUNCTION public.registrar_conferencia(
  p_email text,p_password text,p_dia date,p_loja_id text,p_produto_id text,
  p_acao text,p_quantidade numeric,p_motivo text,p_operacao text,p_revisao text
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,true);
  rede_id text := acesso->>'redeId'; autor_id text := acesso->>'usuarioId';
  chave uuid; anterior public.conferencia_registro%ROWTYPE;
  motivo_limpo text := btrim(coalesce(p_motivo,'')); medida text;
  antes numeric; depois numeric; revisao text; instante timestamptz;
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF p_operacao IS NULL OR p_operacao !~* '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$'
    OR p_acao IS NULL OR p_acao NOT IN ('SOBRA','PERDA') OR p_quantidade IS NULL
    OR p_quantidade NOT BETWEEN 0 AND 1000000 OR (p_acao='PERDA' AND p_quantidade=0)
    OR p_loja_id IS NULL OR p_produto_id IS NULL THEN RETURN '{"error":"invalid_payload"}'; END IF;
  IF length(motivo_limpo)>160 OR (p_acao='PERDA' AND length(regexp_replace(motivo_limpo,'[[:space:]]','','g'))<3)
    THEN RETURN '{"error":"invalid_reason"}'; END IF;
  chave := p_operacao::uuid;
  -- A mesma trava da expedição serializa as solicitações da rede. Uma repetição
  -- confirmada continua válida após a virada do dia ou a mudança da revisão.
  SELECT * INTO anterior FROM public.conferencia_registro WHERE rede=rede_id AND operacao=chave;
  IF FOUND THEN
    IF anterior.autor<>autor_id OR anterior.loja<>p_loja_id OR anterior.produto<>p_produto_id
      OR anterior.acao<>p_acao OR anterior.quantidade<>p_quantidade OR anterior.motivo<>motivo_limpo
      OR (anterior.criado_em AT TIME ZONE 'America/Sao_Paulo')::date IS DISTINCT FROM p_dia THEN
      RETURN '{"error":"operation_conflict"}';
    END IF;
    RETURN jsonb_build_object('success',true,'operacao',p_operacao,'repetida',true);
  END IF;
  IF p_dia IS DISTINCT FROM (clock_timestamp() AT TIME ZONE 'America/Sao_Paulo')::date THEN
    RETURN '{"error":"invalid_day"}';
  END IF;
  PERFORM 1 FROM public."Store" s WHERE s.id=p_loja_id AND s."tenantId"=rede_id AND s.active FOR SHARE;
  IF NOT FOUND THEN RETURN '{"error":"store_not_found"}'; END IF;
  SELECT p."unitMeasure" INTO medida FROM public."Product" p
    WHERE p.id=p_produto_id AND p."tenantId"=rede_id AND p.active
      AND p.type IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO') FOR SHARE;
  IF NOT FOUND THEN RETURN '{"error":"product_not_found"}'; END IF;
  IF round(p_quantidade,CASE WHEN medida='KG' THEN 3 ELSE 0 END)<>p_quantidade THEN
    RETURN '{"error":"invalid_payload"}';
  END IF;
  SELECT sp.quantity::numeric INTO antes FROM public."StoreProduct" sp
    WHERE sp."storeId"=p_loja_id AND sp."productId"=p_produto_id FOR UPDATE;
  SELECT linha->>'revisao' INTO revisao
    FROM public.conferencia_linhas(rede_id,p_dia,p_loja_id,p_produto_id) linha
    WHERE linha->>'ativo'='true';
  IF revisao IS NULL OR p_revisao IS DISTINCT FROM revisao THEN RETURN '{"error":"stale_balance"}'; END IF;
  instante := clock_timestamp();
  IF (instante AT TIME ZONE 'America/Sao_Paulo')::date<>p_dia THEN RETURN '{"error":"invalid_day"}'; END IF;
  IF p_acao='PERDA' THEN
    IF antes IS NULL OR p_quantidade>antes THEN RETURN '{"error":"insufficient_stock"}'; END IF;
    depois := antes-p_quantidade;
    UPDATE public."StoreProduct" SET quantity=depois,"updatedAt"=instante
      WHERE "storeId"=p_loja_id AND "productId"=p_produto_id;
    INSERT INTO public."StockMovement"(id,"productId","storeId","userId","tenantId",type,
      quantity,reason,"createdAt","isSynced","balanceBefore","balanceAfter")
    VALUES (gen_random_uuid()::text,p_produto_id,p_loja_id,autor_id,rede_id,'SAIDA',p_quantidade,
      'PERDA',instante AT TIME ZONE 'America/Sao_Paulo',true,antes,depois);
    -- Reaproveita o protocolo de saídas 1.1.22. O motivo livre fica restrito ao dono.
    INSERT INTO public."OwnerStockAdjustment"(id,"tenantId","storeId","productId",quantity,"createdBy",
      "createdAt","quantityRemoved","productionOperation","isWaste")
    VALUES (gen_random_uuid()::text,rede_id,p_loja_id,p_produto_id,depois,autor_id,
      instante,p_quantidade,chave,true);
  END IF;
  INSERT INTO public.conferencia_registro(rede,operacao,loja,produto,unidade,acao,quantidade,motivo,autor,autor_nome,criado_em)
  VALUES (rede_id,chave,p_loja_id,p_produto_id,medida,p_acao,p_quantidade,motivo_limpo,autor_id,acesso->>'usuarioNome',instante);
  RETURN jsonb_build_object('success',true,'operacao',p_operacao,'repetida',false);
END;
$$;

REVOKE ALL ON FUNCTION public.get_conferencia_lojas(text,text,date),
  public.registrar_conferencia(text,text,date,text,text,text,numeric,text,text,text)
  FROM PUBLIC,anon,authenticated;
GRANT EXECUTE ON FUNCTION public.get_conferencia_lojas(text,text,date),
  public.registrar_conferencia(text,text,date,text,text,text,numeric,text,text,text)
  TO anon;
NOTIFY pgrst,'reload schema';
