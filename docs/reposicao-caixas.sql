-- 1.1.21. Aplicar após monitor-caixas.sql. Não altera o protocolo de envio de saldos.
-- As versões antigas continuam lendo quantity. NULL preserva contagens e ajustes históricos.
ALTER TABLE public."OwnerStockAdjustment"
  ADD COLUMN IF NOT EXISTS "quantityAdded" double precision;

CREATE OR REPLACE FUNCTION public.somar_estoque_loja(
  p_email TEXT, p_password TEXT, p_store_id TEXT, p_items JSONB
)
RETURNS JSONB LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, pg_temp AS $$
DECLARE
  v_user_id TEXT; v_tenant TEXT; v_role TEXT; v_item JSONB;
  v_delta DOUBLE PRECISION; v_after DOUBLE PRECISION; v_items JSONB := '[]'::jsonb;
BEGIN
  SELECT u.id, u."tenantId", u.role INTO v_user_id, v_tenant, v_role
    FROM "User" u JOIN "Tenant" t ON t.id = u."tenantId" AND t.active = true
   WHERE u.email = p_email AND u.active = true
     AND CASE WHEN u.password LIKE '$2a$%' OR u.password LIKE '$2b$%' OR u.password LIKE '$2y$%'
       THEN u.password = extensions.crypt(p_password, u.password)
       ELSE u.password = p_password END
   LIMIT 1;
  IF v_user_id IS NULL THEN RETURN jsonb_build_object('error', 'invalid_credentials'); END IF;
  IF v_role IS DISTINCT FROM 'DONO' THEN RETURN jsonb_build_object('error', 'forbidden'); END IF;
  IF NOT EXISTS (SELECT 1 FROM "Store" WHERE id = p_store_id AND "tenantId" = v_tenant AND active = true) THEN
    RETURN jsonb_build_object('error', 'store_not_found');
  END IF;
  IF p_items IS NULL OR jsonb_typeof(p_items) <> 'array' THEN
    RETURN jsonb_build_object('error', 'invalid_payload');
  END IF;
  IF jsonb_array_length(p_items) = 0 OR EXISTS (
    SELECT 1 FROM jsonb_array_elements(p_items) i GROUP BY i->>'productId' HAVING count(*) > 1
  ) THEN RETURN jsonb_build_object('error', 'invalid_payload'); END IF;

  -- Valida o lote inteiro antes de gravar para nunca retornar erro apos aplicar parte.
  FOR v_item IN SELECT value FROM jsonb_array_elements(p_items) LOOP
    IF NOT EXISTS (SELECT 1 FROM "Product" WHERE id = v_item->>'productId' AND "tenantId" = v_tenant AND active = true) THEN
      RETURN jsonb_build_object('error', 'product_not_found');
    END IF;
    IF jsonb_typeof(v_item->'quantity') IS DISTINCT FROM 'number' THEN
      RETURN jsonb_build_object('error', 'invalid_quantity');
    END IF;
    IF (v_item->>'quantity')::numeric < 0 OR (v_item->>'quantity')::numeric > 1.7976931348623157e308::numeric THEN
      RETURN jsonb_build_object('error', 'invalid_quantity');
    END IF;
  END LOOP;

  FOR v_item IN SELECT value FROM jsonb_array_elements(p_items) ORDER BY value->>'productId' LOOP
    v_delta := (v_item->>'quantity')::double precision;
    INSERT INTO "StoreProduct" AS stock (id, "productId", "storeId", quantity, "minStock", "updatedAt")
    VALUES (gen_random_uuid()::text, v_item->>'productId', p_store_id, v_delta, 0, clock_timestamp())
    ON CONFLICT ("storeId", "productId") DO UPDATE
      SET quantity = stock.quantity + excluded.quantity, "updatedAt" = clock_timestamp()
    RETURNING quantity INTO v_after;

    IF v_delta > 0 THEN
      INSERT INTO "StockMovement" (id,"productId","storeId","userId","tenantId",type,quantity,reason,"createdAt","isSynced","balanceBefore","balanceAfter")
      VALUES (gen_random_uuid()::text, v_item->>'productId', p_store_id, v_user_id, v_tenant,
        'ENTRADA', v_delta, 'REPOSICAO', clock_timestamp(), true, v_after - v_delta, v_after);
    END IF;
    INSERT INTO "OwnerStockAdjustment" (id,"tenantId","storeId","productId",quantity,"minStock","createdBy","createdAt","quantityAdded")
    VALUES (gen_random_uuid()::text, v_tenant, p_store_id, v_item->>'productId', v_after, NULL, v_user_id, clock_timestamp(), v_delta);
    v_items := v_items || jsonb_build_array(jsonb_build_object('productId', v_item->>'productId', 'quantity', v_after));
  END LOOP;
  RETURN jsonb_build_object('success', true, 'items', v_items);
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

CREATE OR REPLACE FUNCTION public.excluir_produto(p_email TEXT, p_password TEXT, p_product_id TEXT)
RETURNS JSON LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, pg_temp AS $$
DECLARE
  v_user_id TEXT; v_tenant TEXT; v_role TEXT; v_tipo TEXT;
BEGIN
  SELECT u.id, u."tenantId", u.role INTO v_user_id, v_tenant, v_role
    FROM "User" u JOIN "Tenant" t ON t.id = u."tenantId" AND t.active = true
   WHERE u.email = p_email AND u.active = true
     AND CASE WHEN u.password LIKE '$2a$%' OR u.password LIKE '$2b$%' OR u.password LIKE '$2y$%'
       THEN u.password = extensions.crypt(p_password, u.password)
       ELSE u.password = p_password END
   LIMIT 1;
  IF v_user_id IS NULL THEN RETURN json_build_object('error', 'invalid_credentials'); END IF;
  IF v_role IS DISTINCT FROM 'DONO' THEN RETURN json_build_object('error', 'forbidden'); END IF;

  SELECT type INTO v_tipo FROM "Product" WHERE id = p_product_id AND "tenantId" = v_tenant FOR UPDATE;
  IF NOT FOUND THEN RETURN json_build_object('error', 'not_found'); END IF;
  IF v_tipo = 'PAO_FRANCES' THEN RETURN json_build_object('error', 'protected_product'); END IF;
  UPDATE "Product" SET active = false, "updatedAt" = now()
   WHERE id = p_product_id AND "tenantId" = v_tenant;
  RETURN json_build_object('success', true);
END;
$$;

REVOKE ALL ON FUNCTION public.somar_estoque_loja(text,text,text,jsonb), public.pull_cadastros(text),
  public.excluir_produto(text,text,text) FROM PUBLIC, authenticated;
GRANT EXECUTE ON FUNCTION public.somar_estoque_loja(text,text,text,jsonb), public.pull_cadastros(text),
  public.excluir_produto(text,text,text) TO anon;
