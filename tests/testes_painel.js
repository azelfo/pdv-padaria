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
    classList: { values:new Set(), add(c){this.values.add(c)}, remove(c){this.values.delete(c)},
      contains(c){return this.values.has(c)}, toggle(c,on){if(on) this.add(c); else this.remove(c)} },
    setAttribute(nome,valor){this[nome]=valor}, checkValidity(){return this.value.includes('@')},
    focus() {}
  });
  return elements.get(id);
}
let input = { value: '25', focus() {} };
let timerCaixas;
const eventos = {};
const abas = [...html.matchAll(/class="tab-btn[^"]*" data-tab="(\w+)"/g)].map(([,tab])=>{
  const botao = el('aba'+tab);
  botao.dataset.tab = tab;
  return botao;
});
const context = vm.createContext({
  // Ainda é 31/08 em Brasília, inclusive em celulares com outro fuso.
  Date:class extends Date {constructor(...args){super(...(args.length?args:['2026-09-01T02:13:00Z']))}},
  document: { getElementById: el, querySelectorAll: seletor => seletor==='.tab-btn' ? abas :
      seletor==='.tab-pane' ? [...html.matchAll(/id="(tab-\w+)" class="tab-pane/g)].map(([,id])=>el(id)) : [],
    addEventListener: (name,fn) => eventos[name] = fn,
    querySelector: () => ({ querySelector: () => input, dataset: {} }) },
  navigator: {}, window: {}, confirm: () => true, setTimeout: () => 0, TextEncoder, crypto: require('node:crypto').webcrypto,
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

async function testarVisao(){
  assert.deepEqual(abas.map(b=>b.dataset.tab),['dashboard','vendas','producao','financeiro','estoque','caixas']);
  const p = run('calcPeriodo({dias:7})');
  assert.equal(p.de,'2026-08-25T00:00:00');
  assert.equal(p.ate,'2026-08-31T23:59:59.999999');
  assert.equal(p.exclusivo,'2026-09-01T00:00:00');
  assert.equal(run('calcPeriodo({dias:30}).de'),'2026-08-02T00:00:00');
  assert.equal(run("intervaloFinanceiro(calcPeriodo({dias:'custom',de:'2026-08-01T08:00',ate:'2026-08-02T11:00'}))"),null);
  assert.equal(run("calcPeriodo({dias:'custom',de:'2026-08-01T08:00',ate:'2026-07-02T11:00'})"),null);
  const anterior = context.fetch;
  const fila = [];
  context.fetch = (url,req)=>new Promise(resolve=>fila.push({p:JSON.parse(req.body),resolve}));
  const a = context.carregar(), b = context.carregar();
  assert.equal(fila[0].p.p_to,p.exclusivo);
  const responder = (i,valor)=>fila[i].resolve({ok:true,json:async()=>({
    rede:{faturamento_centavos:valor,vendas_qtd:10,lojas_total:1},lojas:[]})});
  responder(1,2050);
  await b;
  responder(0,1000);
  await a;
  assert.match(el('tFat').textContent,/20,50/);
  const tardia = context.carregar();
  el('sairBtn').onclick();
  responder(2,3410);
  await tardia;
  assert.equal(el('tFat').textContent,'');
  assert.equal(run('resumoAtual'),null);
  context.fetch = anterior;
}

async function testarFinanceiro(){
  const anterior = context.fetch;
  const consultas = [], pedidos = [];
  const dre = {lojaId:'a',loja:'Loja <b>A</b>',bruto:11000,desconto:500,tributos:500,receitaLiquida:10000,
    custoProducao:2000,custoRevenda:1000,perdas:0,lucroBruto:7000,operacionais:200,resultadoOperacional:6800,
    financeiras:300,lucroLiquido:6500,margem:65,despesasTotal:1000,despesasRede:0,porCategoria:[{categoria:'ALUGUEL',valor:200}]};
  const semCusto = {...dre,lojaId:'b',loja:'Loja B',custoRevenda:null,lucroBruto:null,resultadoOperacional:null,lucroLiquido:null,margem:null};
  const dados = {perfil:'DONO',usuarioId:'dono',redeId:'r',hoje:'2026-08-31',
    lojas:[{id:'a',nome:dre.loja,ativa:true},{id:'b',nome:semCusto.loja,ativa:true},{id:'c',nome:'Inativa',ativa:false}],
    categorias:[{id:'ALUGUEL',nome:'Aluguel <b>X</b>',grupo:'OPERACIONAL'}],
    rede:{...semCusto,lojaId:null,loja:'Rede',custoProducao:null,despesasRede:250},
    porLoja:[dre,semCusto,{...dre,lojaId:'c',loja:'Inativa',receitaLiquida:0,margem:null,lucroLiquido:-50}],
    pendencias:[{lojaId:'b',loja:semCusto.loja,produtoId:'i',produto:'Pão <b>B</b>',unidade:'UN',quantidade:8,tipo:'FICHA',receita:123456},
      {lojaId:'b',loja:semCusto.loja,produtoId:'j',produto:'Café',unidade:'KG',quantidade:0.4,tipo:'REVENDA',receita:140}],
    despesas:[{id:'01234567-0000-4000-9000-000000000000',lojaId:null,loja:'Rede',dia:'2026-08-01',categoria:'ALUGUEL',
      descricao:'Central <b>1</b>',valor:250,autor:'Ana <b>A</b>',criadoEm:'2026-08-01T15:00:00Z',cancelada:false}]};
  let salvar = ()=>{throw new Error('resposta perdida')};
  const sucesso = p=>({success:true,acao:p.p_acao,operacao:p.p_operacao,id:p.p_dados.id || p.p_operacao});
  context.fetch = async (url,req)=>{
    const p = JSON.parse(req.body);
    let res;
    if(url.endsWith('/get_financeiro')){
      consultas.push(p);
      res={...dados,inicio:p.p_inicio||'2026-08-01',fim:p.p_fim||dados.hoje};
    }else if(url.endsWith('/salvar_despesa')){
      pedidos.push(p);
      res=await salvar(p);
    }else return anterior(url,req);
    return {ok:true,json:async()=>structuredClone(res)};
  };
  assert.ok(!el('abrirFinanceiro').classList.contains('hidden'));
  const r = {periodo:{p_inicio:dados.hoje,p_fim:dados.hoje},valor:10500,financeiro:dados};
  context.resumoLucro(r);
  assert.equal(el('dashLucro').textContent,'Faltam custos');
  context.resumoLucro({...r,financeiro:{rede:dre}});
  assert.match(el('dashLucro').textContent,/65,00/);
  context.resumoLucro({...r,valor:10499,financeiro:{rede:dre}});
  assert.equal(el('dashLucro').textContent,'—');
  assert.match(el('dashMotivo').textContent,/diferentes/);
  await el('abrirFinanceiro').onclick();
  assert.ok(el('tab-financeiro').classList.contains('on'));
  assert.equal(el('finLucro').textContent,'Pendente');
  assert.match(el('finMargem').textContent,/pendente/);
  assert.match(el('finRateio').textContent,/2,50/);
  assert.match(el('finLojas').innerHTML,/Margem de 65%/);
  assert.match(el('finLojas').innerHTML,/Margem não aplicável/);
  assert.match(el('finOrientacao').innerHTML,/Windows/);
  assert.match(el('finOrientacao').innerHTML,/fichas técnicas/);
  assert.match(el('finPendentesLista').innerHTML,/8 UN/);
  assert.match(el('finPendentesLista').innerHTML,/0,4 KG/);
  assert.doesNotMatch(el('finPendentesLista').innerHTML,/1\.234,56/);
  for(const id of ['finPendentesLista','finLojas','finCategoria','finListaDespesas','finPorCategoria','finDestino'])
    assert.doesNotMatch(el(id).innerHTML,/<b>/);
  assert.doesNotMatch(el('finDestino').innerHTML,/Inativa/);
  el('finLojas').onclick({target:{dataset:{loja:'0'}}});
  assert.match(el('finLucro').textContent,/65,00/);
  assert.match(el('finDemonstrativo').innerHTML,/Resultado operacional/);
  assert.ok(el('finPendencias').classList.contains('hidden'));
  assert.doesNotMatch(el('finListaDespesas').innerHTML,/Central/);
  assert.equal(consultas.length,1);
  for(const [de,ate] of [['2026-05-30','2026-08-31'],['2026-08-01','2026-09-01'],['2026-08-30','2026-08-01']]){
    el('finDe').value=de;
    el('finAte').value=ate;
    await el('finAplicar').onclick();
  }
  assert.equal(consultas.length,1);
  await el('finSete').onclick();
  assert.equal(consultas.at(-1).p_inicio,'2026-08-25');
  assert.equal(consultas.at(-1).p_fim,'2026-08-31');
  el('finIrDespesas').onclick();
  el('finDestino').value='loja:b';
  el('finCategoria').value='ALUGUEL';
  el('finDescricao').value='Conta   local';
  el('finDia').value='2026-07-01';
  for(const v of ['','-1','0','1,001','1000000,01','1e2']){
    el('finValor').value=v;
    await el('finSalvar').onclick();
  }
  el('finValor').value='1.234,56';
  context.confirm=()=>false;
  await el('finSalvar').onclick();
  assert.equal(pedidos.length,0);
  context.confirm=()=>true;
  await Promise.all([el('finSalvar').onclick(),el('finSalvar').onclick()]);
  assert.equal(pedidos.length,1);
  assert.deepEqual(pedidos[0].p_dados,{lojaId:'b',dia:'2026-07-01',categoria:'ALUGUEL',descricao:'Conta local',valor:123456});
  assert.ok(!el('finRepeticao').classList.contains('hidden'));
  salvar=p=>({...sucesso(p),id:'invalido'});
  await el('finRepetir').onclick();
  assert.ok(el('finPainel').disabled);
  salvar=p=>{
    dados.despesas=[{...dados.despesas[0],...p.p_dados,id:p.p_operacao,loja:semCusto.loja}];
    return sucesso(p);
  };
  await el('finRepetir').onclick();
  assert.deepEqual(pedidos[2],pedidos[0]);
  assert.match(el('finStatus').textContent,/1\.234,56/);
  assert.equal(el('finLoja').value,'b');
  assert.equal(consultas.at(-1).p_inicio,'2026-07-01');
  assert.equal(consultas.at(-1).p_fim,'2026-07-01');
  el('finListaDespesas').onclick({target:{dataset:{cancelar:'0'}}});
  el('finMotivo').value='xx';
  await el('finCancelar').onclick();
  assert.equal(pedidos.length,3);
  el('finMotivo').value='Duplicada <b>D</b>';
  salvar=p=>{
    Object.assign(dados.despesas[0],{cancelada:true,canceladaPor:'Dono',canceladaEm:'2026-08-31T15:30:00Z',motivo:p.p_dados.motivo});
    return sucesso(p);
  };
  await el('finCancelar').onclick();
  assert.equal(pedidos.at(-1).p_acao,'CANCELAR');
  assert.equal(pedidos.at(-1).p_dados.id,pedidos[0].p_operacao);
  assert.match(el('finListaDespesas').innerHTML,/Cancelada por Dono/);
  assert.match(el('finListaDespesas').innerHTML,/Duplicada &lt;b&gt;/);
  assert.doesNotMatch(el('finListaDespesas').innerHTML,/data-cancelar/);
  el('finCategoria').value='ALUGUEL';
  el('finDescricao').value='Central';
  el('finDestino').value='rede';
  el('finValor').value='0,29';
  salvar=sucesso;
  await el('finSalvar').onclick();
  assert.equal(pedidos.at(-1).p_dados.lojaId,null);
  assert.equal(pedidos.at(-1).p_dados.valor,29);
  assert.equal(el('finLoja').value,'');
  dados.redeId='outra';
  await el('finAtualizar').onclick();
  assert.ok(el('finPainel').classList.contains('hidden'));
  dados.redeId='r';
  await el('finAtualizar').onclick();
  await el('finVoltar').onclick();
  assert.ok(el('tab-dashboard').classList.contains('on'));
  assert.ok(!el('tab-financeiro').classList.contains('on'));
  await el('abrirFinanceiro').onclick();
  assert.equal(el('finLoja').value,'');
  assert.equal(consultas.at(-1).p_inicio,dados.hoje);
  assert.equal(consultas.at(-1).p_fim,dados.hoje);
  el('finAbaDespesas').onclick();
  let terminar;
  salvar=p=>new Promise(resolve=>{terminar=()=>resolve(sucesso(p))});
  el('finCategoria').value='ALUGUEL';
  el('finDescricao').value='Central';
  el('finDestino').value='rede';
  el('finValor').value='10';
  const tardia=el('finSalvar').onclick();
  el('sairBtn').onclick();
  terminar();
  await tardia;
  for(const nome of ['donoFinanceiro','financeiro','tentativaFin']) assert.equal(run(nome),null);
  assert.equal(el('finStatus').textContent,'');
  assert.equal(el('finListaDespesas').innerHTML,'');
  assert.equal(el('finDescricao').value,'');
  context.fetch=anterior;
}

async function testarCustos(){
  const fetchAnterior = context.fetch;
  const consultas = [], pedidos = [];
  const base = {lojaId:'l',loja:'Loja <b>Norte</b>',produtoId:'p',produto:'Pão <b>P</b>',unidade:'UN',
    produzido:4,vendido:2,perdido:1,receita:1000,custoProducao:500,custoVendido:250,custoPerda:50,lucro:700,
    producaoSemFicha:0,vendaSemFicha:0,perdaSemFicha:0};
  const consumo = {lojaId:'l',produtoId:'p',produto:base.produto,ingredienteId:'i',nome:'Farinha <b>I</b>',unidade:'KG',quantidade:1.125,custo:123};
  const farinha = {id:'i',nome:consumo.nome,unidade:'KG',embalagem:3,preco:29,versao:1};
  const ovo = {id:'o',nome:'Ovo',unidade:'UN',embalagem:3,preco:1,versao:1};
  const produtos = [{id:'p',nome:base.produto,unidade:'UN',precoVenda:500,ficha:null},
    {id:'k',nome:'Bolo',unidade:'KG',precoVenda:1000,ficha:null,versaoFicha:4}];
  const d = {perfil:'DONO',usuarioId:'dono',redeId:'r',origem:{id:'0',nome:'Origem'},hoje:'2026-08-31',
    lojas:[{id:'l',nome:base.loja},{id:'s',nome:'Sul'}],produtos,ingredientes:[],
    resultados:[base,{...base,lojaId:'s',loja:'Sul',unidade:'KG',vendaSemFicha:1,custoVendido:null,lucro:null},
      {...base,produtoId:'k',produto:'Bolo',unidade:'KG',receita:0,lucro:-50,vendido:0,custoVendido:0,producaoSemFicha:4,custoProducao:null}],
    consumo:[consumo,{...consumo,produtoId:'k',produto:'Bolo',quantidade:0.375,custo:77}]};
  let salvar = ()=>{throw new Error('sem conexão')};
  context.fetch = async (url,req)=>{
    const p = JSON.parse(req.body);
    let res;
    if(url.endsWith('/get_custos_producao')){
      consultas.push(p);
      res = {...d,inicio:p.p_inicio || '2026-08-01',fim:p.p_fim || d.hoje};
    }else if(url.endsWith('/salvar_custo_producao')){
      pedidos.push(p);
      res = await salvar(p);
    }else return fetchAnterior(url,req);
    return {ok:true,json:async()=>structuredClone(res)};
  };
  await el('prAbaCustos').onclick();
  assert.ok(!el('ctConteudo').classList.contains('hidden'));
  assert.equal(consultas.length,1);
  el('ctNome').value=farinha.nome;
  el('ctEmbalagem').value='3';
  for(const invalido of ['-1','0','0,001','1e3','1000000,01']){
    el('ctPreco').value=invalido;
    await el('ctSalvarIngrediente').onclick();
  }
  assert.equal(pedidos.length,0);
  el('ctPreco').value='0,29';
  await Promise.all([el('ctSalvarIngrediente').onclick(),el('ctSalvarIngrediente').onclick()]);
  assert.equal(pedidos.length,1);
  assert.deepEqual(pedidos[0].p_dados,{id:null,nome:farinha.nome,unidade:'KG',embalagem:3,preco:29,versao:0});
  assert.ok(!el('ctPendente').classList.contains('hidden'));
  salvar=()=>({success:true,acao:'FICHA',id:'i',versao:1});
  await el('ctRepetir').onclick();
  assert.ok(el('ctIngredientes').disabled);
  salvar=()=>{d.ingredientes=[farinha,ovo];return {success:true,acao:'INGREDIENTE',id:'i',versao:1}};
  await el('ctRepetir').onclick();
  assert.deepEqual(pedidos[2],pedidos[0]);
  assert.ok(el('ctPendente').classList.contains('hidden'));
  el('ctIngrediente').value='i';
  el('ctIngrediente').onchange();
  assert.ok(el('ctNome').disabled && el('ctUnidade').disabled);
  el('ctPreco').value='0.01';
  el('ctNome').value='Alteração indevida';
  salvar = ()=>{farinha.preco=1;farinha.versao=2;return {success:true,acao:'INGREDIENTE',id:'i',versao:2}};
  await el('ctSalvarIngrediente').onclick();
  assert.equal(pedidos.at(-1).p_dados.nome,farinha.nome);
  assert.equal(pedidos.at(-1).p_dados.versao,1);
  el('ctIrFicha').onclick();
  el('ctProdutoFicha').value='p';
  el('ctProdutoFicha').onchange();
  el('ctIng0').value='i';
  el('ctQtd0').value='1';
  el('ctAdicionar').onclick();
  el('ctIng1').value='i';
  el('ctQtd1').value='1';
  el('ctRendimento').value='2';
  el('ctRendimento').oninput();
  assert.match(el('ctCalculo').innerHTML,/única linha/);
  el('ctIng1').value='o';
  el('ctRendimento').value='1,5';
  el('ctRendimento').oninput();
  assert.ok(el('ctSalvarFicha').disabled);
  el('ctRendimento').value='2';
  el('ctRendimento').oninput();
  // Dois ingredientes de 1/3 centavo. O lote arredonda para 1 e o unitário para 0.
  assert.match(el('ctCalculo').innerHTML,/Custo do lote.*0,01/);
  assert.match(el('ctCalculo').innerHTML,/Custo por UN.*Menos de/);
  salvar = ()=>{farinha.versao=3;return {error:'stale_version'}};
  await el('ctSalvarFicha').onclick();
  assert.equal(pedidos.at(-1).p_dados.itens[0].versaoIngrediente,2);
  assert.match(el('ctStatus').textContent,/mudou/);
  el('ctRemover1').onclick();
  assert.equal(run('totalItensCt'),1);
  el('ctProdutoFicha').value='k';
  el('ctProdutoFicha').onchange();
  assert.match(el('ctNovaUnidade').textContent,/Refaça.*KG/);
  el('ctIng0').value='o';
  el('ctQtd0').value='0,25';
  el('ctExtras').value='0,10';
  el('ctRendimento').value='1,25';
  salvar = ()=>{
    produtos[1].versaoFicha=5;
    produtos[1].ficha={versao:5,rendimento:1.25,extras:10,itens:[{ingredienteId:'o',quantidade:0.25}],
      custoLote:10,custoUnitario:8,atualizadoEm:'2026-08-01T12:30:00Z'};
    return {success:true,acao:'FICHA',id:'k',versao:5};
  };
  await el('ctSalvarFicha').onclick();
  assert.deepEqual(pedidos.at(-1).p_dados,{produtoId:'k',unidade:'KG',versao:4,rendimento:1.25,extras:10,
    itens:[{ingredienteId:'o',quantidade:0.25,versaoIngrediente:1}]});
  assert.ok(el('ctNovaUnidade').classList.contains('hidden'));
  assert.match(el('ctVigencia').textContent,/09:30/);
  assert.match(el('ctCalculo').innerHTML,/Custo por KG.*0,08/);
  assert.equal(el('ctQtd0').value,'0,25');
  el('ctAbaResultado').onclick();
  assert.match(el('ctResumo').innerHTML,/indisponíveis/);
  assert.match(el('ctResumo').innerHTML,/ct-lucro [^>]*>—/);
  el('ctPorProduto').onclick();
  assert.match(el('ctGrupos').innerHTML,/Pão .* · UN/);
  assert.match(el('ctGrupos').innerHTML,/Pão .* · KG/);
  assert.match(el('ctListaConsumo').innerHTML,/Consumo parcial/);
  assert.match(el('ctListaConsumo').innerHTML,/1,5 KG/);
  assert.match(el('ctListaConsumo').innerHTML,/2,00/);
  for(const id of ['ctLoja','ctProduto','ctListaIngredientes','ctProdutoFicha','ctGrupos','ctListaConsumo'])
    assert.doesNotMatch(el(id).innerHTML,/<b>/);
  el('ctLoja').value='l';
  el('ctProduto').value='p';
  el('ctProduto').onchange();
  assert.match(el('ctResumo').innerHTML,/7,00/);
  assert.match(el('ctResumo').innerHTML,/70%/);
  assert.match(el('ctListaConsumo').innerHTML,/1,125 KG/);
  el('ctProduto').value='k';
  el('ctProduto').onchange();
  assert.doesNotMatch(el('ctResumo').innerHTML,/Margem/);
  assert.match(el('ctResumo').innerHTML,/cf-falta/);
  const antes = consultas.length;
  for(const [de,ate] of [['2026-01-01','2026-05-01'],['2026-08-01','2026-09-01'],['2026-08-03','2026-08-01']]){
    el('ctDe').value=de;
    el('ctAte').value=ate;
    await el('ctAplicar').onclick();
  }
  assert.equal(consultas.length,antes);
  await el('ctSete').onclick();
  assert.equal(consultas.at(-1).p_inicio,'2026-08-25');
  assert.equal(consultas.at(-1).p_fim,d.hoje);
  d.redeId='outra';
  await el('prAtualizar').onclick();
  assert.ok(el('ctConteudo').classList.contains('hidden'));
  d.redeId='r';
  await el('prAtualizar').onclick();
  let concluir;
  salvar = ()=>new Promise(resolve=>{concluir=()=>resolve({success:true,acao:'INGREDIENTE',id:'i',versao:4})});
  el('ctPreco').value='1,00';
  const pendente = el('ctSalvarIngrediente').onclick();
  el('sairBtn').onclick();
  concluir();
  await pendente;
  assert.equal(run('custos'),null);
  assert.equal(run('tentativaCusto'),null);
  for(const id of ['ctListaIngredientes','ctResumo','ctGrupos','ctItens','ctListaConsumo']) assert.equal(el(id).innerHTML,'');
  context.fetch = fetchAnterior;
}

async function testarConferencia() {
  const fetchAnterior = context.fetch, hoje = run('diaBrasilia()');
  const lojas = [{id:'l',nome:'Loja <b>A</b>',origem:false,sincronizacao:'SEM_SINAL'},
    {id:'o',nome:'Origem',origem:true,sincronizacao:'EM_DIA'}];
  const base = {lojaId:'l',produtoId:'p',produto:'Pão <b>1</b>',unidade:'UN',ativo:true,inicial:5,enviado:10,
    vendido:3,produzido:0,expedido:0,reposicao:-1,desperdicio:1,esperado:10,sobra:8,diferenca:-2,
    desatualizada:false,baseEm:'2026-08-13T13:00:00Z',saldoAtual:10,revisao:'v1'};
  const linhas = [
    {...base,produtoId:'z',produto:'Abacaxi',inicial:0,enviado:0,vendido:0,reposicao:0,desperdicio:0,
      esperado:null,sobra:null,diferenca:null,baseEm:null,saldoAtual:null},
    base,
    {...base,produtoId:'b',produto:'Biscoito',sobra:13,diferenca:3},
    {...base,produtoId:'k',produto:'Bolo',unidade:'KG',sobra:9.75,diferenca:-0.25},
    {...base,lojaId:'o',produtoId:'i',produto:'Inativo',ativo:false,sobra:null,diferenca:null,esperado:null,inicial:null,baseEm:null},
    {...base,lojaId:'o',produzido:20,expedido:12,enviado:0,desatualizada:true,diferenca:null},
    {...base,lojaId:'o',produtoId:'b',produto:'Biscoito',sobra:4,diferenca:-6}
  ];
  const registros = [{lojaId:'l',produtoId:'p',acao:'PERDA',quantidade:1,motivo:'Pão <b>quebrado</b>',autor:'Ana <b>A</b>',criadoEm:'2026-08-13T15:03:00Z'}];
  let leitura = {}, gravar = p=>({success:true,repetida:false,operacao:p.p_operacao});
  const escritos = [], consultas = [];
  context.fetch = async (url,req)=>{
    const p = JSON.parse(req.body);
    let res;
    if(url.endsWith('/get_conferencia_lojas')){
      consultas.push(p.p_dia);
      res = {perfil:'DONO',usuarioId:'dono',redeId:'r',dia:p.p_dia,hoje,lojas,linhas,registros,...leitura};
    }else if(url.endsWith('/registrar_conferencia')){
      escritos.push(p);
      res = await gravar(p);
    }else return fetchAnterior(url,req);
    return {ok:true,json:async()=>structuredClone(res)};
  };
  assert.ok(!el('prAbaConferencia').classList.contains('hidden'));
  await el('prAbaConferencia').onclick();
  assert.deepEqual(consultas,[hoje]);
  assert.ok(!el('menuLojas').classList.contains('hidden'));
  assert.ok(el('menuForno').classList.contains('hidden'));
  const tela = {contagem:run('conferencia'),hoje,lojas:[{estoque_sem_lancamento:80}]};
  context.avisosResumo(tela);
  context.resumoForno(tela);
  assert.match(el('dashAcoes').innerHTML,/sem sinal/);
  assert.match(el('dashAcoes').innerHTML,/a menos/);
  assert.match(el('dashAcoes').innerHTML,/a mais/);
  assert.match(el('dashAcoes').innerHTML,/Conte de novo/);
  assert.doesNotMatch(el('dashAcoes').innerHTML,/repor|<b>/);
  assert.match(el('dashForno').innerHTML,/unidades/);
  assert.match(el('dashForno').innerHTML,/KG/);
  const lista = el('cfLista').innerHTML;
  assert.match(lista,/Totais · UN/);
  assert.match(lista,/Falta · 2/);
  assert.match(lista,/Excesso · 3/);
  assert.match(lista,/Totais · KG[\s\S]+Falta · 0,25/);
  assert.match(lista,/Sem saldo e sem movimento \(1\)/);
  assert.match(lista,/Sobra parcial<\/span><strong>4<\/strong>/);
  assert.match(lista,/Sobra parcial de 1 de 3 produtos/);
  assert.match(lista,/2 de 2 produto/);
  assert.match(lista,/Base às 10:00/);
  assert.match(lista,/Outros ajustes<\/span><strong>-1/);
  assert.match(lista,/sem sinal/);
  assert.match(lista,/Conte novamente/);
  assert.match(lista,/Sem base de estoque/);
  assert.ok(el('cfProduto').innerHTML.indexOf('Pão')<el('cfProduto').innerHTML.indexOf('Abacaxi'));
  assert.match(el('cfHistorico').innerHTML,/12:03 · Ana/);
  for(const id of ['cfLista','cfHistorico','cfProduto','cfLoja']) assert.doesNotMatch(el(id).innerHTML,/<b>/);
  const selecionar = i=>el('cfLista').onclick({target:{dataset:{conferir:String(i)}}});
  selecionar(4);
  assert.ok(el('cfRegistro').classList.contains('hidden'));
  assert.doesNotMatch(el('cfHistorico').innerHTML,/Ana/);
  selecionar(1);
  el('cfDia').value='2025-03-01';
  await el('cfDia').onchange();
  assert.equal(consultas.at(-1),'2025-03-01');
  assert.ok(el('cfRegistro').classList.contains('hidden'));
  el('cfQtd').value='7';
  await el('cfSalvar').onclick();
  assert.equal(escritos.length,0);
  await el('cfHoje').onclick();
  assert.ok(!el('cfRegistro').classList.contains('hidden'));
  const quantidade = v=>{el('cfQtd').value=v;el('cfQtd').oninput()};
  for(const v of ['','1,5','-1','1e3','1000001']){
    quantidade(v);
    assert.ok(el('cfSalvar').disabled);
  }
  quantidade('0');
  assert.match(el('cfPrevia').textContent,/Falta de 10 UN/);
  context.confirm=()=>false;
  await el('cfSalvar').onclick();
  assert.equal(escritos.length,0);
  context.confirm=()=>true;
  await Promise.all([el('cfSalvar').onclick(),el('cfSalvar').onclick()]);
  assert.equal(escritos.length,1);
  assert.equal(escritos[0].p_quantidade,0);
  assert.equal(escritos[0].p_acao,'SOBRA');
  assert.equal(escritos[0].p_revisao,'v1');
  assert.match(el('cfStatus').textContent,/sem alterar o estoque/);
  selecionar(3);
  el('cfAcao').value='PERDA';
  el('cfAcao').onchange();
  el('cfMotivo').value='quebrou';
  for(const v of ['0','10,01','1,0001']){
    quantidade(v);
    assert.ok(el('cfSalvar').disabled);
  }
  quantidade('0,251');
  assert.match(el('cfPrevia').textContent,/9,749 KG/);
  el('cfMotivo').value='a b';
  await el('cfSalvar').onclick();
  assert.equal(escritos.length,1);
  el('cfMotivo').value='danificado';
  gravar = ()=>{throw new Error('conexão perdida')};
  await el('cfSalvar').onclick();
  assert.ok(!el('cfRepeticao').classList.contains('hidden'));
  assert.equal(escritos[1].p_acao,'PERDA');
  assert.equal(escritos[1].p_quantidade,0.251);
  assert.equal(escritos[1].p_produto_id,'k');
  assert.equal(escritos[1].p_loja_id,'l');
  linhas[3].revisao='v2';
  await el('prAtualizar').onclick();
  gravar = ()=>({success:true,repetida:true,operacao:'incorreta'});
  await el('cfRepetir').onclick();
  assert.ok(!el('cfRepeticao').classList.contains('hidden'));
  gravar = p=>({success:true,repetida:true,operacao:p.p_operacao});
  await el('cfRepetir').onclick();
  assert.deepEqual(escritos[1],escritos[3]);
  assert.match(el('cfStatus').textContent,/já estava registrado/);
  assert.ok(el('cfRepeticao').classList.contains('hidden'));
  selecionar(1);
  gravar = ()=>({error:'stale_balance'});
  quantidade('2');
  const antes = consultas.length;
  await el('cfSalvar').onclick();
  assert.equal(consultas.length,antes+1);
  assert.match(el('cfStatus').textContent,/movimentos mudaram/);
  leitura={redeId:'outra'};
  await el('prAtualizar').onclick();
  assert.equal(el('cfLista').innerHTML,'');
  assert.ok(el('cfRegistro').classList.contains('hidden'));
  leitura={};
  await el('prAtualizar').onclick();
  let concluir;
  gravar = p=>new Promise(resolve=>{concluir=()=>resolve({success:true,repetida:false,operacao:p.p_operacao})});
  quantidade('3');
  const tardia = el('cfSalvar').onclick();
  el('sairBtn').onclick();
  concluir();
  await tardia;
  assert.equal(run('tentativaConferencia'),null);
  assert.equal(run('conferencia'),null);
  assert.equal(el('cfStatus').textContent,'');
  assert.equal(el('cfHistorico').innerHTML,'');
  context.fetch = fetchAnterior;
}

async function testarProducao() {
  const log = [];
  const requests = fn=>log.filter(x=>x.nome===fn);
  const rede = {rede:{faturamento_centavos:100,vendas_qtd:1,lojas_total:3},lojas:[{nome:'Loja A'}]};
  const origem = {id:'0',nome:'Central'};
  const lojas = [{id:'1',nome:'Loja A'},{id:'2',nome:'Loja <b>B</b>'}];
  const produtos = [{id:'u',nome:'Pão <b>1</b>',unidade:'UN',saldo:15},{id:'k',nome:'Bolo',unidade:'KG',saldo:0.3}];
  const funcionarios = [
    {id:'a',nome:'Ana',email:'ana@example.org',loja:'Loja A',mestre:true,individual:true},
    {id:'b',nome:'Bia <b>B</b>',email:'bia@example.org',loja:'Loja B',mestre:false,individual:true},
    {id:'c',nome:'Loja A',email:'a@example.org',loja:'Loja A',mestre:false,individual:false}
  ];
  const item = {produtoId:'u',produto:'Pão <b>1</b>',unidade:'UN',autor:'Ana <b>A</b>',criadoEm:'2026-07-01T20:00:00Z'};
  const registros = [
    {...item,acao:'FORNADA',quantidade:20},
    {...item,acao:'EXPEDICAO',quantidade:3,destinoId:'2',destino:lojas[1].nome},
    {...item,acao:'EXPEDICAO',quantidade:2,destinoId:'2',destino:lojas[1].nome}
  ];
  const ok = p=>({success:true,operacao:p.p_operacao,saldo:0,repetida:false});
  let registrar = ok;
  let gerir = p=>({success:true,usuarioId:p.p_dados.usuarioId||'novo'});
  let revogado = false;
  context.fetch = async (url,req)=>{
    const nome = url.split('/').pop(), p = JSON.parse(req.body);
    log.push({nome,...p});
    let corpo;
    const dono = p.p_email==='dono@example.org', mestre = p.p_email==='ana@example.org';
    if(nome==='get_dashboard_rede') corpo = mestre ? {error:'forbidden'} : rede;
    if(nome==='get_producao') corpo = revogado || !dono && !mestre ? {error:'forbidden'} :
      {perfil:dono?'DONO':'MESTRE',usuarioId:dono?'dono':'ana',redeId:'r',dia:p.p_dia,origem,lojas,produtos,registros,...dono && {funcionarios}};
    if(nome==='registrar_producao') corpo = await registrar(p);
    if(nome==='gerir_equipe_producao') corpo = await gerir(p);
    return {ok:true,json:async()=>structuredClone(corpo)};
  };
  async function entrar(usuario){
    el('email').value = usuario+'@example.org';
    el('senha').value = 'senha-simulada';
    await el('entrarBtn').onclick();
    await new Promise(resolve=>setImmediate(resolve));
  }
  await entrar('gerente');
  assert.ok(el('abaProducao').classList.contains('hidden'));
  for(const id of ['abaEstoque','abaFinanceiro','abaGestao','irPao','prAbaConferencia','prAbaEquipe'])
    assert.ok(el(id).classList.contains('hidden'),id);
  const antes = log.length;
  for(const nome of ['pao','caixas','estoque','financeiro']) await run("abrirAba('"+nome+"')");
  assert.equal(log.length,antes);
  assert.ok(el('abrirFinanceiro').classList.contains('hidden'));
  await el('abrirFinanceiro').onclick();
  assert.ok(!el('tab-financeiro').classList.contains('on'));
  await run("abrirAba('producao')");
  assert.ok(!el('tab-producao').classList.contains('on'));
  el('sairBtn').onclick();
  await entrar('dono');
  assert.ok(!el('abaProducao').classList.contains('hidden'));
  for(const id of ['abaEstoque','abaFinanceiro','abaGestao','irPao','prAbaConferencia','prAbaEquipe'])
    assert.ok(!el(id).classList.contains('hidden'),id);
  await run("abrirAba('producao')");
  assert.ok(!el('prAbaEquipe').classList.contains('hidden'));
  assert.match(el('prLoja').innerHTML,/Central/);
  assert.match(el('prFuncionario').innerHTML,/value="c" disabled>.*Conta da loja/);
  for(const id of ['prFuncionario','prProduto','prDestinos','prPorProduto','prPorLoja','prHistorico'])
    assert.doesNotMatch(el(id).innerHTML,/<b>/,id);
  assert.match(el('prPorProduto').innerHTML,/Produzido · 20 UN.*Enviado · 5 UN/);
  assert.match(el('prPorLoja').innerHTML,/Loja &lt;b&gt;B.*[\s\S]*5 UN/);
  assert.match(el('prHistorico').innerHTML,/17:00 · Ana &lt;b&gt;/);
  el('prDia').value = '2026-07-01';
  await el('prDia').onchange();
  assert.equal(log.at(-1).p_dia,'2026-07-01');
  el('prProduto').value='u';
  el('prProduto').onchange();
  for(const v of ['0','1,5','-2','1e2','1000001']){
    el('prQtd').value=v;
    await el('prSalvar').onclick();
    assert.equal(requests('registrar_producao').length,0);
  }
  el('prQtd').value='12';
  registrar = ()=>{throw new Error('resposta perdida')};
  await Promise.all([el('prSalvar').onclick(),el('prSalvar').onclick()]);
  assert.equal(requests('registrar_producao').length,1);
  const primeira = log.at(-1);
  assert.equal(primeira.p_acao,'FORNADA');
  assert.deepEqual(primeira.p_itens,[{quantidade:12}]);
  assert.match(primeira.p_operacao,/^[0-9a-f]{8}-.{4}-4.{3}-[89ab].{3}-.{12}$/);
  assert.equal(el('prQtd').value,'12');
  registrar = ()=>({success:true,operacao:'outra'});
  await el('prSalvar').onclick();
  assert.match(el('prAviso').textContent,/Sem confirmação/);
  registrar = p=>({...ok(p),repetida:true,saldo:27});
  await el('prSalvar').onclick();
  assert.equal(requests('registrar_producao').at(-1).p_operacao,primeira.p_operacao);
  assert.match(el('prAviso').textContent,/já registrado/);
  assert.equal(el('prQtd').value,'');
  el('prQtd').value='12';
  await el('prSalvar').onclick();
  assert.notEqual(requests('registrar_producao').at(-1).p_operacao,primeira.p_operacao);

  el('prAbaEquipe').onclick();
  assert.ok(!el('menuGestao').classList.contains('hidden'));
  assert.ok(el('menuForno').classList.contains('hidden'));
  el('prFuncionario').value='c';
  await el('prIndicar').onclick();
  assert.equal(requests('gerir_equipe_producao').length,0);
  el('prFuncionario').value='b';
  context.confirm=()=>false;
  await el('prIndicar').onclick();
  assert.equal(requests('gerir_equipe_producao').length,0);
  context.confirm=()=>true;
  await el('prIndicar').onclick();
  await el('prRemover').onclick();
  assert.deepEqual(requests('gerir_equipe_producao').map(x=>[x.p_acao,x.p_dados.usuarioId]),[['MESTRE','b'],['REMOVER','a']]);
  assert.equal(requests('gerir_equipe_producao')[0].p_dados.mestreAnteriorId,'a');
  el('prNome').value='João';
  el('prEmail').value='joao@example.org';
  el('prSenha').value='ç'.repeat(37);
  el('prLoja').value='0';
  await el('prCriar').onclick();
  assert.equal(requests('gerir_equipe_producao').length,2);
  el('prSenha').value='senha-simulada';
  await el('prCriar').onclick();
  assert.equal(requests('gerir_equipe_producao').at(-1).p_acao,'CRIAR');
  assert.equal(requests('gerir_equipe_producao').at(-1).p_dados.lojaId,'0');
  assert.equal(el('prSenha').value,'');
  await testarConferencia();
  await entrar('dono');
  await run("abrirAba('producao')");
  await testarCustos();
  await entrar('dono');
  await testarFinanceiro();
  for(const id of ['lojas','prFuncionario','prPorLoja','prHistorico']) assert.equal(el(id).innerHTML,'');

  await entrar('ana');
  assert.ok(el('abasRede').classList.contains('hidden'));
  assert.ok(el('tab-producao').classList.contains('on'));
  assert.ok(el('prAbaEquipe').classList.contains('hidden'));
  assert.ok(el('prAbaConferencia').classList.contains('hidden'));
  assert.ok(el('prAbaCustos').classList.contains('hidden'));
  const chamadas = log.length;
  await el('abrirFinanceiro').onclick();
  await el('finSalvar').onclick();
  await el('prAbaCustos').onclick();
  await el('ctSalvarIngrediente').onclick();
  await el('prAbaConferencia').onclick();
  await el('cfSalvar').onclick();
  await run("abrirAba('vendas')");
  await el('prCriar').onclick();
  await timerCaixas();
  assert.equal(log.length,chamadas);
  el('prProduto').value='k';
  el('prProduto').onchange();
  el('prExpedicao').onclick();
  el('prDestino0').value='0,1';
  el('prDestino1').value='0,201';
  el('prDestinos').oninput();
  assert.match(el('prTotal').textContent,/Faltam 0,001 KG/);
  assert.ok(el('prSalvar').disabled);
  el('prDestino1').value='0,2';
  el('prDestinos').oninput();
  assert.match(el('prTotal').textContent,/Restam 0 KG/);
  registrar = ()=>({error:'insufficient_stock'});
  await el('prSalvar').onclick();
  assert.match(el('prAviso').textContent,/Saldo insuficiente/);
  assert.equal(log.at(-1).p_acao,'EXPEDICAO');
  assert.deepEqual(log.at(-1).p_itens,[{lojaId:'1',quantidade:0.1},{lojaId:'2',quantidade:0.2}]);
  registrar = ()=>{throw new Error('sem resposta')};
  await el('prSalvar').onclick();
  const pendente = log.at(-1);
  lojas.reverse();
  await el('prAtualizar').onclick();
  assert.equal(el('prDestino0').value,'0,2');
  assert.equal(el('prDestino1').value,'0,1');
  registrar = ok;
  await el('prSalvar').onclick();
  assert.deepEqual(requests('registrar_producao').at(-1),pendente);
  assert.equal(el('prDestino0').value,'');
  el('prFornada').onclick();
  el('prQtd').value='8';
  let responder;
  registrar = p=>new Promise(resolve=>{responder=()=>resolve(ok(p))});
  const tardia = el('prSalvar').onclick();
  el('sairBtn').onclick();
  responder();
  await tardia;
  assert.equal(el('prAviso').textContent,'');
  assert.equal(run('tentativasProducao.size'),0);
  assert.equal(run('producao'),null);
  await entrar('ana');
  revogado=true;
  await el('prAtualizar').onclick();
  assert.ok(el('dash').classList.contains('hidden'));
  assert.equal(el('prHistorico').innerHTML,'');
  assert.equal(run('creds.senha'),'');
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

  await testarVisao();
  await testarProducao();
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
  console.log('Painel: estoque, categorias, pão, conferência, produção, custos, fichas, consumo, DRE, despesas, caixas, equipe, sessão e cache OK.');
}
main().catch(error => { console.error(error); process.exitCode = 1; });
