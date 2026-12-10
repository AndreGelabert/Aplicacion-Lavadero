const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.resolve(__dirname, '..');

test('PagosReportes/Index.cshtml includes Limpiar filtros, min bound on Hasta, and preventive validation', () => {
    const html = fs.readFileSync(path.join(root, 'Views/PagosReportes/Index.cshtml'), 'utf8');
    assert.match(html, /Limpiar filtros/);
    assert.match(html, /id="Hasta"[^>]*min="/);
    assert.match(html, /La fecha 'Hasta' no puede ser anterior a la fecha 'Desde'\./);
});

test('Insumos/_InsumosNavBar.cshtml renders Volver a Insumos and disables current active tab link', () => {
    const html = fs.readFileSync(path.join(root, 'Views/Insumos/_InsumosNavBar.cshtml'), 'utf8');
    assert.match(html, /Volver a Insumos/);
    assert.match(html, /<span[^>]*aria-current="page"[^>]*aria-disabled="true"/);
});

test('vehiculo-api.js preserves readonly Modelo value in edit mode on first initialization', async () => {
    const code = fs.readFileSync(path.join(root, 'wwwroot/js/vehiculo-api.js'), 'utf8');
    const marcaInput = { id: 'Marca', readOnly: true, disabled: false, value: 'RENAULT', placeholder: '', dataset: {} };
    const modeloInput = {
        id: 'Modelo',
        readOnly: true,
        disabled: false,
        value: 'Kwid',
        placeholder: '',
        dataset: {},
        setCustomValidity() {}
    };
    const colorSelect = { id: 'Color', options: [], style: {}, innerHTML: '', appendChild() {}, setAttribute() {}, removeAttribute() {}, getAttribute() { return ''; } };
    const colorInput = { id: 'ColorCustom', value: '', style: {}, setAttribute() {}, removeAttribute() {}, classList: { remove() {} } };
    const form = {
        id: 'vehiculo-form',
        dataset: { edit: 'true', color: 'Blanco' },
        getAttribute(name) { return name === 'data-color' ? 'Blanco' : null; }
    };
    const elements = {
        'vehiculo-form': form,
        'Marca': marcaInput,
        'Modelo': modeloInput,
        'Color': colorSelect,
        'ColorCustom': colorInput
    };
    const context = {
        window: {},
        addEventListener() {},
        document: {
            readyState: 'complete',
            body: null,
            getElementById: id => elements[id] || null,
            addEventListener() {},
            createElement: () => ({ value: '', textContent: '' })
        },
        fetch: async () => ({ ok: true, json: async () => [] }),
        setTimeout: (fn) => { fn(); return 1; },
        clearTimeout() {},
        MutationObserver: function () { return { observe() {} }; },
        console
    };
    context.window = context;
    vm.runInNewContext(code, context);
    await new Promise(resolve => setImmediate(resolve));

    assert.equal(modeloInput.value, 'Kwid');
    assert.equal(modeloInput.disabled, false);
    assert.notEqual(modeloInput.placeholder, 'Primero seleccione una marca...');
    assert.equal(form.dataset.apiInitialized, 'true');
});

test('requests.js Peticiones.filtrar supports silent mode, custom successMessage, and single active result toast', async () => {
    const code = fs.readFileSync(path.join(root, 'wwwroot/js/requests.js'), 'utf8');
    const events = [];
    let nextId = 0;
    const context = {
        window: {},
        document: { baseURI: 'http://localhost/' },
        location: { origin: 'http://localhost' },
        Headers,
        Request: class {},
        URL,
        DOMException,
        fetch: async () => ({ ok: true, text: async () => '' }),
        Notificaciones: {
            cargando(msg) {
                const id = ++nextId;
                events.push(['loading', msg, id]);
                return () => events.push(['dismiss-loading', id]);
            },
            exito(msg) {
                const id = ++nextId;
                events.push(['success', msg, id]);
                return () => events.push(['dismiss-success', id]);
            },
            error(msg) {
                const id = ++nextId;
                events.push(['error', msg, id]);
                return () => events.push(['dismiss-error', id]);
            }
        }
    };
    context.window = context;
    vm.runInNewContext(code, context);

    // 1. Silent search emits no loading or success toast
    await context.window.Peticiones.filtrar('cliente', async () => {}, { silent: true });
    assert.deepEqual(events, []);

    // 2. Approval reload emits 'Filtros actualizados.'
    await context.window.Peticiones.filtrar('vehiculo', async () => {}, { successMessage: 'Filtros actualizados.' });
    assert.ok(events.some(e => e[0] === 'success' && e[1] === 'Filtros actualizados.'));

    // 3. Subsequent filter on same key dismisses prior result toast
    const okId = events.find(e => e[0] === 'success')[2];
    await context.window.Peticiones.filtrar('vehiculo', async () => {});
    assert.ok(events.some(e => e[0] === 'dismiss-success' && e[1] === okId));
});

test('vehiculo.js uses Filtros actualizados. after approval and silent debounced search', () => {
    const js = fs.readFileSync(path.join(root, 'wwwroot/js/vehiculo.js'), 'utf8');
    assert.match(js, /successMessage:\s*'Filtros actualizados\.'/);
    assert.match(js, /performServerSearch\(searchTerm,\s*\{\s*silent:\s*true\s*\}\)/);
});
