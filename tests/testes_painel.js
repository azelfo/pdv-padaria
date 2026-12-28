// Sem rede/dependencias: executa o JavaScript publicado com DOM e fetch controlados.
// node tests/testes_painel.js
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const root = path.resolve(__dirname, '..');
const html = fs.readFileSync(path.join(root, 'docs/index.html'), 'utf8');
const elements = new Map();
function el(id) {
  if (!elements.has(id)) elements.set(id, {
    value: '', innerHTML: '', textContent: '', dataset: {}, disabled: false,
    classList: { values:new Set(), add(c){this.values.add(c)}, remove(c){this.values.delete(c)}, contains(c){return this.values.has(c)} },
    focus() {}
  });
  return elements.get(id);
}
let input = { value: '25', focus() {} };
let timerCaixas;
const eventos = {};
const context = vm.createContext({
  document: { getElementById: el, querySelectorAll: () => [],
    addEventListener: (name,fn) => eventos[name] = fn,
    querySelector: () => ({ querySelector: () => input, dataset: {} }) },
  navigator: {}, window: {}, confirm: () => true, setTimeout: () => 0,
  clearTimeout(){}, AbortController, setInterval: (fn,ms) => {assert.equal(ms,60000);timerCaixas=fn}
});
vm.runInContext(html.match(/<script>([\s\S]*?)<\/script>/)[1], context);
const run = code => vm.runInContext(code, context);
const reply = (body, ok = true) => {
  context.fetch = async () => ({ ok, status: ok ? 200 : 400, json: async () => body });
};
const button = () => ({ dataset: { i: '0' }, disabled: false, textContent: '' });
function stock() {
  run("window._estqProds=[{productId:'p',nome:'Produto',quantidade:0,minimo:0,situacao:'ACABOU',jaLancado:true}]");
  el('estqLoja').value = 'A';
  el('estqCard').dataset.storeId = 'A';
  context.btn = button();
}

async function main() {
  reply({ code: '23505', message: 'Falha de integridade' }, false);
  assert.equal((await run("rpc('teste',{})")).error, 'Falha de integridade');
  context.fetch = async () => { throw new Error('offline'); };
  assert.match((await run("rpc('teste',{})")).error, /Recarregue/);
  context.fetch = async () => ({ ok: true, json: async () => { throw new Error('JSON'); } });
  assert.ok((await run("rpc('teste',{})")).error);
  for (const bad of [null, [], 'ok']) {
    reply(bad);
    assert.ok((await run("rpc('teste',{})")).error);
  }

  for (const response of [{ code: '23505', message: 'Falha' }, { error: 'forbidden' }, {}]) {
    stock(); reply(response, !response.code);
    await run('salvarItem(btn)');
    assert.equal(context.window._estqProds[0].quantidade, 0);
    assert.equal(context.btn.disabled, false);
    await run('excluirItem(btn)');
    assert.equal(context.window._estqProds.length, 1);
    assert.equal(context.btn.disabled, false);
  }
  stock(); context.fetch = async () => { throw new Error('offline'); };
  await run('salvarItem(btn)');
  assert.equal(context.btn.disabled, false);
  assert.equal(context.window._estqProds[0].quantidade, 0);
  await run('excluirItem(btn)');
  assert.equal(context.btn.disabled, false);
  assert.equal(context.window._estqProds.length, 1);

  stock(); reply({ success: true, nova_quantidade: 25 });
  await run('salvarItem(btn)');
  assert.equal(context.window._estqProds[0].quantidade, 25);
  assert.equal(run('situacaoDe(window._estqProds[0])'), 'OK');
  assert.match(el('estqResumo').innerHTML, /1 com estoque/);
  input.value = '0';
  reply({ success: true, nova_quantidade: 0 });
  await run('salvarItem(btn)');
  assert.equal(run('situacaoDe(window._estqProds[0])'), 'ACABOU');
  input.value = '25';

  const nome = 'Pão <especial> "A&B"';
  const escapado = 'Pão &lt;especial&gt; &quot;A&amp;B&quot;';
  const loja = { nome, storeId:'loja"1' };
  context.renderDash({ rede:{}, lojas:[loja], top_produtos:[{nome}] });
  for (const id of ['estqLoja','vendaLoja','paoLoja']){
    context.preencherSeletorLojas(id);
    assert.ok(el(id).innerHTML.includes(escapado));
    assert.match(el(id).innerHTML, /value="loja&quot;1"/);
  }
  for (const id of ['lojas','top']) assert.ok(el(id).innerHTML.includes(escapado));
  stock();
  Object.assign(context.window._estqProds[0], {nome,tipo:'PAO_FRANCES',unitMeasure:'UN'});
  run('renderEstoque()');
  assert.ok(el('estqCard').innerHTML.includes(escapado));
  assert.match(el('estqCard').innerHTML,/disabled title="Pão protegido/);
  assert.doesNotMatch(el('estqCard').innerHTML,/excluirItem/);
  let chamadas = 0;
  context.fetch = async () => { chamadas++; return {ok:true,json:async()=>({success:true})}; };
  await run('excluirItem(btn)');
  assert.equal(chamadas,0);
  assert.equal(context.window._estqProds.length,1);

  context.window._estqCategorias = [{id:'c"1',nome:'Produção '+nome}];
  run('abrirNovoProduto()');
  assert.match(el('prodCategoria').innerHTML,/value="c&quot;1"/);
  assert.ok(el('prodCategoria').innerHTML.includes(escapado));
  assert.equal(el('prodTipo').value,'NORMAL');
  el('prodNome').value = 'Produto novo';
  el('prodCategoria').value = 'c"1';
  el('prodUnidade').value = 'UN'; el('prodBarras').value = '789';
  el('prodTipo').value = 'inválido';
  await run('salvarNovoProduto()');
  assert.equal(chamadas,0);
  const opcoes = html.match(/<select id="prodTipo">([\s\S]*?)<\/select>/)[1];
  for (const tipo of ['NORMAL','PRODUCAO','PAO_FRANCES']){
    assert.ok(opcoes.includes('value="'+tipo+'"'));
    el('prodTipo').value = tipo;
    let pedido;
    context.fetch = async (url,req) => {
      pedido = JSON.parse(req.body);
      return {ok:true,json:async()=>({})};
    };
    await run('salvarNovoProduto()');
    assert.equal(pedido.p_tipo,tipo);
    assert.equal(pedido.p_categoria_id,'c"1');
    assert.match(el('prodErr').textContent,/não confirmou/);
  }
  reply({ code: '23505', message: 'Cadastro recusado' }, false);
  await run('salvarNovoProduto()');
  assert.equal(el('prodSalvar').disabled, false);
  assert.equal(el('prodErr').textContent, 'Cadastro recusado');
  context.fetch = async () => { throw new Error('offline'); };
  await run('salvarNovoProduto()');
  assert.equal(el('prodSalvar').disabled, false);
  await run('gerarCodigoInterno()');
  assert.equal(el('prodGerarCodigo').disabled, false);

  const pending = [];
  context.fetch = () => new Promise(resolve => pending.push(resolve));
  el('estqLoja').value = 'A'; const a = run('carregarEstoque()');
  el('estqLoja').value = 'B'; const b = run('carregarEstoque()');
  assert.equal(context.window._estqProds, null);
  pending[1]({ ok: true, json: async () => ({ produtos: [{ nome: 'B', quantidade: 5 }] }) });
  await b;
  pending[0]({ ok: true, json: async () => ({ produtos: [{ nome: 'A', quantidade: 2 }] }) });
  await a;
  assert.equal(el('estqCard').dataset.storeId, 'B');
  assert.equal(context.window._estqProds[0].nome, 'B');
  el('estqLoja').value = '';
  await run('carregarEstoque()');
  assert.equal(context.window._estqProds, null);
  assert.equal(el('estqCard').dataset.storeId, undefined);

  const vendas = Array.from({ length: 500 }, (_, i) => ({ id: String(i), status: 'APROVADO', total_centavos: 1000 }));
  reply({ vendas, resumo: { vendas_qtd: 501, faturamento_centavos: 501000, total_registros: 501 } });
  await run('carregarVendas()');
  assert.match(el('vendaResumo').innerHTML, /5\.010,00/);
  assert.match(el('vendaResumo').innerHTML, />501</);
  assert.match(el('vendaLista').innerHTML, /500 vendas mais recentes/);
  reply({ vendas }); await run('carregarVendas()');
  assert.match(el('vendaResumo').innerHTML, /nesta lista/);
  assert.match(el('vendaLista').innerHTML, /valores acima são parciais/);

  const atrasadas = [];
  context.fetch = () => new Promise(resolve => atrasadas.push(resolve));
  const responder = (i, body) => atrasadas[i]({ ok: true, json: async () => body });
  el('vendaLoja').value = 'A'; const vendasA = run('carregarVendas()');
  el('vendaLoja').value = 'B'; const vendasB = run('carregarVendas()');
  responder(1, { vendas: [{ id: 'B', status: 'APROVADO', total_centavos: 200 }] });
  await vendasB;
  responder(0, { vendas: [{ id: 'A', status: 'APROVADO', total_centavos: 100 }] });
  await vendasA;
  assert.equal(context.window._vendas[0].id, 'B');
  assert.match(el('vendaResumo').innerHTML, /2,00/);

  el('paoLoja').value = 'A'; const paoA = run('carregarPao()');
  el('paoLoja').value = 'B'; const paoB = run('carregarPao()');
  responder(3, { linhas: [{ produto: 'Pao loja B', loja: 'B', receitaNoDia: 200 }] });
  await paoB;
  responder(2, { error: 'Resposta antiga da loja A' });
  await paoA;
  assert.match(el('paoLista').innerHTML, /Pao loja B/);
  assert.match(el('paoResumo').innerHTML, /2,00/);
  assert.match(el('paoResumo').innerHTML, /Sem base/);
  assert.match(el('paoLista').innerHTML, /<span>Base<\/span><b>—<\/b>/);

  const detalheA = run("abrirVendaDetalhe('A')");
  run('fecharVendaModal()');
  const detalheB = run("abrirVendaDetalhe('B')");
  responder(5, { loja: 'Loja B', itens: [], total_centavos: 200 });
  await detalheB;
  responder(4, { loja: 'Loja A', itens: [], total_centavos: 100 });
  await detalheA;
  assert.match(el('vendaModalBody').innerHTML, /Loja B/);
  assert.doesNotMatch(el('vendaModalBody').innerHTML, /Loja A/);

  reply({linhas:[{produto:nome,loja:nome,baseEm:'2026-12-28T08:00:00',base:30,
    vendido:10,esperado:20,saldoAtual:18,diferenca:-2,valorDiferenca:-100,receitaNoDia:500}]});
  await run('carregarPao()');
  assert.match(el('paoLista').innerHTML,/2 abaixo/);
  assert.match(el('paoLista').innerHTML,/<span>No sistema<\/span><b>18<\/b>/);
  assert.doesNotMatch(el('paoLista').innerHTML,/Enviado|No balcão|Faltou|<especial>/);
  assert.match(el('paoResumo').innerHTML,/Estimativa de .*1,00/);
  el('vendaLoja').value = '';
  reply({vendas:[{id:'id"1',loja:nome,status:'APROVADO',total_centavos:500}]});
  await run('carregarVendas()');
  assert.match(el('vendaLista').innerHTML,/data-venda="id&quot;1"/);
  reply({loja:nome,itens:[{nome}],total_centavos:500});
  await run("abrirVendaDetalhe('A')");
  for(const id of ['paoLista','vendaLista','vendaModalBody']){
    assert.ok(el(id).innerHTML.includes(escapado));
    assert.doesNotMatch(el(id).innerHTML,/<especial>/);
  }

  const agora = '2026-12-28T20:00:00Z';
  const caixa = { terminal:'<img onerror=alert(1)>', versao:'1.1.19', vendas:0, movimentos:0,
    sucesso:agora, contato:agora, ultimaVendaLocal:'2026-12-28T16:59:59' };
  const monitor = { agora, lojas:[
    {nome:'A & B', ultimaVenda:'2026-12-28T16:59:59', totalCentavos:1234, caixas:[]},
    {nome:'Loja teste',caixas:[caixa,{...caixa, movimentos:2},{...caixa,erro:'estoque'},
      {...caixa,contato:null, vendas:null, movimentos:null}]}
  ]};
  for(const [segundos,estado] of [[180,'Em dia'],[181,'Atrasado'],[600,'Atrasado'],[601,'Sem sinal']]){
    const contato = new Date(Date.parse(agora)-segundos*1000).toISOString();
    assert.equal(context.estadoCaixa({...caixa,contato,sucesso:contato},Date.parse(agora))[0],estado);
  }
  assert.equal(context.estadoCaixa({...caixa,sucesso:null},Date.parse(agora))[0],'Sem confirmação');
  assert.equal(context.estadoCaixa({...caixa,vendas:null},Date.parse(agora))[0],'Sem confirmação');
  const filaCaixas = [];
  context.fetch = (url,req) => new Promise(resolve => filaCaixas.push({resolve,url,req}));
  await timerCaixas();
  el('tab-caixas').classList.add('on');
  context.document.hidden = true;
  await timerCaixas();
  assert.equal(filaCaixas.length,0);
  context.document.hidden = false;
  const leitura = eventos.visibilitychange();
  await timerCaixas();
  await el('caixasReload').onclick();
  assert.equal(filaCaixas.length,1);
  assert.match(filaCaixas[0].url,/\/rpc\/get_monitor_caixas$/);
  assert.deepEqual(Object.keys(JSON.parse(filaCaixas[0].req.body)),['p_email','p_password']);
  filaCaixas[0].resolve({ok:true,json:async()=>monitor});
  await leitura;
  const lista = el('caixasLista').innerHTML;
  assert.match(lista,/A &amp; B/);
  assert.doesNotMatch(lista,/<img/);
  assert.match(lista,/16:59:59/);
  assert.match(lista,/17:00:00/);
  assert.match(lista,/12,34/);
  assert.match(lista,/Sem monitoramento/);
  assert.match(lista,/Em dia/);
  assert.match(lista,/Pendências/);
  assert.match(lista,/Falha ao enviar o estoque/);
  assert.match(lista,/Mais de um caixa/);
  reply({error:'forbidden'});
  await timerCaixas();
  assert.match(el('caixasLista').innerHTML,/indisponível/);
  assert.doesNotMatch(el('caixasLista').innerHTML,/Em dia/);
  assert.equal(el('caixasReload').disabled,false);
  context.fetch = () => new Promise(resolve => atrasadas.push(resolve));
  const vendasLogout = run('carregarVendas()');
  const paoLogout = run('carregarPao()');
  const detalheLogout = run("abrirVendaDetalhe('A')");
  const caixasLogout = timerCaixas();
  el('sairBtn').onclick();
  responder(6, { vendas: [{ id: 'A', total_centavos: 100 }] });
  responder(7, { linhas: [{ produto: 'Pao loja A', loja: 'A' }] });
  responder(8, { loja: 'Loja A', itens: [], total_centavos: 100 });
  responder(9,monitor);
  await Promise.all([vendasLogout, paoLogout, detalheLogout, caixasLogout]);
  await timerCaixas();
  assert.equal(atrasadas.length,10);
  assert.equal(context.window._vendas.length, 0);
  for (const id of ['vendaLista', 'vendaResumo', 'paoLista', 'paoResumo', 'vendaModalBody','caixasLista'])
    assert.equal(el(id).innerHTML, '', 'Logout descarta resposta antiga: ' + id);

  const events = {};
  const sw = fs.readFileSync(path.join(root, 'docs/sw.js'), 'utf8');
  vm.runInNewContext(sw, { URL, self: {
    location: { origin: 'https://padaria.example' }, addEventListener: (name, fn) => events[name] = fn
  }, caches: { match: async () => ({ cached: true }) }, fetch: async () => ({ status: 200 }) });
  for (const url of ['https://raw.githubusercontent.com/owner/repo/main/docs/version.json',
    'https://padaria.example/docs/version.json', 'https://padaria.example/docs/baixar.html',
    'https://database.supabase.co/rest/v1/Product']) {
    events.fetch({ request: { method: 'GET', url }, respondWith: () => assert.fail('Versao/API nao pode usar cache do SW') });
  }
  let intercepted = false;
  events.fetch({ request: { method: 'GET', url: 'https://padaria.example/docs/index.html' },
    respondWith: () => { intercepted = true; } });
  assert.ok(intercepted);
  console.log('Painel: respostas, estoque, tipo e proteção de pão, nomes, conferência, lojas, caixas, totais e cache OK.');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
