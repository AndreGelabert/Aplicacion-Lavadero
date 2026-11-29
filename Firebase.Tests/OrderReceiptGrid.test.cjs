const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const view = fs.readFileSync('Views/Insumos/Ordenes.cshtml', 'utf8');
const css = fs.readFileSync('wwwroot/css/app.min.css', 'utf8');
const form = view.match(/<form\b[^>]*asp-action="RecibirOrden"[^>]*>[\s\S]*?<\/form>/)[0];

test('receipt items are integrated into summary table with units, final price and hidden until Despachada', () => {
  assert.match(view, /User\.TienePermiso\("Insumos\.Recepcionar"\) && o\.Estado == "Despachada"/);
  assert.match(form, /<th>Cantidad pedida<\/th>/);
  assert.match(form, /<th>Precio final<\/th>/);
  assert.match(form, /<th>Cantidad a recibir<\/th>/);
});

test('receipt preserves ordering, permissions, antiforgery and numeric contracts', () => {
  assert.match(form, /method="post"/);
  assert.match(form, /@Html\.AntiForgeryToken\(\)/);
  assert.match(form, /name="insumoIds" value="@item\.InsumoId"[\s\S]*?name="cantidades"[^>]*required min="0"[^>]*max="@pendiente"[^>]*step="0\.0001"[^>]*value="@pendiente"/);
  assert.match(form, /name="cancelarConcurrentes"/);
  assert.match(form, /Registrar recepción/);
});
