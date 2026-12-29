-- 1.1.24. Aplicar depois de conferencia.sql. Preços e fichas de produção
-- são históricos do dono. Não se propagam ao priceCost do catálogo do caixa.
CREATE TABLE IF NOT EXISTS public.custo_versao (
  rede text NOT NULL REFERENCES public.producao_config(rede),
  operacao uuid NOT NULL, autor text NOT NULL,
  acao text NOT NULL CHECK (acao IN ('INGREDIENTE','FICHA')),
  alvo text NOT NULL, versao integer NOT NULL CHECK (versao > 0),
  pedido jsonb NOT NULL, dados jsonb NOT NULL,
  criado_em timestamptz NOT NULL DEFAULT clock_timestamp(),
  encerrada_em timestamptz,
  PRIMARY KEY (rede,operacao), UNIQUE (rede,acao,alvo,versao)
);
ALTER TABLE public.custo_versao ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.custo_versao FROM PUBLIC,anon,authenticated;
CREATE UNIQUE INDEX IF NOT EXISTS custo_nome_ingrediente
  ON public.custo_versao(rede,lower(dados->>'nome')) WHERE acao='INGREDIENTE' AND versao=1;

-- SaleItem guarda a quantidade, mas não a unidade. Encerrar a ficha na
-- mudança de medida mantém as vendas antigas em KG separadas das novas em UN.
CREATE OR REPLACE FUNCTION public.encerrar_ficha_unidade()
RETURNS trigger LANGUAGE plpgsql SET search_path = '' AS $$
BEGIN
  UPDATE public.custo_versao SET encerrada_em=clock_timestamp()
   WHERE rede=OLD."tenantId" AND acao='FICHA' AND alvo=OLD.id AND encerrada_em IS NULL
     AND versao=(SELECT max(versao) FROM public.custo_versao
                 WHERE rede=OLD."tenantId" AND acao='FICHA' AND alvo=OLD.id);
  RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION public.encerrar_ficha_unidade() FROM PUBLIC,anon,authenticated;
CREATE OR REPLACE TRIGGER custo_encerrar_ficha AFTER UPDATE OF "unitMeasure" ON public."Product"
  FOR EACH ROW WHEN (OLD."unitMeasure" IS DISTINCT FROM NEW."unitMeasure")
  EXECUTE FUNCTION public.encerrar_ficha_unidade();

-- As quantidades de compra e uso estão na mesma unidade. Adiar o
-- arredondamento evita perder frações de centavo em cada pão.
CREATE OR REPLACE FUNCTION public.custo_lote(ficha jsonb, precos jsonb)
RETURNS numeric LANGUAGE sql IMMUTABLE SET search_path = '' AS $$
  SELECT (ficha->>'extras')::numeric + CASE WHEN count(*)=count(preco)
    THEN sum((item->>'quantidade')::numeric * (preco->>'preco')::numeric
              / (preco->>'embalagem')::numeric) END
  FROM jsonb_array_elements(ficha->'itens') item
  CROSS JOIN LATERAL (SELECT precos->(item->>'ingredienteId') preco) p;
$$;
REVOKE ALL ON FUNCTION public.custo_lote(jsonb,jsonb) FROM PUBLIC,anon,authenticated;

CREATE OR REPLACE FUNCTION public.salvar_custo_producao(
  p_email text,p_password text,p_operacao text,p_acao text,p_dados jsonb
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,true);
  rede_id text := acesso->>'redeId'; autor_id text := acesso->>'usuarioId';
  anterior public.custo_versao%ROWTYPE; alvo_id text; chave uuid;
  versao_atual int; nome text; unidade text; quant numeric; valor numeric;
  dados_novos jsonb; precos jsonb; item jsonb; itens jsonb := '[]';
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF p_operacao IS NULL OR p_operacao !~* '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$'
    OR p_acao IS NULL OR p_acao NOT IN ('INGREDIENTE','FICHA')
    OR jsonb_typeof(p_dados) IS DISTINCT FROM 'object' OR octet_length(p_dados::text)>24000
    OR jsonb_typeof(p_dados->'versao') IS DISTINCT FROM 'number'
    OR (p_dados->>'versao') !~ '^[0-9]{1,9}$'
    THEN RETURN '{"error":"invalid_payload"}'; END IF;
  chave := p_operacao::uuid;
  -- producao_acesso(...,true) serializa as gravações da mesma rede.
  SELECT * INTO anterior FROM public.custo_versao WHERE rede=rede_id AND operacao=chave;
  IF FOUND THEN
    IF anterior.autor<>autor_id OR anterior.acao<>p_acao OR anterior.pedido<>p_dados THEN
      RETURN '{"error":"operation_conflict"}';
    END IF;
    RETURN jsonb_build_object('success',true,'acao',p_acao,'id',anterior.alvo,'versao',anterior.versao);
  END IF;
  alvo_id := CASE WHEN p_acao='FICHA' THEN p_dados->>'produtoId' ELSE p_dados->>'id' END;
  SELECT * INTO anterior FROM public.custo_versao WHERE rede=rede_id AND acao=p_acao AND alvo=alvo_id
    ORDER BY versao DESC LIMIT 1;
  versao_atual := coalesce(anterior.versao,0);
  IF (p_dados->>'versao')::int<>versao_atual THEN RETURN '{"error":"stale_version"}'; END IF;
  SELECT coalesce(jsonb_object_agg(x.alvo,x.dados || jsonb_build_object('versao',x.versao)),'{}') INTO precos FROM (
    SELECT DISTINCT ON (alvo) alvo,dados,versao FROM public.custo_versao
    WHERE rede=rede_id AND acao='INGREDIENTE' ORDER BY alvo,versao DESC
  ) x;
  IF p_acao='INGREDIENTE' THEN
    nome := regexp_replace(btrim(p_dados->>'nome'),'[[:space:]]+',' ','g');
    unidade := p_dados->>'unidade';
    IF jsonb_typeof(p_dados->'nome') IS DISTINCT FROM 'string' OR length(btrim(nome)) NOT BETWEEN 2 AND 80
      OR unidade IS NULL OR unidade NOT IN ('KG','L','UN')
      OR jsonb_typeof(p_dados->'embalagem') IS DISTINCT FROM 'number'
      OR jsonb_typeof(p_dados->'preco') IS DISTINCT FROM 'number'
      THEN RETURN '{"error":"invalid_payload"}'; END IF;
    nome := btrim(nome);
    quant := (p_dados->>'embalagem')::numeric;
    valor := (p_dados->>'preco')::numeric;
    IF quant NOT BETWEEN 0.001 AND 1000000 OR quant<>round(quant,3)
      OR valor NOT BETWEEN 1 AND 100000000 OR valor<>round(valor)
      THEN RETURN '{"error":"invalid_payload"}'; END IF;
    IF alvo_id IS NULL THEN
      IF EXISTS (SELECT FROM public.custo_versao WHERE rede=rede_id AND acao='INGREDIENTE'
          AND versao=1 AND lower(dados->>'nome')=lower(nome)) THEN RETURN '{"error":"duplicate_name"}'; END IF;
      alvo_id := gen_random_uuid()::text;
    ELSIF versao_atual=0 THEN RETURN '{"error":"ingredient_not_found"}';
    ELSIF anterior.dados->>'nome'<>nome OR anterior.dados->>'unidade'<>unidade THEN
      RETURN '{"error":"invalid_payload"}';
    END IF;
    dados_novos := jsonb_build_object('nome',nome,'unidade',unidade,'embalagem',quant,'preco',valor::int);
    -- Um preço novo pode afetar todas as fichas que utilizam o ingrediente.
    IF versao_atual>0 AND EXISTS (
      SELECT FROM (SELECT DISTINCT ON (alvo) dados,encerrada_em FROM public.custo_versao
        WHERE rede=rede_id AND acao='FICHA' ORDER BY alvo,versao DESC) f
      WHERE f.encerrada_em IS NULL AND round(public.custo_lote(f.dados,precos || jsonb_build_object(alvo_id,dados_novos)))
        NOT BETWEEN 1 AND 100000000
    ) THEN RETURN '{"error":"invalid_cost"}'; END IF;
  ELSE
    SELECT p."unitMeasure" INTO unidade FROM public."Product" p
      WHERE p."tenantId"=rede_id AND p.id=alvo_id AND p.active
        AND p.type IN ('PAO_FRANCES','PRODUCAO','BOLO','SALGADO') FOR SHARE;
    IF NOT FOUND THEN RETURN '{"error":"product_not_found"}'; END IF;
    IF p_dados->>'unidade' IS DISTINCT FROM unidade
      OR jsonb_typeof(p_dados->'rendimento') IS DISTINCT FROM 'number'
      OR jsonb_typeof(p_dados->'extras') IS DISTINCT FROM 'number'
      OR jsonb_typeof(p_dados->'itens') IS DISTINCT FROM 'array'
      THEN RETURN '{"error":"invalid_payload"}'; END IF;
    quant := (p_dados->>'rendimento')::numeric;
    valor := (p_dados->>'extras')::numeric;
    IF quant NOT BETWEEN 0.001 AND 1000000 OR quant<>round(quant,CASE WHEN unidade='KG' THEN 3 ELSE 0 END)
      OR valor NOT BETWEEN 0 AND 100000000 OR valor<>round(valor)
      OR jsonb_array_length(p_dados->'itens') NOT BETWEEN 1 AND 50
      OR EXISTS (SELECT FROM jsonb_array_elements(p_dados->'itens') i
        GROUP BY i->>'ingredienteId' HAVING count(*)>1) THEN RETURN '{"error":"invalid_payload"}'; END IF;
    FOR item IN SELECT value FROM jsonb_array_elements(p_dados->'itens') LOOP
      IF jsonb_typeof(item->'ingredienteId') IS DISTINCT FROM 'string'
        OR jsonb_typeof(item->'quantidade') IS DISTINCT FROM 'number'
        OR (item->>'quantidade')::numeric NOT BETWEEN 0.001 AND 1000000
        OR (item->>'quantidade')::numeric<>round((item->>'quantidade')::numeric,3)
        THEN RETURN '{"error":"invalid_payload"}'; END IF;
      IF NOT precos ? (item->>'ingredienteId') THEN RETURN '{"error":"ingredient_not_found"}'; END IF;
      IF item ? 'versaoIngrediente' AND item->'versaoIngrediente' IS DISTINCT FROM
        precos->(item->>'ingredienteId')->'versao' THEN RETURN '{"error":"stale_version"}'; END IF;
      itens := itens || jsonb_build_object('ingredienteId',item->>'ingredienteId','quantidade',item->'quantidade');
    END LOOP;
    dados_novos := jsonb_build_object('rendimento',quant,'unidade',unidade,'extras',valor::int,'itens',itens);
    IF round(public.custo_lote(dados_novos,precos)) NOT BETWEEN 1 AND 100000000 THEN
      RETURN '{"error":"invalid_cost"}'; END IF;
  END IF;
  INSERT INTO public.custo_versao(rede,operacao,autor,acao,alvo,versao,pedido,dados)
    VALUES (rede_id,chave,autor_id,p_acao,alvo_id,versao_atual+1,p_dados,dados_novos);
  RETURN jsonb_build_object('success',true,'acao',p_acao,'id',alvo_id,'versao',versao_atual+1);
EXCEPTION WHEN numeric_value_out_of_range OR invalid_text_representation THEN
  RETURN '{"error":"invalid_payload"}';
END;
$$;

CREATE OR REPLACE FUNCTION public.get_custos_producao(
  p_email text,p_password text,p_inicio date DEFAULT NULL,p_fim date DEFAULT NULL
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,false);
  rede_id text := acesso->>'redeId';
  hoje date := (now() AT TIME ZONE 'America/Sao_Paulo')::date;
  fim date := coalesce(p_fim,hoje); inicio date;
  de timestamptz; ate timestamptz; painel jsonb;
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF NOT isfinite(fim) OR fim>hoje OR fim<date '1900-01-01' THEN RETURN '{"error":"invalid_period"}'; END IF;
  inicio := coalesce(p_inicio,date_trunc('month',fim::timestamp)::date);
  IF inicio>fim OR inicio<fim-92 THEN RETURN '{"error":"invalid_period"}'; END IF;
  de := inicio::timestamp AT TIME ZONE 'America/Sao_Paulo';
  ate := (fim+1)::timestamp AT TIME ZONE 'America/Sao_Paulo';

  WITH versoes AS (
    SELECT acao,alvo,dados,versao,criado_em,
      coalesce(encerrada_em,lead(criado_em,1,'infinity') OVER (PARTITION BY acao,alvo ORDER BY versao)) expira
    FROM public.custo_versao WHERE rede=rede_id
  ), cortes AS (
    -- Recalcular preços apenas quando algo muda, e não para cada item de cupom.
    SELECT de AS em UNION SELECT criado_em FROM versoes WHERE criado_em>de AND criado_em<ate
    UNION SELECT expira FROM versoes WHERE expira>de AND expira<ate
  ), intervalos AS (
    SELECT em,lead(em,1,ate) OVER (ORDER BY em) proximo FROM cortes
    UNION ALL SELECT 'infinity'::timestamptz,'infinity'::timestamptz -- editor sempre atual
  ), tabelas AS (
    SELECT t.em,t.proximo,jsonb_object_agg(v.alvo,v.dados) precos
    FROM intervalos t JOIN versoes v ON v.acao='INGREDIENTE' AND v.criado_em<=t.em
      AND (t.em<v.expira OR v.expira='infinity')
    GROUP BY t.em,t.proximo
  ), fichas AS (
    SELECT v.alvo,v.dados,v.versao,v.criado_em,t.em,t.proximo,t.precos,
           (v.dados->>'rendimento')::numeric rendimento,public.custo_lote(v.dados,t.precos) lote
    FROM tabelas t JOIN versoes v ON v.acao='FICHA' AND v.criado_em<=t.em
      AND (t.em<v.expira OR v.expira='infinity')
  ), cupom AS (
    -- Ratear o total pago por todos os itens, inclusive revenda, antes de filtrar
    -- a produção. A diferença de acumulados preserva os centavos de cada cupom.
    SELECT v."storeId" loja,v."saleDate" AT TIME ZONE 'America/Sao_Paulo' em,
      i."productId" produto,i.type,i.quantity::numeric qtd,i.subtotal,v.total::numeric total,
      sum(i.subtotal) OVER (PARTITION BY v.id ORDER BY i.id) acumulado,
      sum(i.subtotal) OVER (PARTITION BY v.id) bruto
    FROM public."Sale" v JOIN public."SaleItem" i ON i."saleId"=v.id
    WHERE v."tenantId"=rede_id AND v."paymentStatus"='APROVADO'
      AND v."saleDate">=inicio::timestamp AND v."saleDate"<(fim+1)::timestamp
  ), eventos AS (
    SELECT loja,produto,NULL::text unidade,em,'VENDA' tipo,qtd,
      CASE WHEN bruto>0 THEN round(total*acumulado/bruto)-round(total*(acumulado-subtotal)/bruto)
        ELSE 0 END receita
    FROM cupom WHERE type IN ('PAO_FRANCES','PRODUCAO','BOLO','SALGADO')
    UNION ALL
    SELECT o.origem,o.produto,o.unidade,o.criado_em,'FORNADA',(o.itens#>>'{0,quantidade}')::numeric,0
    FROM public.producao_operacao o WHERE o.rede=rede_id AND o.acao='FORNADA' AND o.criado_em>=de AND o.criado_em<ate
    UNION ALL
    SELECT c.loja,c.produto,c.unidade,c.criado_em,'PERDA',c.quantidade,0
    FROM public.conferencia_registro c WHERE c.rede=rede_id AND c.acao='PERDA' AND c.criado_em>=de AND c.criado_em<ate
  ), movimentos AS (
    SELECT e.loja,e.produto,s.name loja_nome,p.name produto_nome,
      coalesce(e.unidade,f.dados->>'unidade',p."unitMeasure") unidade,
      e.tipo,e.qtd,e.receita,e.qtd*f.lote/f.rendimento custo,
      f.dados->'itens' itens,f.rendimento,f.precos
    FROM eventos e JOIN public."Store" s ON s.id=e.loja AND s."tenantId"=rede_id
    JOIN public."Product" p ON p.id=e.produto AND p."tenantId"=rede_id
    LEFT JOIN fichas f ON f.alvo=e.produto AND e.em>=f.em AND e.em<f.proximo
      AND (e.unidade IS NULL OR f.dados->>'unidade'=e.unidade)
  ), totais AS (
    SELECT loja,produto,loja_nome,produto_nome,unidade,sum(receita) receita,
      sum(CASE WHEN tipo='VENDA' THEN qtd ELSE 0 END) vendido,
      sum(CASE WHEN tipo='FORNADA' THEN qtd ELSE 0 END) produzido,
      sum(CASE WHEN tipo='PERDA' THEN qtd ELSE 0 END) perdido,
      sum(CASE WHEN tipo='VENDA' AND custo IS NULL THEN qtd ELSE 0 END) sem_venda,
      sum(CASE WHEN tipo='VENDA' AND custo IS NULL THEN receita ELSE 0 END) receita_sem_ficha,
      sum(CASE WHEN tipo='FORNADA' AND custo IS NULL THEN qtd ELSE 0 END) sem_producao,
      sum(CASE WHEN tipo='PERDA' AND custo IS NULL THEN qtd ELSE 0 END) sem_perda,
      round(sum(CASE WHEN tipo='VENDA' THEN custo ELSE 0 END)) cv,
      round(sum(CASE WHEN tipo='FORNADA' THEN custo ELSE 0 END)) cp,
      round(sum(CASE WHEN tipo='PERDA' THEN custo ELSE 0 END)) cd
    FROM movimentos GROUP BY loja,produto,loja_nome,produto_nome,unidade
  ), insumos AS (
    SELECT m.loja,m.produto,m.produto_nome,i->>'ingredienteId' id,
      m.qtd*(i->>'quantidade')::numeric/m.rendimento quantidade,
      m.precos->(i->>'ingredienteId') ingrediente
    FROM movimentos m CROSS JOIN LATERAL jsonb_array_elements(m.itens) i WHERE m.tipo='FORNADA'
  ), consumo AS (
    SELECT loja,produto,produto_nome,id,ingrediente->>'nome' nome,ingrediente->>'unidade' unidade,
      sum(quantidade) quantidade,
      round(sum(quantidade*(ingrediente->>'preco')::numeric/(ingrediente->>'embalagem')::numeric)) custo
    FROM insumos GROUP BY 1,2,3,4,5,6
  )
  SELECT jsonb_build_object('inicio',inicio,'fim',fim,'hoje',hoje,
    'lojas',coalesce((SELECT jsonb_agg(jsonb_build_object('id',s.id,'nome',s.name) ORDER BY s.name,s.id)
      FROM public."Store" s WHERE s."tenantId"=rede_id AND (s.active OR EXISTS
        (SELECT FROM totais t WHERE t.loja=s.id))),'[]'),
    'ingredientes',coalesce((SELECT jsonb_agg(v.dados || jsonb_build_object('id',v.alvo,'versao',v.versao,
       'atualizadoEm',v.criado_em) ORDER BY v.dados->>'nome',v.alvo)
      FROM versoes v WHERE v.acao='INGREDIENTE' AND v.expira='infinity'),'[]'),
    'produtos',coalesce((SELECT jsonb_agg(jsonb_build_object('id',p.id,'nome',p.name,
      'unidade',p."unitMeasure",'precoVenda',p."priceSale",
      'versaoFicha',coalesce((SELECT max(v.versao) FROM versoes v WHERE v.acao='FICHA' AND v.alvo=p.id),0),
      'ficha',CASE WHEN f.alvo IS NOT NULL THEN
        f.dados || jsonb_build_object('versao',f.versao,'atualizadoEm',f.criado_em,'custoLote',round(f.lote),
          'custoUnitario',round(f.lote/f.rendimento)) END) ORDER BY p.name,p.id)
      FROM public."Product" p LEFT JOIN fichas f ON f.alvo=p.id AND f.em='infinity'
      WHERE p."tenantId"=rede_id AND p.active AND p.type IN ('PAO_FRANCES','PRODUCAO','BOLO','SALGADO')),'[]'),
    'resultados',coalesce((SELECT jsonb_agg(jsonb_build_object(
      'lojaId',loja,'loja',loja_nome,'produtoId',produto,'produto',produto_nome,'unidade',unidade,
      'produzido',produzido,'vendido',vendido,'perdido',perdido,'receita',receita,
      'producaoSemFicha',sem_producao,'vendaSemFicha',sem_venda,'perdaSemFicha',sem_perda,
      'receitaSemFicha',receita_sem_ficha,
      'custoProducao',CASE WHEN sem_producao=0 THEN cp END,
      'custoVendido',CASE WHEN sem_venda=0 THEN cv END,'custoPerda',CASE WHEN sem_perda=0 THEN cd END,
      'lucro',CASE WHEN sem_venda=0 AND sem_perda=0 THEN receita-cv-cd END
    ) ORDER BY loja_nome,produto_nome,unidade) FROM totais),'[]'),
    'consumo',coalesce((SELECT jsonb_agg(jsonb_build_object('lojaId',loja,'produtoId',produto,
      'produto',produto_nome,'ingredienteId',id,'nome',nome,'unidade',unidade,'quantidade',quantidade,
      'custo',custo) ORDER BY nome,produto_nome) FROM consumo),'[]')
  ) INTO painel;
  RETURN acesso || painel;
END;
$$;
REVOKE ALL ON FUNCTION public.get_custos_producao(text,text,date,date),
  public.salvar_custo_producao(text,text,text,text,jsonb) FROM PUBLIC,anon,authenticated;
GRANT EXECUTE ON FUNCTION public.get_custos_producao(text,text,date,date),
  public.salvar_custo_producao(text,text,text,text,jsonb) TO anon;
NOTIFY pgrst,'reload schema';
