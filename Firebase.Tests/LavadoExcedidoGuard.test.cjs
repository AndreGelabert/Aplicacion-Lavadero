const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const guard = require(path.resolve(__dirname, '../wwwroot/js/lavado-excedido-guard.js'));

test('extractDetailLavadoId parses detail route id cleanly', () => {
  assert.equal(guard.extractDetailLavadoId('/Lavados/Detalle/abc123'), 'abc123');
  assert.equal(guard.extractDetailLavadoId('/lavados/detalle/lav%201?tab=1'), 'lav 1');
  assert.equal(guard.extractDetailLavadoId('/Lavados'), null);
  assert.equal(guard.extractDetailLavadoId('/Turnos/Detalle/t1'), null);
});

test('shouldBlockCurrentPage blocks everywhere except the detail page of an overdue wash', () => {
  const excedidos = [{ id: 'lav-1' }, { id: 'lav-2' }];
  assert.equal(guard.shouldBlockCurrentPage('/Lavados', excedidos), true);
  assert.equal(guard.shouldBlockCurrentPage('/Turnos', excedidos), true);
  assert.equal(guard.shouldBlockCurrentPage('/Lavados/Detalle/otro', excedidos), true);
  assert.equal(guard.shouldBlockCurrentPage('/Lavados/Detalle/lav-1', excedidos), false);
  assert.equal(guard.shouldBlockCurrentPage('/Lavados', []), false);
});

test('formatMinutes formats hours and minutes cleanly', () => {
  assert.equal(guard.formatMinutes(45), '45 min');
  assert.equal(guard.formatMinutes(120), '2 h');
  assert.equal(guard.formatMinutes(375), '6 h 15 min');
});

test('_Layout loads lavado-excedido-guard.js and legacy tiempoExcedidoModal stub is removed', () => {
  const layout = fs.readFileSync(path.resolve(__dirname, '../Views/Shared/_Layout.cshtml'), 'utf8');
  const index = fs.readFileSync(path.resolve(__dirname, '../Views/Lavados/Index.cshtml'), 'utf8');
  assert.match(layout, /lavado-excedido-guard\.js/);
  assert.doesNotMatch(index, /tiempoExcedidoModal/);
});
