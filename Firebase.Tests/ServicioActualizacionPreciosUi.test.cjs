'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const formView = fs.readFileSync('Views/Servicio/_ServicioForm.cshtml', 'utf8');
const indexView = fs.readFileSync('Views/Servicio/Index.cshtml', 'utf8');
const masivaModal = fs.readFileSync('Views/Servicio/_ActualizacionMasivaModal.cshtml', 'utf8');
const programadosModal = fs.readFileSync('Views/Servicio/_PreciosProgramadosModal.cshtml', 'utf8');
const preciosScript = fs.readFileSync('wwwroot/js/servicio-precios.js', 'utf8');

test('CU-031 markup: checkbox y fecha futura presentes solo en modo edición', () => {
    assert.match(formView, /id="ProgramarPrecio"/);
    assert.match(formView, /id="precio-programado-fields"/);
    assert.match(formView, /id="FechaVigenciaPrecio"/);
    assert.match(formView, /id="HoraVigenciaPrecio"/);
    assert.match(formView, /Programar cambio de precio a futuro/);
});

test('CU-111 y CU-113 markup: botones y modales incluidos en Index', () => {
    assert.match(indexView, /id="btnAbrirActualizacionMasiva"/);
    assert.match(indexView, /id="btnAbrirPreciosProgramados"/);
    assert.match(indexView, /_ActualizacionMasivaModal/);
    assert.match(indexView, /_PreciosProgramadosModal/);
    assert.match(indexView, /servicio-precios\.js/);
    assert.match(masivaModal, /id="actualizacionMasivaModal"/);
    assert.match(masivaModal, /id="btnMasivaConfirmar"/);
    assert.match(programadosModal, /id="preciosProgramadosModal"/);
    assert.match(programadosModal, /id="programadosConfirmBox"/);
});

test('initPrecioProgramadoForm sincroniza visibilidad y required al marcar checkbox', () => {
    const toggleSet = new Set(['hidden']);
    const fields = {
        classList: {
            toggle: (cls, force) => {
                if (force) toggleSet.add(cls);
                else toggleSet.delete(cls);
            }
        }
    };
    const checkbox = { checked: false, dataset: {}, addEventListener() {} };
    const fechaInput = { required: false };
    const horaInput = { value: '' };
    const nodes = {
        ProgramarPrecio: checkbox,
        'precio-programado-fields': fields,
        FechaVigenciaPrecio: fechaInput,
        HoraVigenciaPrecio: horaInput
    };
    const document = {
        getElementById: id => nodes[id],
        querySelector: () => null,
        addEventListener() {}
    };
    const window = {};
    vm.runInNewContext(preciosScript, { document, window });

    window.initPrecioProgramadoForm();
    assert.equal(fechaInput.required, false);
    assert.equal(toggleSet.has('hidden'), true);
    assert.equal(horaInput.value, '00:00');

    checkbox.checked = true;
    window.initPrecioProgramadoForm();
    assert.equal(fechaInput.required, true);
    assert.equal(toggleSet.has('hidden'), false);
});
