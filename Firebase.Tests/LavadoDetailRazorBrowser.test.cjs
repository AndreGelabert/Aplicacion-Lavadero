// Explicit browser proof: node --test Firebase.Tests/LavadoDetailRazorBrowser.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const root = path.join(__dirname, '..');

test('compiled Razor keeps hostile values inside both buttons', async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'lavado-razor-'));
    try {
        const htmlPath = path.join(dir, 'detail.html');
        const run = spawnSync('dotnet', ['test', 'Firebase.Tests/Firebase.Tests.csproj', '--no-restore', '--filter', 'FullyQualifiedName~CompiledDetailKeepsHostileRecipeAndNamesInsideBothButtons'], {
            cwd: root, encoding: 'utf8', env: { ...process.env, LAVADO_DETAIL_HTML_PATH: htmlPath }
        });
        assert.equal(run.status, 0, `${run.error || ''}\n${run.stdout}\n${run.stderr}`);
        const html = fs.readFileSync(htmlPath, 'utf8');
        process.env.PLAYWRIGHT_BROWSERS_PATH = path.join(root, '.local', 'playwright-browsers');
        const { chromium } = require('@playwright/test');
        const browser = await chromium.launch();
        try {
            const page = await browser.newPage({ javaScriptEnabled: false });
            await page.setContent(html);
            const result = await page.evaluate(() => ({
                injected: document.querySelectorAll('script,img,[onmouseover],[onerror]').length,
                buttons: [...document.querySelectorAll('button[data-receta]')].map(b => ({
                    stage: b.getAttribute('data-etapa-id'), service: b.getAttribute('data-servicio-id'),
                    wash: b.getAttribute('data-lavado-id'), name: b.getAttribute('data-nombre'), recipe: b.getAttribute('data-receta')
                })),
                names: [...document.querySelectorAll('h5')].map(e => e.textContent)
            }));
            const id = `id'" <img src=x onerror=alert(1)> &`;
            const recipeName = `recipe'" </button><script>alert(1)</script> &`;
            const serviceName = `service" onmouseover="alert(1) <img src=x> & '`;
            const stageName = `stage" onmouseover="alert(1) <img src=x> & '`;
            assert.equal(result.injected, 0);
            assert.equal(result.buttons.length, 2);
            for (const button of result.buttons) {
                const stage = button.stage !== null;
                assert.equal(button.stage, stage ? 'stage' : null);
                assert.equal(button.service, stage ? 'staged' : 'direct');
                assert.equal(button.wash, 'wash');
                assert.equal(button.name, stage ? stageName : serviceName);
                assert.deepEqual(JSON.parse(button.recipe), [{ InsumoId: id, NombreInsumo: recipeName, UnidadMedida: 'ml', DosisTeorica: 2.5, EsHerramienta: true }]);
            }
            assert.equal(result.names.filter(name => name === serviceName).length, 2);
        } finally { await browser.close(); }
    } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});
