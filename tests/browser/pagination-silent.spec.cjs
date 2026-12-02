const { test, expect } = require('@playwright/test');
const path = require('node:path');

const views = [
  ['Auditoria', 'auditoria', 'auditoria', 'window.reloadAuditoriaTable(2)'],
  ['Cliente', 'cliente', 'cliente', 'window.reloadClienteTable(2)'],
  ['Vehiculo', 'vehiculo', 'vehiculo', 'window.reloadVehiculoTable(2)'],
  ['Personal', 'personal', 'personal', 'window.changePage(2)'],
  ['Servicio', 'servicio', 'servicio', 'window.reloadServicioTable(2)'],
  ['PaqueteServicio', 'paqueteservicio', 'paquete', 'window.changePage(2)'],
  ['Lavados', 'lavado', 'lavado', 'window.reloadLavadoTable(2)'],
  ['Turnos', 'turno-filtros', 'turno', 'window.reloadTurnoTable(2)'],
];

for (const [view, moduleName, container, paginateCall] of views) {
  test(`${view}: pagination stays silent without filter toast while explicit filter notifies`, async ({ page }) => {
    await page.goto('/fixture');
    await page.setContent(`
      <input id="simple-search">
      <form id="filterForm">
        <input name="pageNumber" value="1">
        <button type="submit">Aplicar</button>
      </form>
      <div id="${container}-table-container">Página 1</div>
    `);

    for (const script of ['notifications', 'requests', moduleName]) {
      await page.addScriptTag({ path: path.resolve(`wwwroot/js/${script}.js`) });
    }
    await page.evaluate(() => document.dispatchEvent(new Event('DOMContentLoaded')));

    await page.route(`**/${view}/*Partial*`, (route) => {
      const url = new URL(route.request().url());
      const pageNumber = url.searchParams.get('pageNumber') || '1';
      return route.fulfill({ body: `<p>Página ${pageNumber}</p>` });
    });

    await page.evaluate((expr) => eval(expr), paginateCall);
    await expect(page.locator(`#${container}-table-container`)).toHaveText('Página 2');
    await expect(page.locator('[data-notification-type="success"]')).toHaveCount(0);
    await expect(page.locator('[data-notification-type="loading"]')).toHaveCount(0);

    await page.locator('#filterForm button').click();
    await expect(page.locator(`#${container}-table-container`)).toHaveText('Página 1');
    await expect(page.locator('[data-notification-type="success"]')).toHaveCount(1);
    await expect(page.locator('[data-notification-type="loading"]')).toHaveCount(0);
  });
}
