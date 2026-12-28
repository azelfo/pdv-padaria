-- Migração independente do protocolo de estoque. Não preencher horários históricos por estimativa.
CREATE TABLE IF NOT EXISTS public.monitor_caixa (
  loja text NOT NULL REFERENCES public."Store"(id) ON DELETE CASCADE,
  chave text NOT NULL,
  terminal text NOT NULL,
  versao text NOT NULL,
  contato timestamptz NOT NULL,
  sucesso timestamptz,
  vendas integer CHECK (vendas >= 0),
  movimentos integer CHECK (movimentos >= 0),
  erro text CHECK (erro IN ('vendas','cadastros','estoque','local')),
  ultima_venda_local timestamp,
  PRIMARY KEY (loja, chave)
);
ALTER TABLE public.monitor_caixa ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON public.monitor_caixa FROM PUBLIC, anon, authenticated;

CREATE OR REPLACE FUNCTION public.informar_caixa(p_token text, p_dados jsonb)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  v_loja text := public.loja_do_token(p_token);
  v_chave text;
  v_terminal text := left(trim(p_dados->>'terminal'), 100);
  v_versao text := p_dados->>'versao';
  v_erro text := p_dados->>'erro';
  v_vendas integer;
  v_movimentos integer;
  v_ultima timestamp;
  v_agora timestamptz := clock_timestamp();
BEGIN
  IF v_loja IS NULL OR NOT EXISTS (SELECT 1 FROM public."Store" s JOIN public."Tenant" t
       ON t.id=s."tenantId" AND t.active WHERE s.id=v_loja AND s.active)
  THEN RETURN jsonb_build_object('error','invalid_token'); END IF;
  v_vendas := (p_dados->>'vendas')::integer;
  v_movimentos := (p_dados->>'movimentos')::integer;
  v_ultima := (p_dados->>'ultimaVendaLocal')::timestamp;
  IF coalesce(v_terminal,'') = '' OR jsonb_typeof(p_dados->'terminal') <> 'string'
     OR coalesce(v_versao,'') !~ '^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$'
     OR (v_vendas IS NOT NULL AND jsonb_typeof(p_dados->'vendas') <> 'number')
     OR (v_movimentos IS NOT NULL AND jsonb_typeof(p_dados->'movimentos') <> 'number')
     OR v_erro NOT IN ('vendas','cadastros','estoque','local')
     OR v_vendas < 0 OR v_movimentos < 0 OR NOT isfinite(v_ultima)
     OR (v_erro IS DISTINCT FROM 'local' AND (v_vendas IS NULL OR v_movimentos IS NULL))
  THEN RETURN jsonb_build_object('error','invalid_data'); END IF;

  -- Somente o identificador já autenticado. Nunca persistir o segredo ou confiar na loja do corpo.
  IF position('.' in p_token) > 0 THEN
    v_chave := 'caixa:' || split_part(p_token,'.',1);
  ELSE
    v_chave := 'legado:' || v_terminal;
  END IF;
  INSERT INTO public.monitor_caixa AS m
    (loja,chave,terminal,versao,contato,sucesso,vendas,movimentos,erro,ultima_venda_local)
  VALUES (v_loja,v_chave,v_terminal,v_versao,v_agora,
          CASE WHEN v_erro IS NULL AND v_vendas=0 AND v_movimentos=0 THEN v_agora END,
          v_vendas,v_movimentos,v_erro,v_ultima)
  ON CONFLICT (loja,chave) DO UPDATE SET
    terminal=excluded.terminal, versao=excluded.versao, contato=excluded.contato,
    sucesso=coalesce(excluded.sucesso,m.sucesso), vendas=excluded.vendas,
    movimentos=excluded.movimentos, erro=excluded.erro,
    ultima_venda_local=CASE WHEN excluded.erro='local' OR NOT (p_dados ? 'ultimaVendaLocal')
                            THEN m.ultima_venda_local ELSE excluded.ultima_venda_local END
  WHERE m.contato <= excluded.contato;
  RETURN jsonb_build_object('ok',true);
EXCEPTION WHEN data_exception THEN
  RETURN jsonb_build_object('error','invalid_data');
END;
$$;

CREATE OR REPLACE FUNCTION public.get_monitor_caixas(p_email text, p_password text)
RETURNS jsonb LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  v_rede text;
BEGIN
  SELECT u."tenantId" INTO v_rede
    FROM public."User" u JOIN public."Tenant" t ON t.id = u."tenantId" AND t.active
   WHERE u.email = p_email AND u.active AND u.role='DONO'
     AND u.password = extensions.crypt(p_password,u.password)
   LIMIT 1;
  IF v_rede IS NULL THEN RETURN jsonb_build_object('error','forbidden'); END IF;

  RETURN (
    WITH lojas AS (
      SELECT id,name FROM public."Store" WHERE active AND "tenantId"=v_rede
    ), terminais AS (
      SELECT c."storeId" loja, 'caixa:' || c.id chave, c.terminal
        FROM public.caixa_token c JOIN lojas l ON l.id=c."storeId"
       WHERE c."tenantId"=v_rede AND c."revokedAt" IS NULL
      UNION ALL
      SELECT m.loja,m.chave,m.terminal FROM public.monitor_caixa m JOIN lojas l ON l.id=m.loja
       WHERE m.chave LIKE 'legado:%'
    )
    SELECT jsonb_build_object('agora',now(),'lojas',coalesce(jsonb_agg(jsonb_build_object(
      'nome',l.name,'ultimaVenda',v."saleDate",'totalCentavos',v.total,
      'caixas',coalesce((
        SELECT jsonb_agg(jsonb_build_object(
          'terminal',coalesce(m.terminal,nullif(c.terminal,''),'Caixa'),
          'versao',m.versao,'contato',m.contato,'sucesso',m.sucesso,
          'vendas',m.vendas,'movimentos',m.movimentos,'erro',m.erro,
          'ultimaVendaLocal',m.ultima_venda_local
        ) ORDER BY m.contato DESC NULLS LAST,c.terminal,c.chave)
        FROM terminais c LEFT JOIN public.monitor_caixa m USING (loja,chave)
        WHERE c.loja=l.id
      ),'[]'::jsonb)
    ) ORDER BY l.name,l.id),'[]'::jsonb))
    FROM lojas l LEFT JOIN LATERAL (
      SELECT s."saleDate",s.total FROM public."Sale" s
       WHERE s."tenantId"=v_rede AND s."storeId"=l.id AND s."paymentStatus"='APROVADO'
       ORDER BY s."saleDate" DESC,s.id DESC LIMIT 1
    ) v ON true
  );
END;
$$;

REVOKE ALL ON FUNCTION public.informar_caixa(text,jsonb) FROM PUBLIC, authenticated;
REVOKE ALL ON FUNCTION public.get_monitor_caixas(text,text) FROM PUBLIC, authenticated;
GRANT EXECUTE ON FUNCTION public.informar_caixa(text,jsonb) TO anon;
GRANT EXECUTE ON FUNCTION public.get_monitor_caixas(text,text) TO anon;

-- Reutiliza o recorte autorizado da RPC existente. Uma revisão só vale para esse pacote.
CREATE OR REPLACE FUNCTION public.pull_cadastros_condicional(p_token text, p_revisao text)
RETURNS jsonb LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = '' AS $$
DECLARE
  dados jsonb := public.pull_cadastros(p_token);
  revisao text;
BEGIN
  IF dados IS NULL OR dados ? 'error' THEN RETURN dados; END IF;
  revisao := encode(sha256(convert_to(dados::text,'UTF8')),'hex');
  IF p_revisao = revisao THEN
    RETURN jsonb_build_object('storeId',dados->'storeId','tenantId',dados->'tenantId',
                              'revisao',revisao,'semAlteracao',true);
  END IF;
  RETURN dados || jsonb_build_object('revisao',revisao);
END;
$$;
REVOKE ALL ON FUNCTION public.pull_cadastros_condicional(text,text) FROM PUBLIC, authenticated;
GRANT EXECUTE ON FUNCTION public.pull_cadastros_condicional(text,text) TO anon;

-- Os aplicativos antigos ainda enviam o estado da fila local. O recebimento é do servidor.
CREATE OR REPLACE FUNCTION public.marcar_recebimento_pdv()
RETURNS trigger LANGUAGE plpgsql SET search_path = '' AS $$
BEGIN
  NEW."isSynced" := true;
  NEW."syncedAt" := CASE WHEN TG_OP = 'UPDATE' AND OLD."syncedAt" IS NOT NULL
                        THEN OLD."syncedAt" ELSE clock_timestamp() AT TIME ZONE 'UTC' END;
  RETURN NEW;
END;
$$;
REVOKE ALL ON FUNCTION public.marcar_recebimento_pdv() FROM PUBLIC, anon, authenticated;
CREATE OR REPLACE TRIGGER marcar_recebimento_venda
  BEFORE INSERT OR UPDATE OF "isSynced","syncedAt" ON public."Sale"
  FOR EACH ROW EXECUTE FUNCTION public.marcar_recebimento_pdv();
CREATE OR REPLACE TRIGGER marcar_recebimento_movimento
  BEFORE INSERT OR UPDATE OF "isSynced","syncedAt" ON public."StockMovement"
  FOR EACH ROW EXECUTE FUNCTION public.marcar_recebimento_pdv();
