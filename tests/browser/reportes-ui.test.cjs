const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '../..');
process.env.PLAYWRIGHT_BROWSERS_PATH = path.join(root, '.local', 'playwright-browsers');
const { chromium } = require('@playwright/test');
const read = p => fs.readFileSync(path.join(root, p), 'utf8');

(async () => {
  const browser = await chromium.launch();
  try {
    for (const name of ['Reportes', 'PagosReportes', 'Informes']) {
      const source = read(`Views/${name}/Index.cshtml`);
      const forms = [...source.matchAll(/<(?:input|select)\b[^>]*>/g)].filter(([tag]) => !/type="hidden"/.test(tag));
      for (const [tag] of forms) {
        const id = tag.match(/\bid="([^"]+)"/)?.[1];
        assert.ok((id && source.includes(`<label for="${id}">`)) || /<label>[^<]*$/.test(source.slice(0, source.indexOf(tag))), `${name}: missing label for ${tag}`);
      }
      for (const width of [390, 1440]) for (const dark of [false, true]) {
        const page = await browser.newPage({ viewport: { width, height: 900 } });
        const tables = [...source.matchAll(/<table\b[^>]*>[\s\S]*?<\/table>/g)];
        const fixtures = tables.map(([table], i) => {
          const before = source.slice(0, source.indexOf(table));
          const wrapper = before.match(/<div[^>]*class="[^"]*overflow-x-auto[^"]*"[^>]*>\s*$/)?.[0] || '<div>';
          const columns = (table.match(/<th\b/g) || []).length;
          const caption = table.match(/<caption\b[^>]*>[\s\S]*?<\/caption>/)?.[0] || '';
          const headers = table.match(/<thead\b[^>]*>[\s\S]*?<\/thead>/)?.[0] || '';
          return `${wrapper}<table>${caption}${headers}<tbody><tr>${'<td>Contenidoextensodeejemplo</td>'.repeat(columns)}</tr></tbody></table></div>`;
        }).join('');
        const surface = source.match(/<(?:section|div) class="[^"]*dark:text-white[^"]*">/)?.[0] || '<div>';
        await page.setContent(`<html class="${dark ? 'dark' : ''}"><body><main style="padding:16px;background:${dark ? '#111827' : '#f9fafb'}">${surface}<p>Texto</p>${fixtures}</div></main></body></html>`);
        await page.addStyleTag({ path: path.join(root, 'wwwroot/css/app.min.css') });
        const color = await page.locator('p').evaluate(el => getComputedStyle(el).color);
        assert.equal(color, dark ? 'rgb(255, 255, 255)' : 'rgb(0, 0, 0)', `${name}: text color in ${dark ? 'dark' : 'light'} mode`);
        for (const table of await page.locator('table').all()) {
          if (name !== 'Reportes') {
            assert.ok((await table.locator('caption').innerText()).trim(), `${name}: table caption`);
            const headers = await table.locator('thead th').all();
            assert.ok(headers.length, `${name}: column headers`);
            for (const header of headers) assert.equal(await header.getAttribute('scope'), 'col');
          }
          const region = table.locator('..');
          assert.match(await region.getAttribute('class') || '', /overflow-x-auto/, `${name}: table scroll region`);
          assert.equal(await region.getAttribute('tabindex'), '0');
          assert.equal(await region.getAttribute('role'), 'region');
          assert.ok(await region.getAttribute('aria-label'));
          assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), width);
          assert.equal(await region.evaluate(el => getComputedStyle(el).overflowX), 'auto', `${name}: compiled overflow style`);
          if (width === 390) {
            assert.ok(await region.evaluate(el => el.scrollWidth > el.clientWidth), `${name}: narrow table must overflow its scroll region`);
            await region.focus();
            await page.keyboard.press('ArrowRight');
            await page.waitForTimeout(200);
            assert.ok(await region.evaluate(el => el.scrollLeft > 0), `${name}: keyboard scrolling`);
          }
        }
        await page.close();
      }
    }
    console.log('report UI: 3 views, labels and synthetic tables at 2 widths and 2 themes passed');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
