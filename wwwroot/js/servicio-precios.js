(function () {
    'use strict';

    let pendingCancelId = null;

    function getCsrfToken() {
        return document.querySelector('#servicio-form input[name="__RequestVerificationToken"]')?.value
            || document.querySelector('input[name="__RequestVerificationToken"]')?.value
            || '';
    }

    function escapeHtml(text) {
        const div = document.createElement('div');
        div.textContent = text == null ? '' : String(text);
        return div.innerHTML;
    }

    function formatMoney(value) {
        const num = Number(value || 0);
        return '$' + num.toLocaleString('es-AR', { minimumFractionDigits: 0, maximumFractionDigits: 2 });
    }

    function toggleModal(modalId, open) {
        const modal = document.getElementById(modalId);
        if (!modal) return;
        modal.classList.toggle('hidden', !open);
        modal.classList.toggle('flex', open);
        modal.setAttribute('aria-hidden', open ? 'false' : 'true');
        if (document.body) {
            document.body.classList.toggle('overflow-hidden', open);
        }
    }

    window.initPrecioProgramadoForm = function () {
        const checkbox = document.getElementById('ProgramarPrecio');
        const fields = document.getElementById('precio-programado-fields');
        const fechaInput = document.getElementById('FechaVigenciaPrecio');
        const horaInput = document.getElementById('HoraVigenciaPrecio');
        if (!checkbox || !fields || !fechaInput) return;

        const sync = () => {
            const checked = !!checkbox.checked;
            fields.classList.toggle('hidden', !checked);
            fechaInput.required = checked;
            if (horaInput && !horaInput.value) horaInput.value = '00:00';
        };

        if (!checkbox.dataset.boundPrecioProgramado) {
            checkbox.addEventListener('change', sync);
            checkbox.dataset.boundPrecioProgramado = 'true';
        }
        sync();
    };

    function populateValorCriterio() {
        const criterio = document.getElementById('masivaCriterio')?.value || 'Todos';
        const grupo = document.getElementById('masivaValorCriterioGrupo');
        const select = document.getElementById('masivaValorCriterio');
        if (!grupo || !select) return;

        if (criterio === 'Todos') {
            grupo.classList.add('hidden');
            select.innerHTML = '';
            return;
        }

        const sourceId = criterio === 'TipoVehiculo' ? 'masivaTiposVehiculoJson' : 'masivaTiposServicioJson';
        let items = [];
        try {
            items = JSON.parse(document.getElementById(sourceId)?.value || '[]');
        } catch { items = []; }

        select.innerHTML = '';
        items.forEach(item => {
            const opt = document.createElement('option');
            opt.value = item;
            opt.textContent = item;
            select.appendChild(opt);
        });
        grupo.classList.remove('hidden');
    }

    function invalidateMasivaPreview() {
        const confirmBtn = document.getElementById('btnMasivaConfirmar');
        const preview = document.getElementById('masivaPreviewContainer');
        const errorBox = document.getElementById('masivaErrorBox');
        if (confirmBtn) confirmBtn.disabled = true;
        if (preview) preview.classList.add('hidden');
        if (errorBox) errorBox.classList.add('hidden');
    }

    function readMasivaPayload() {
        return {
            criterioAlcance: document.getElementById('masivaCriterio')?.value || 'Todos',
            valorCriterio: document.getElementById('masivaValorCriterio')?.value || null,
            tipoValor: document.getElementById('masivaTipoValor')?.value || 'Porcentaje',
            factorAjuste: parseFloat(document.getElementById('masivaFactor')?.value || '0') || 0,
            programar: !!document.getElementById('masivaProgramar')?.checked,
            fechaVigencia: document.getElementById('masivaFechaVigencia')?.value || null,
            horaVigencia: document.getElementById('masivaHoraVigencia')?.value || '00:00'
        };
    }

    window.abrirActualizacionMasivaModal = function () {
        const factor = document.getElementById('masivaFactor');
        const programar = document.getElementById('masivaProgramar');
        const fechaGrupo = document.getElementById('masivaFechaGrupo');
        if (factor) factor.value = '';
        if (programar) programar.checked = false;
        if (fechaGrupo) fechaGrupo.classList.add('hidden');
        populateValorCriterio();
        invalidateMasivaPreview();
        toggleModal('actualizacionMasivaModal', true);
    };

    window.cerrarActualizacionMasivaModal = function () {
        toggleModal('actualizacionMasivaModal', false);
    };

    window.previsualizarActualizacionMasiva = function () {
        const payload = readMasivaPayload();
        const errorBox = document.getElementById('masivaErrorBox');
        const previewContainer = document.getElementById('masivaPreviewContainer');
        const previewBody = document.getElementById('masivaPreviewBody');
        const previewCount = document.getElementById('masivaPreviewCount');
        const confirmBtn = document.getElementById('btnMasivaConfirmar');

        window.Peticiones.enviar('/Servicio/PrevisualizarActualizacionMasiva', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': getCsrfToken(),
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: JSON.stringify(payload)
        })
            .then(r => r.json())
            .then(data => {
                if (!data.success) {
                    if (errorBox) {
                        errorBox.textContent = data.message || 'No se pudo generar la vista previa.';
                        errorBox.classList.remove('hidden');
                    }
                    if (previewContainer) previewContainer.classList.add('hidden');
                    if (confirmBtn) confirmBtn.disabled = true;
                    return;
                }

                if (errorBox) errorBox.classList.add('hidden');
                const detalles = data.detalles || [];
                if (previewCount) previewCount.textContent = `${detalles.length} servicio(s)`;
                if (previewBody) {
                    previewBody.innerHTML = detalles.map(d => {
                        const diff = Number(d.precioNuevo) - Number(d.precioAnterior);
                        const sign = diff > 0 ? '+' : '';
                        const diffClass = diff >= 0 ? 'text-green-600 dark:text-green-400' : 'text-red-600 dark:text-red-400';
                        return `<tr>
                            <td class="px-3 py-2 font-medium text-gray-900 dark:text-white">${escapeHtml(d.nombre)}</td>
                            <td class="px-3 py-2">${escapeHtml(d.tipoVehiculo)}</td>
                            <td class="px-3 py-2 text-right">${formatMoney(d.precioAnterior)}</td>
                            <td class="px-3 py-2 text-right font-semibold">${formatMoney(d.precioNuevo)}</td>
                            <td class="px-3 py-2 text-right ${diffClass}">${sign}${formatMoney(diff)}</td>
                        </tr>`;
                    }).join('');
                }
                if (previewContainer) previewContainer.classList.remove('hidden');
                if (confirmBtn) confirmBtn.disabled = detalles.length === 0;
            })
            .catch(() => {
                if (errorBox) {
                    errorBox.textContent = 'Error de comunicación al calcular la vista previa.';
                    errorBox.classList.remove('hidden');
                }
            });
    };

    window.confirmarActualizacionMasiva = function () {
        const payload = readMasivaPayload();
        const errorBox = document.getElementById('masivaErrorBox');

        window.Peticiones.enviar('/Servicio/ConfirmarActualizacionMasiva', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': getCsrfToken(),
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: JSON.stringify(payload)
        })
            .then(r => r.json())
            .then(data => {
                if (!data.success) {
                    if (errorBox) {
                        errorBox.textContent = data.message || 'No se pudo completar la actualización.';
                        errorBox.classList.remove('hidden');
                    }
                    return;
                }

                window.cerrarActualizacionMasivaModal();
                window.Notificaciones?.mostrar(data.message || 'Actualización realizada.', 'success');
                if (!data.fueProgramada && typeof window.reloadServicioTable === 'function') {
                    window.reloadServicioTable(1, { silent: true });
                }
            })
            .catch(() => {
                if (errorBox) {
                    errorBox.textContent = 'Error de comunicación al confirmar la actualización.';
                    errorBox.classList.remove('hidden');
                }
            });
    };

    window.abrirPreciosProgramadosModal = function () {
        window.abortarCancelacionProgramada();
        toggleModal('preciosProgramadosModal', true);
        cargarActualizacionesProgramadas();
    };

    window.cerrarPreciosProgramadosModal = function () {
        window.abortarCancelacionProgramada();
        toggleModal('preciosProgramadosModal', false);
    };

    function cargarActualizacionesProgramadas() {
        const list = document.getElementById('programadosListContainer');
        const errorBox = document.getElementById('programadosErrorBox');
        if (errorBox) errorBox.classList.add('hidden');
        if (list) list.innerHTML = '<p class="text-sm text-gray-500 dark:text-gray-400">Cargando programaciones pendientes...</p>';

        window.Peticiones.enviar('/Servicio/ObtenerActualizacionesProgramadas', {
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
            .then(r => r.json())
            .then(data => {
                if (!data.success) {
                    if (errorBox) {
                        errorBox.textContent = data.message || 'No se pudieron obtener las programaciones.';
                        errorBox.classList.remove('hidden');
                    }
                    return;
                }

                const items = data.items || [];
                if (!list) return;
                if (items.length === 0) {
                    list.innerHTML = '<p class="text-sm text-gray-500 dark:text-gray-400 py-4 text-center">No hay actualizaciones de precios pendientes.</p>';
                    return;
                }

                list.innerHTML = items.map(item => {
                    const detalleHtml = (item.detalles || []).slice(0, 5).map(d =>
                        `<li class="text-xs text-gray-600 dark:text-gray-300">${escapeHtml(d.nombre)} (${escapeHtml(d.tipoVehiculo)}): ${formatMoney(d.precioAnterior)} → <strong>${formatMoney(d.precioNuevo)}</strong></li>`
                    ).join('');
                    const extra = (item.detalles || []).length > 5
                        ? `<li class="text-xs text-gray-500 dark:text-gray-400">...y ${(item.detalles.length - 5)} servicio(s) más</li>`
                        : '';
                    const alcanceTxt = item.tipoAjuste === 'Individual'
                        ? 'Servicio individual'
                        : `Masivo (${escapeHtml(item.criterioAlcance)}${item.valorCriterio ? ': ' + escapeHtml(item.valorCriterio) : ''})`;

                    return `<div class="p-3 rounded-lg border border-gray-200 dark:border-gray-700 bg-gray-50 dark:bg-gray-700/40 flex flex-col sm:flex-row sm:items-start sm:justify-between gap-3">
                        <div class="space-y-1">
                            <div class="flex flex-wrap items-center gap-2">
                                <span class="px-2 py-0.5 text-xs font-medium rounded bg-blue-100 text-blue-800 dark:bg-blue-900 dark:text-blue-200">${alcanceTxt}</span>
                                <span class="text-sm font-semibold text-gray-900 dark:text-white">Vigencia: ${escapeHtml(item.fechaVigencia)}</span>
                            </div>
                            <p class="text-xs text-gray-500 dark:text-gray-400">Creado el ${escapeHtml(item.fechaCreacion)} por ${escapeHtml(item.creadoPorEmail || 'Administrador')}</p>
                            <ul class="mt-1 space-y-0.5">${detalleHtml}${extra}</ul>
                        </div>
                        <button type="button" onclick="solicitarCancelacionProgramada('${escapeHtml(item.id)}', '${escapeHtml(item.fechaVigencia)}')"
                                class="shrink-0 app-button app-button--danger !min-h-8 !py-1.5 !px-3 !text-xs gap-1">
                            <svg class="w-3.5 h-3.5 shrink-0" fill="none" stroke="currentColor" stroke-width="1.75" viewBox="0 0 24 24" aria-hidden="true">
                                <path stroke-linecap="round" stroke-linejoin="round" d="m14.74 9-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 0 1-2.244 2.077H8.084a2.25 2.25 0 0 1-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 0 0-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 0 1 3.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 0 0-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 0 0-7.5 0" />
                            </svg>
                            <span>Cancelar</span>
                        </button>
                    </div>`;
                }).join('');
            })
            .catch(() => {
                if (errorBox) {
                    errorBox.textContent = 'Error al cargar las actualizaciones programadas.';
                    errorBox.classList.remove('hidden');
                }
            });
    }

    window.solicitarCancelacionProgramada = function (id, fechaVigencia) {
        pendingCancelId = id;
        const box = document.getElementById('programadosConfirmBox');
        const texto = document.getElementById('programadosConfirmTexto');
        if (texto) texto.textContent = `¿Confirmas cancelar la actualización programada para el ${fechaVigencia}? Los precios actuales no cambiarán.`;
        if (box) box.classList.remove('hidden');
    };

    window.abortarCancelacionProgramada = function () {
        pendingCancelId = null;
        const box = document.getElementById('programadosConfirmBox');
        if (box) box.classList.add('hidden');
    };

    window.confirmarCancelacionProgramada = function () {
        if (!pendingCancelId) return;
        const errorBox = document.getElementById('programadosErrorBox');
        const formData = new FormData();
        formData.append('id', pendingCancelId);

        window.Peticiones.enviar('/Servicio/CancelarActualizacionProgramada', {
            method: 'POST',
            headers: {
                'RequestVerificationToken': getCsrfToken(),
                'X-Requested-With': 'XMLHttpRequest'
            },
            body: formData
        })
            .then(r => r.json())
            .then(data => {
                window.abortarCancelacionProgramada();
                if (!data.success) {
                    if (errorBox) {
                        errorBox.textContent = data.message || 'No se pudo cancelar la programación.';
                        errorBox.classList.remove('hidden');
                    }
                    return;
                }

                window.Notificaciones?.mostrar(data.message || 'Actualización programada cancelada con éxito.', 'success');
                cargarActualizacionesProgramadas();
            })
            .catch(() => {
                if (errorBox) {
                    errorBox.textContent = 'Error de comunicación al cancelar la programación.';
                    errorBox.classList.remove('hidden');
                }
            });
    };

    document.addEventListener('DOMContentLoaded', () => {
        window.initPrecioProgramadoForm();

        const criterio = document.getElementById('masivaCriterio');
        const valor = document.getElementById('masivaValorCriterio');
        const tipoValor = document.getElementById('masivaTipoValor');
        const factor = document.getElementById('masivaFactor');
        const programar = document.getElementById('masivaProgramar');
        const fechaGrupo = document.getElementById('masivaFechaGrupo');
        const fechaInput = document.getElementById('masivaFechaVigencia');
        const horaInput = document.getElementById('masivaHoraVigencia');

        criterio?.addEventListener('change', () => {
            populateValorCriterio();
            invalidateMasivaPreview();
        });
        [valor, tipoValor, factor, fechaInput, horaInput].forEach(el => {
            el?.addEventListener('change', invalidateMasivaPreview);
            el?.addEventListener('input', invalidateMasivaPreview);
        });
        programar?.addEventListener('change', () => {
            if (fechaGrupo) fechaGrupo.classList.toggle('hidden', !programar.checked);
            invalidateMasivaPreview();
        });
    });

    document.addEventListener('keydown', (event) => {
        if (event.key !== 'Escape') return;
        const masiva = document.getElementById('actualizacionMasivaModal');
        if (masiva && !masiva.classList.contains('hidden')) {
            window.cerrarActualizacionMasivaModal();
            return;
        }
        const prog = document.getElementById('preciosProgramadosModal');
        if (prog && !prog.classList.contains('hidden')) {
            window.cerrarPreciosProgramadosModal();
        }
    });
})();
