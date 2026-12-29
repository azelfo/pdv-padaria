-- 1.1.25. Aplicar após custos.sql. Lançamentos por competência do proprietário.
-- Uma despesa da rede aparece apenas no consolidado, sem rateio arbitrário.
CREATE TABLE IF NOT EXISTS public.financeiro_movimento (
  rede text NOT NULL REFERENCES public.producao_config(rede),
  operacao uuid NOT NULL, autor text NOT NULL, autor_nome text NOT NULL,
  criado_em timestamptz NOT NULL DEFAULT clock_timestamp(),
  loja text, dia date, categoria text, descricao text NOT NULL,
  valor integer, cancela uuid, pedido jsonb NOT NULL,
  PRIMARY KEY (rede,operacao), UNIQUE (rede,cancela),
  FOREIGN KEY (rede,cancela) REFERENCES public.financeiro_movimento(rede,operacao),
  CHECK (length(descricao) BETWEEN 3 AND 140),
  CHECK ((cancela IS NULL AND dia IS NOT NULL AND categoria IS NOT NULL AND valor IS NOT NULL
          AND valor BETWEEN 1 AND 100000000) OR
         (cancela IS NOT NULL AND dia IS NULL AND categoria IS NULL AND valor IS NULL AND loja IS NULL))
);
CREATE INDEX IF NOT EXISTS financeiro_competencia ON public.financeiro_movimento(rede,dia)
  WHERE cancela IS NULL;

-- O custo do cadastro de revenda não deve reprecificar vendas passadas.
-- Usar a data da venda inclusive quando a transmissão ocorrer dias depois.
CREATE TABLE IF NOT EXISTS public.revenda_custo (
  rede text NOT NULL, produto text NOT NULL, inicio timestamptz NOT NULL DEFAULT clock_timestamp(),
  unidade text NOT NULL, valor integer, PRIMARY KEY(rede,produto,inicio)
);
ALTER TABLE public.financeiro_movimento ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.revenda_custo ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.financeiro_movimento,public.revenda_custo FROM PUBLIC,anon,authenticated;

CREATE OR REPLACE FUNCTION public.registrar_custo_revenda()
RETURNS trigger LANGUAGE plpgsql SET search_path = '' AS $$
BEGIN
  IF (TG_OP='INSERT' AND NEW.type='NORMAL') OR
    (TG_OP='UPDATE' AND (OLD.type='NORMAL' OR NEW.type='NORMAL') AND
     (OLD.type,OLD."priceCost",OLD."unitMeasure") IS DISTINCT FROM (NEW.type,NEW."priceCost",NEW."unitMeasure")) THEN
    INSERT INTO public.revenda_custo(rede,produto,unidade,valor)
    VALUES (NEW."tenantId",NEW.id,NEW."unitMeasure",
      CASE WHEN NEW.type='NORMAL' AND NEW."priceCost">0 THEN NEW."priceCost" END);
  END IF;
  RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION public.registrar_custo_revenda() FROM PUBLIC,anon,authenticated;
CREATE OR REPLACE TRIGGER revenda_historico AFTER INSERT OR UPDATE OF type,"priceCost","unitMeasure"
  ON public."Product" FOR EACH ROW EXECUTE FUNCTION public.registrar_custo_revenda();

INSERT INTO public.revenda_custo(rede,produto,unidade,valor)
SELECT p."tenantId",p.id,p."unitMeasure",CASE WHEN p."priceCost">0 THEN p."priceCost" END
FROM public."Product" p WHERE p.type='NORMAL' AND NOT EXISTS (
  SELECT FROM public.revenda_custo r WHERE r.rede=p."tenantId" AND r.produto=p.id
);

CREATE OR REPLACE FUNCTION public.categorias_financeiras()
RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path = '' AS $$
  SELECT jsonb_agg(jsonb_build_object('id',id,'nome',nome,'grupo',grupo) ORDER BY ordem)
  FROM (VALUES
    (1,'PESSOAL','Salários e encargos','OPERACIONAL'),
    (2,'ALUGUEL','Aluguel e condomínio','OPERACIONAL'),
    (3,'ENERGIA','Energia elétrica','OPERACIONAL'),
    (4,'AGUA','Água e esgoto','OPERACIONAL'),
    (5,'GAS','Gás','OPERACIONAL'),
    (6,'TRANSPORTE','Transporte e entregas','OPERACIONAL'),
    (7,'MANUTENCAO','Manutenção','OPERACIONAL'),
    (8,'LIMPEZA','Limpeza e higiene','OPERACIONAL'),
    (9,'TELECOM','Internet e telefone','OPERACIONAL'),
    (10,'SERVICOS','Contabilidade e serviços','OPERACIONAL'),
    (11,'MARKETING','Publicidade','OPERACIONAL'),
    (12,'OUTRAS','Outras despesas operacionais','OPERACIONAL'),
    (13,'IMPOSTOS','Impostos sobre vendas','TRIBUTO'),
    (14,'CARTAO','Taxas de cartão','FINANCEIRA'),
    (15,'JUROS','Juros e tarifas bancárias','FINANCEIRA')
  ) c(ordem,id,nome,grupo);
$$;
REVOKE ALL ON FUNCTION public.categorias_financeiras() FROM PUBLIC,anon,authenticated;

CREATE OR REPLACE FUNCTION public.salvar_despesa(
  p_email text,p_password text,p_operacao text,p_acao text,p_dados jsonb
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  acesso jsonb := public.producao_acesso(p_email,p_password,true);
  rede_id text := acesso->>'redeId'; autor_id text := acesso->>'usuarioId';
  anterior public.financeiro_movimento%ROWTYPE; chave uuid; alvo uuid;
  loja_id text; cat text; texto text; quantia numeric; competencia date;
BEGIN
  IF acesso ? 'error' THEN RETURN acesso; END IF;
  IF acesso->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  IF p_operacao IS NULL OR p_operacao !~* '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$'
    OR p_acao IS NULL OR p_acao NOT IN ('LANCAR','CANCELAR')
    OR jsonb_typeof(p_dados) IS DISTINCT FROM 'object' OR octet_length(p_dados::text)>3000
    THEN RETURN '{"error":"invalid_payload"}'; END IF;
  chave := p_operacao::uuid;
  -- A mesma trava de rede de producao_acesso protege reenvios e cancelamentos concorrentes.
  SELECT * INTO anterior FROM public.financeiro_movimento WHERE rede=rede_id AND operacao=chave;
  IF FOUND THEN
    IF anterior.autor<>autor_id OR anterior.pedido<>p_dados OR (anterior.cancela IS NULL)<>(p_acao='LANCAR') THEN
      RETURN '{"error":"operation_conflict"}';
    END IF;
    alvo := anterior.cancela;
  ELSE
    IF p_acao='LANCAR' THEN
      IF NOT p_dados ? 'lojaId' OR jsonb_typeof(p_dados->'lojaId') NOT IN ('null','string')
        OR jsonb_typeof(p_dados->'descricao') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p_dados->'valor') IS DISTINCT FROM 'number'
        OR coalesce(p_dados->>'dia','') !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
        THEN RETURN '{"error":"invalid_payload"}'; END IF;
      competencia := (p_dados->>'dia')::date;
      IF competencia NOT BETWEEN date '2000-01-01' AND (now() AT TIME ZONE 'America/Sao_Paulo')::date THEN
        RETURN '{"error":"invalid_period"}';
      END IF;
      loja_id := p_dados->>'lojaId';
      IF loja_id IS NOT NULL AND NOT EXISTS (SELECT FROM public."Store" s
        WHERE s.id=loja_id AND s."tenantId"=rede_id AND s.active FOR SHARE) THEN
        RETURN '{"error":"store_not_found"}';
      END IF;
      cat := p_dados->>'categoria';
      IF NOT EXISTS (SELECT FROM jsonb_array_elements(public.categorias_financeiras()) c WHERE c->>'id'=cat)
        THEN RETURN '{"error":"invalid_category"}'; END IF;
      quantia := (p_dados->>'valor')::numeric;
      IF quantia NOT BETWEEN 1 AND 100000000 OR quantia<>trunc(quantia) THEN RETURN '{"error":"invalid_payload"}'; END IF;
      texto := p_dados->>'descricao';
    ELSE
      IF jsonb_typeof(p_dados->'motivo') IS DISTINCT FROM 'string'
        OR coalesce(p_dados->>'id','') !~* '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$'
        THEN RETURN '{"error":"invalid_payload"}'; END IF;
      alvo := (p_dados->>'id')::uuid;
      IF NOT EXISTS (SELECT FROM public.financeiro_movimento WHERE rede=rede_id AND operacao=alvo AND cancela IS NULL)
        THEN RETURN '{"error":"expense_not_found"}'; END IF;
      IF EXISTS (SELECT FROM public.financeiro_movimento WHERE rede=rede_id AND cancela=alvo)
        THEN RETURN '{"error":"already_cancelled"}'; END IF;
      texto := p_dados->>'motivo';
    END IF;
    texto := btrim(regexp_replace(texto,'[[:space:]]+',' ','g'));
    IF length(texto) NOT BETWEEN 3 AND 140 THEN RETURN '{"error":"invalid_payload"}'; END IF;
    INSERT INTO public.financeiro_movimento(rede,operacao,autor,autor_nome,loja,dia,categoria,descricao,valor,cancela,pedido)
    VALUES(rede_id,chave,autor_id,acesso->>'usuarioNome',loja_id,competencia,cat,texto,quantia,alvo,p_dados);
  END IF;
  RETURN jsonb_build_object('success',true,'acao',p_acao,'operacao',p_operacao,'id',coalesce(alvo,chave));
EXCEPTION WHEN datetime_field_overflow OR invalid_datetime_format THEN RETURN '{"error":"invalid_period"}';
END;
$$;

-- A RPC de custos valida a sessão e fornece o mesmo custo histórico por loja
-- e produto usado no relatório de produção. Não descontar a fornada de novo.
CREATE OR REPLACE FUNCTION public.get_financeiro(
  p_email text,p_password text,p_inicio date DEFAULT NULL,p_fim date DEFAULT NULL
)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  custos jsonb := public.get_custos_producao(p_email,p_password,p_inicio,p_fim);
  rede_id text := custos->>'redeId';
  inicio date := (custos->>'inicio')::date; fim date := (custos->>'fim')::date;
  lista_categorias jsonb := public.categorias_financeiras(); saida jsonb;
BEGIN
  IF custos ? 'error' THEN RETURN custos; END IF;
  IF custos->>'perfil' IS DISTINCT FROM 'DONO' THEN RETURN '{"error":"forbidden"}'; END IF;
  WITH lojas AS (
    SELECT id,name,active FROM public."Store" WHERE "tenantId"=rede_id
  ), gastos AS (
    SELECT m.operacao,m.dia,m.loja,m.categoria,m.descricao,m.valor,m.autor_nome,m.criado_em,
      c->>'grupo' grupo,x.operacao IS NOT NULL cancelada,x.descricao motivo,
      x.autor_nome cancelada_por,x.criado_em cancelada_em
    FROM public.financeiro_movimento m
    JOIN jsonb_array_elements(lista_categorias) c ON c->>'id'=m.categoria
    LEFT JOIN public.financeiro_movimento x ON x.rede=m.rede AND x.cancela=m.operacao
    WHERE m.rede=rede_id AND m.dia BETWEEN inicio AND fim AND m.cancela IS NULL
  ), vendas AS (
    SELECT v.id,v."storeId" loja,v."saleDate" AT TIME ZONE 'America/Sao_Paulo' em,
      v.total,coalesce(v.discount,0) desconto
    FROM public."Sale" v JOIN lojas l ON l.id=v."storeId"
    WHERE v."tenantId"=rede_id AND v."paymentStatus"='APROVADO'
      AND v."saleDate">=inicio::timestamp AND v."saleDate"<(fim+1)::timestamp
  ), cupons AS (
    SELECT loja,sum(total::bigint+desconto) bruto,sum(desconto) desconto FROM vendas GROUP BY loja
  ), itens AS (
    SELECT v.loja,v.em,v.total::numeric total,i."productId" produto,i.quantity::numeric qtd,i.type,
      i.subtotal,sum(i.subtotal) OVER (PARTITION BY v.id ORDER BY i.id) acumulado,
      sum(i.subtotal) OVER (PARTITION BY v.id) bruto
    FROM vendas v LEFT JOIN public."SaleItem" i ON i."saleId"=v.id
  ), revendas AS (
    SELECT i.loja,coalesce(p.id,'sem-item') produto,coalesce(p.name,'Venda sem item identificado') nome,
      coalesce(h.unidade,p."unitMeasure",'UN') unidade,
      coalesce(i.qtd,1) qtd,i.qtd*h.valor custo,
      CASE WHEN i.bruto>0 THEN round(i.total*i.acumulado/i.bruto)-round(i.total*(i.acumulado-i.subtotal)/i.bruto)
        WHEN i.produto IS NULL THEN i.total ELSE 0 END receita
    FROM itens i LEFT JOIN public."Product" p ON p.id=i.produto AND p."tenantId"=rede_id
    LEFT JOIN LATERAL (
      SELECT r.unidade,r.valor FROM public.revenda_custo r
      WHERE r.rede=rede_id AND r.produto=p.id AND r.inicio<=i.em ORDER BY r.inicio DESC LIMIT 1
    ) h ON true
    WHERE coalesce(i.type,'NORMAL') NOT IN ('PAO_FRANCES','PRODUCAO','SALGADO','BOLO') OR p.id IS NULL
  ), revenda AS (
    SELECT loja,produto,nome,unidade,round(sum(custo)) valor,
      sum(qtd) FILTER (WHERE custo IS NULL) falta,sum(receita) FILTER (WHERE custo IS NULL) receita
    FROM revendas GROUP BY loja,produto,nome,unidade
  ), producao AS (
    SELECT p->>'lojaId' loja,p->>'produtoId' produto,p->>'produto' nome,p->>'unidade' unidade,
      (p->>'custoVendido')::numeric valor,(p->>'custoPerda')::numeric perda,
      (p->>'vendaSemFicha')::numeric+(p->>'perdaSemFicha')::numeric falta,
      (p->>'receitaSemFicha')::numeric receita
    FROM jsonb_array_elements(custos->'resultados') p
  ), pendencias AS (
    SELECT loja,produto,nome,unidade,falta,receita,'REVENDA' tipo FROM revenda WHERE falta>0
    UNION ALL
    SELECT loja,produto,nome,unidade,falta,receita,'FICHA' FROM producao WHERE falta>0
  ), locais AS (
    SELECT * FROM lojas l WHERE l.active OR EXISTS (SELECT FROM gastos g WHERE g.loja=l.id)
      OR EXISTS (SELECT FROM cupons c WHERE c.loja=l.id) OR EXISTS (SELECT FROM producao p WHERE p.loja=l.id)
  ), escopos AS (
    SELECT id,name FROM locais UNION ALL SELECT NULL,'Rede'
  ), por_categoria AS (
    SELECT e.id,g.categoria,g.grupo,sum(g.valor) total,
      coalesce(sum(g.valor) FILTER(WHERE g.loja IS NULL),0) central
    FROM escopos e JOIN gastos g ON (e.id IS NULL OR g.loja=e.id) AND NOT g.cancelada
    GROUP BY e.id,g.categoria,g.grupo
  ), linhas AS (
    SELECT e.id,e.name,v.bruto,v.desconto,g.tributos,g.operacionais,g.financeiras,g.central,g.categorias,
      v.bruto-v.desconto-g.tributos liquida,pr.proprio,pr.perdas,rv.revendido
    FROM escopos e
    CROSS JOIN LATERAL (
      SELECT coalesce(sum(bruto),0) bruto,coalesce(sum(desconto),0) desconto
      FROM cupons c WHERE e.id IS NULL OR c.loja=e.id
    ) v
    CROSS JOIN LATERAL (
      SELECT coalesce(sum(total) FILTER(WHERE grupo='TRIBUTO'),0) tributos,
        coalesce(sum(total) FILTER(WHERE grupo='OPERACIONAL'),0) operacionais,
        coalesce(sum(total) FILTER(WHERE grupo='FINANCEIRA'),0) financeiras,
        coalesce(sum(central),0) central,
        coalesce(jsonb_agg(jsonb_build_object('categoria',categoria,'valor',total) ORDER BY total DESC,categoria),'[]') categorias
      FROM por_categoria cat WHERE cat.id IS NOT DISTINCT FROM e.id
    ) g
    CROSS JOIN LATERAL (
      SELECT CASE WHEN count(*)=count(valor) THEN coalesce(sum(valor),0) END proprio,
        CASE WHEN count(*)=count(perda) THEN coalesce(sum(perda),0) END perdas
      FROM producao p WHERE e.id IS NULL OR p.loja=e.id
    ) pr
    CROSS JOIN LATERAL (
      SELECT CASE WHEN count(falta)=0 THEN coalesce(sum(valor),0) END revendido
      FROM revenda r WHERE e.id IS NULL OR r.loja=e.id
    ) rv
  ), resultados AS (
    SELECT l.*,liquida-proprio-revendido-perdas lucro FROM linhas l
  ), demonstrativos AS (
    SELECT id,name,jsonb_build_object('lojaId',id,'loja',name,'bruto',bruto,'desconto',desconto,
      'tributos',tributos,'receitaLiquida',liquida,'custoProducao',proprio,'custoRevenda',revendido,
      'perdas',perdas,'lucroBruto',lucro,'operacionais',operacionais,'resultadoOperacional',lucro-operacionais,
      'financeiras',financeiras,'lucroLiquido',lucro-operacionais-financeiras,
      'margem',CASE WHEN liquida>0 THEN round((lucro-operacionais-financeiras)*100/liquida,2) END,
      'despesasTotal',tributos+operacionais+financeiras,'despesasRede',central,'porCategoria',categorias) linha
    FROM resultados
  )
  SELECT jsonb_build_object('categorias',lista_categorias,
    'lojas',coalesce((SELECT jsonb_agg(jsonb_build_object('id',id,'nome',name,'ativa',active)
      ORDER BY name,id) FROM locais),'[]'),
    'rede',(SELECT linha FROM demonstrativos WHERE id IS NULL),
    'porLoja',coalesce((SELECT jsonb_agg(linha ORDER BY name,id) FROM demonstrativos WHERE id IS NOT NULL),'[]'),
    'pendencias',coalesce((SELECT jsonb_agg(jsonb_build_object('lojaId',p.loja,'loja',l.name,
      'produtoId',p.produto,'produto',p.nome,'unidade',p.unidade,'quantidade',p.falta,'tipo',p.tipo,
      'receita',p.receita) ORDER BY l.name,p.nome,p.unidade) FROM pendencias p JOIN locais l ON l.id=p.loja),'[]'),
    'despesas',coalesce((SELECT jsonb_agg(jsonb_build_object('id',g.operacao,'lojaId',g.loja,
      'loja',coalesce(l.name,'Rede'),'dia',g.dia,'categoria',g.categoria,'descricao',g.descricao,'valor',g.valor,
      'autor',g.autor_nome,'criadoEm',g.criado_em,'cancelada',g.cancelada,'motivo',g.motivo,
      'canceladaPor',g.cancelada_por,'canceladaEm',g.cancelada_em) ORDER BY g.dia DESC,g.criado_em DESC,g.operacao)
      FROM gastos g LEFT JOIN locais l ON l.id=g.loja),'[]')
  ) INTO saida;
  RETURN (custos - ARRAY['produtos','ingredientes','resultados','consumo','lojas']) || saida;
END;
$$;
REVOKE ALL ON FUNCTION public.get_financeiro(text,text,date,date),
  public.salvar_despesa(text,text,text,text,jsonb) FROM PUBLIC,anon,authenticated;
GRANT EXECUTE ON FUNCTION public.get_financeiro(text,text,date,date),
  public.salvar_despesa(text,text,text,text,jsonb) TO anon;
NOTIFY pgrst,'reload schema';
