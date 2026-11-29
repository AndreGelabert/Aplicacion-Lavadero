'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const orders = readFileSync('Views/Insumos/Ordenes.cshtml', 'utf8');
const quotes = readFileSync('Views/Insumos/Cotizaciones.cshtml', 'utf8');
const css = readFileSync('wwwroot/css/app.min.css', 'utf8');

test('S2 modal usa ancho mayor disponible en CSS compilado', () => {
  assert.match(orders, /data-order-modal[\s\S]*?w-full max-w-7xl max-h-full/);
  assert.match(css, /\.max-w-7xl\{max-width:80rem\}/);
  assert.match(css, /\.w-full\{width:100%\}/);
});

test('S2 recepción oculta hasta que la orden esté Despachada e integrada en tabla', () => {
  const form = orders.match(/<form\b[^>]*asp-action="RecibirOrden"[^>]*>[\s\S]*?<\/form>/)[0];
  assert.match(orders, /var puedeRecepcionar = User\.TienePermiso\("Insumos\.Recepcionar"\) && o\.Estado == "Despachada";/);
  assert.match(form, /name="cantidades"[\s\S]*name="cancelarConcurrentes"[\s\S]*Registrar recepción/);
});

test('S3 notas ocupa una columna de grilla adaptable', () => {
  assert.match(quotes, /<div class="m-4 grid gap-4 sm:grid-cols-2">[\s\S]*?<label class="block[^\"]*">Notas <input name="notas"/);
  assert.ok(css.includes('.sm\\:grid-cols-2{grid-template-columns:repeat(2,minmax(0,1fr))}'));
});

test('PRESERVE acciones, progreso y decimal parcial permanecen', () => {
  assert.match(orders, /aria-label="Progreso de la orden"/);
  assert.match(orders, /o\.Estado == "Enviada"/);
  assert.match(orders, /o\.Estado == "Confirmada"/);
  assert.match(orders, /\(item\.Cantidad - item\.CantidadRecibida\)\.ToString\(System\.Globalization\.CultureInfo\.InvariantCulture\)/);
  assert.match(quotes, /asp-action="CrearSolicitudes"/);
  assert.match(quotes, /id="quotation-selected"/);
});
