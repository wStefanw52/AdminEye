const fs = require('fs');
const vm = require('vm');
const assert = require('assert');
class Element {
  constructor(tag) { this.tag = tag; this.children = []; this.style = {}; this.dataset = {}; this.value = ''; this.files = []; }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this.children = items; }
  setAttribute(key, value) { this[key] = value; }
  removeAttribute(key) { delete this[key]; }
  get options() { return this.children; }
}
const elements = new Map();
const document = {
  getElementById(id) { return elements.get(id) || null; },
  createElement(tag) { return new Element(tag); },
  createElementNS(ns, tag) { return new Element(tag); },
  addEventListener() {},
};
let calls = [];
const sample = [
  {name:'DOM11', ip:'192.168.1.2', online:true, presentation:true, cpu:12, ram:30, interval:5, ago:1},
  {name:'Office', ip:'192.168.1.3', online:false, cpu:0, ram:0, interval:5, ago:50},
];
const context = vm.createContext({document, URL, Date, console, window:{setInterval(){}}, confirm:()=>true,
  fetch:async(url, options)=>{calls.push({url,options});return {ok:true,status:200,json:async()=>({nodes:sample,events:[]})};},
});
for (const match of fs.readFileSync(require('path').join(__dirname, '../web/index.html'),'utf8').matchAll(/id="([^"]+)"/g)) elements.set(match[1], new Element('div'));
vm.runInContext(fs.readFileSync(require('path').join(__dirname, '../web/index.html'),'utf8').match(/<script>([\s\S]*?)<\/script>/)[1], context);
(async()=>{
  elements.get('nodeFilter').value = 'all';
  await vm.runInContext('refresh()', context);
  assert.equal(elements.get('nodes').children.length, 2);
  elements.get('nodeSearch').value = 'dom';
  elements.get('nodeSearch').oninput();
  assert.equal(elements.get('nodes').children.length, 1);
  elements.get('nodeSearch').value = '';
  elements.get('nodeFilter').value = 'offline';
  elements.get('nodeFilter').onchange();
  assert.equal(elements.get('nodes').children.length, 1);
  elements.get('nodeSearch').value = '192.168.1.2';
  elements.get('nodeFilter').value = 'online';
  await vm.runInContext('refresh()', context);
  assert.equal(elements.get('nodes').children.length, 1);
  assert.equal(elements.get('nodeSearch').value, '192.168.1.2');
  assert.equal(calls.filter(c => c.url.startsWith('/api/presentation')).length, 0);
  console.log('PASS: cards, name/IP search, status filters, refresh without removed panel');

  const buttons = () => elements.get('nodes').children[0].children.filter(child => child.tag === 'button');
  sample[0].remote_pause = true;
  await vm.runInContext('refresh()', context);
  await buttons().find(button => button.textContent === 'Приостановить агент').onclick();
  assert.equal(elements.get('nodeFilter').value, 'all');
  const paused = sample[0];
  Object.assign(paused, {online:false, paused:true, control_online:false});
  elements.get('nodeFilter').value = 'paused';
  await vm.runInContext('refresh()', context);
  await buttons().find(button => button.textContent === 'Подключить агент').onclick();
  assert.equal(elements.get('nodeFilter').value, 'all');
  assert(calls.some(call => call.url === '/api/command?name=DOM11&action=resume_agent' && call.options.method === 'POST'));
  paused.pending_command = 'resume_agent';
  await vm.runInContext('refresh()', context);
  assert(buttons().find(button => button.textContent === 'Ждём связи с агентом…').disabled);
  console.log('PASS: paused filter, resume button after connection loss, pending indication');
})().catch(error=>{console.error(error);process.exitCode=1;});

// Короткая история должна занимать всю ширину графика.
context.shortHistory = [{time:100,cpu:10,ram:20},{time:110,cpu:15,ram:25}];
const graph = vm.runInContext('sparkline(shortHistory)', context);
const svg = graph.children[1];
assert.equal(svg.tag, 'svg');
assert(svg.children[0].points.startsWith('2.0,'));
assert(svg.children[0].points.includes('278.0,'));
assert(graph.children[0].textContent.includes('10 с'));
assert.equal(graph.children[2].children.length, 3);
console.log('PASS: full-width short history, actual period, compact legend');

assert.equal(svg.viewBox, '0 0 280 110');
const cpuY=svg.children[0].points.split(' ').map(p=>Number(p.split(',')[1]));
const ramY=svg.children[1].points.split(' ').map(p=>Number(p.split(',')[1]));
assert(cpuY.every(y=>y>=13 && y<=48));
assert(ramY.every(y=>y>=68 && y<=103));
console.log('PASS: CPU top and RAM bottom do not overlap');
