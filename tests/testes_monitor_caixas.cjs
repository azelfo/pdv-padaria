// PostgreSQL em memória, sem conexão a servidores ou leitura do .env.
// PowerShell, na raiz:
// $dir = Join-Path $env:TEMP ("pdv-sql-" + [guid]::NewGuid())
// npm install --prefix $dir --no-save --ignore-scripts @electric-sql/pglite@0.6.4
// node tests/testes_monitor_caixas.cjs $dir
const {readFileSync} = require('node:fs');
const {resolve} = require('node:path');
const {createRequire} = require('node:module');
const local = createRequire(resolve(process.argv[2] || __dirname, 'test.cjs'));
const {PGlite} = local('@electric-sql/pglite');
const {pgcrypto} = local('@electric-sql/pglite/contrib/pgcrypto');
const sql = file => readFileSync(resolve(__dirname, file), 'utf8');

async function main() {
  const [setup, testes, testesReposicao] = sql('testes_monitor_caixas.sql').split(/-- APLICAR (?:MIGRACAO|REPOSICAO)/);
  const identidade = sql('../docs/supabase_rpcs.sql').match(
    /CREATE OR REPLACE FUNCTION public\.loja_do_token\([\s\S]*?\n\$\$;/
  );
  if (!identidade || !testes || !testesReposicao) throw new Error('Fixture ou função de identidade ausente');
  const migracao = sql('../docs/monitor-caixas.sql');
  const db = new PGlite({extensions:{pgcrypto}});
  try {
    await db.exec(setup);
    await db.exec(identidade[0]);
    await db.exec(migracao);
    await db.exec(migracao); // a reaplicação precisa preservar os dados anteriores
    await db.exec(testes);
    console.log('OK: monitor, autorização, isolamento, pendências, recebimento e atualização condicional.');
    const reposicao = sql('../docs/reposicao-caixas.sql');
    await db.exec(reposicao);
    await db.exec(reposicao);
    await db.exec(testesReposicao);
    console.log('OK: reposição, saldos anteriores, isolamento por loja e rede, permissões e proteção de pão.');
    const [base, casos] = sql('testes_producao.sql').split('-- APLICAR PRODUCAO');
    const producao = sql('../docs/producao.sql');
    await db.exec(base);
    await db.exec(producao);
    await db.exec(producao);
    await db.exec(casos);
    console.log('OK: produção, mestre, distribuição entre lojas, repetição e conflito de saldo.');
    const [lojas, conferencia] = sql('testes_conferencia.sql').split('-- APLICAR CONFERENCIA');
    const migracaoConferencia = sql('../docs/conferencia.sql');
    await db.exec(lojas);
    await db.exec(migracaoConferencia);
    await db.exec(migracaoConferencia);
    await db.exec(conferencia);
    console.log('OK: conferência por loja e data, perdas, contagem física, permissões, estoque e sincronização.');
    const [precos, custos] = sql('testes_custos.sql').split('-- APLICAR CUSTOS');
    const migracaoCustos = sql('../docs/custos.sql');
    await db.exec(precos);
    await db.exec(migracaoCustos);
    await db.exec(migracaoCustos);
    await db.exec(custos);
    console.log('OK: fichas técnicas, versões, consumo teórico e rentabilidade por produto e loja.');
    const [vendas, financeiro] = sql('testes_financeiro.sql').split('-- APLICAR FINANCEIRO');
    const migracaoFinanceiro = sql('../docs/financeiro.sql');
    await db.exec(vendas);
    await db.exec(migracaoFinanceiro);
    await db.exec(migracaoFinanceiro);
    await db.exec(financeiro);
    console.log('OK: DRE por competência, custos históricos, despesas, autorizações e cancelamentos.');
  } finally { await db.close(); }
}
main().catch(e => {
  console.error(e.message, e.detail || '', e.where || '', e.internalQuery || '');
  process.exitCode = 1;
});
